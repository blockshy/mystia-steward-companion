using UnityEngine;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在厨具摆放区的原生交互背景形状内绘制多订单分色。目标集逐笔保存订单声明，显示仅合并同色；
/// 不改写交互图块身份、厨具、蒸汽或成品，也不按截图比例推算独立标记的位置。
/// </summary>
internal static class RuntimeCookerHighlightService
{
    private const float ScanIntervalSeconds = 1.25f;
    private const int MaximumIdleVisuals = 16;
    private static readonly object VisualRoot = new();
    private static readonly Dictionary<string, ActiveVisual> ActiveVisuals = new(StringComparer.Ordinal);
    // 同经营内有界保留已完成的自有节点。这里的来源只含精确纯值身份，不保存游戏包装；
    // 隐藏资源不是有效显示许可，再次命中必须重新读取完整表面与全部精灵几何。
    private static readonly Dictionary<string, (ActiveVisual Visual, long Sequence)> IdleVisuals = new(StringComparer.Ordinal);
    private static long _idleSequence;
    private static readonly List<string> StaleKeys = new();
    // 仅存 Mod 自有视觉；非主线程关闭时延迟到下一次主线程 Tick 释放 Unity 资源。
    private static readonly List<RuntimeCookerColorBlocks> PendingDisposals = new();
    private static bool _releaseIdleMasks;
    private static bool _drainingDisposals;
    private static RuntimeUiTargetSetSnapshot _desiredTargetSet = RuntimeUiTargetSetSnapshot.Disabled;
    private static long _appliedTargetGeneration;
    private static bool _suspended = true;
    private static int _topologyMutationDepth;
    private static float _nextScanAt;
    private static string _status = "disabled";
    // 跨帧仅保留精确控制器键、游标和纯值身份，不保存目录项、Transform、Sprite或Candidate。
    // 游标在目标版本变化时也保留，使持续更新的目标不会总从第一口锅重建。
    private static readonly HashSet<string> PendingSurfaces = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PreparedSurface> PreparedSurfaces = new(StringComparer.Ordinal);
    // 冷来源准备只保存纯值，不把本帧的游戏包装或读取结果作为后续创建/发布许可。
    private static readonly Dictionary<string, SourcePreparation> SourcePreparations = new(StringComparer.Ordinal);
    private static long _sourceRevision;
    private static string _surfaceCursor = "";
    private static string _continuingKey = "";
    private static int _continuingGrants;
    private static long _surfaceGeneration;
    // 只记录已经处理过首次非空厨具目录的营业代次。目标更新、同桌换单或高亮开关切换
    // 不重复获得额外的延后机会，持续昂贵的目录读取也不能让厨具一直等不到绘制。
    private static long _firstClaimDirectorySession;

    public static string Status
    {
        get
        {
            var desired = Volatile.Read(ref _desiredTargetSet);
            lock (VisualRoot)
                return $"{_status}; desired={desired.Generation}/session:{desired.SessionGeneration}; applied={_appliedTargetGeneration}; cookers={ActiveVisuals.Count}; idle={IdleVisuals.Count}/{MaximumIdleVisuals}; suspended={_suspended}; topologyMutationDepth={_topologyMutationDepth}";
        }
    }

    /// <summary>发布不可变托管数据；后台线程不读取或创建 Unity 对象。</summary>
    public static void UpdateTargets(RuntimeUiTargetSetSnapshot targetSet)
    {
        ArgumentNullException.ThrowIfNull(targetSet);
        Volatile.Write(ref _desiredTargetSet, targetSet);
    }

    public static void Tick()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (Environment.CurrentManagedThreadId != lifecycle.ThreadId) return;
        var desired = Volatile.Read(ref _desiredTargetSet);
        lock (VisualRoot)
        {
            DrainDisposalsLocked();
            if (_suspended || _topologyMutationDepth > 0)
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Cooker);
                return;
            }
            if (!lifecycle.IsActive || desired.SessionGeneration != lifecycle.Generation || desired.Generation == 0)
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Cooker);
                ReleaseAllLocked();
                if (!lifecycle.IsActive || desired.SessionGeneration != lifecycle.Generation || desired.Generation == 0)
                    RequestIdleMaskReleaseLocked();
                _status = "disabled";
                return;
            }
            if (!HasCookerHighlightTargets(desired))
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Cooker);
                RetainAllIdleLocked();
                _status = "idle: no cooker claims";
                return;
            }
            if (_appliedTargetGeneration != desired.Generation)
            {
                // 刷新目标只触发原位核对；不销毁仍指向同一桌格的色块，避免刷新时闪烁和对象抖动。
                _appliedTargetGeneration = desired.Generation;
                _nextScanAt = 0f;
            }
            StaleKeys.Clear();
            foreach (var pair in ActiveVisuals)
                if (!pair.Value.Blocks.IsAlive) StaleKeys.Add(pair.Key);
            var revision = _sourceRevision;
            foreach (var key in StaleKeys)
            {
                ReleaseVisualLocked(key);
                // 自有释放也可能同步进入关闭屏障并清空StaleKeys；必须在下一次枚举前退出。
                if (!IsCurrent(desired, revision)) return;
            }
        }
        // 普通帧只有存活检查，不分配集合、不修改渲染属性；扫描沿用既有低频目录检查。
        if (Time.realtimeSinceStartup >= _nextScanAt)
        {
            // scope先于调度helper建立；首次进入helper的托管入口成本也属于scan，便于区分Tick前置。
            using var scanScope = RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.scan");
            var firstScanStarted = desired.SessionGeneration != _firstClaimDirectorySession && RuntimeVisualWorkBudget.IsFrameBudgetActive
                ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            ScanAndApply(desired, firstScanStarted);
        }
    }

    public static void Suspend(string reason)
    {
        lock (VisualRoot)
        {
            _suspended = true;
            _topologyMutationDepth = 0;
            ReleaseAllLocked();
            RequestIdleMaskReleaseLocked();
            _nextScanAt = 0f;
            _status = "suspended: " + reason;
        }
    }

    public static void Resume(string reason)
    {
        lock (VisualRoot)
        {
            ReleaseAllLocked();
            RequestIdleMaskReleaseLocked();
            _suspended = false;
            _topologyMutationDepth = 0;
            _nextScanAt = 0f;
            _status = "waiting for main-thread reconcile: " + reason;
        }
    }

    /// <summary>场景已销毁时也仅处理 Mod 自有资源，不再解引用旧厨具包装。</summary>
    public static void Abandon(string reason) => Suspend(reason);

    /// <summary>原生锁定/拆换厨具前立即隐藏自有色块；不把任何旧厨具包装带过对象池变更。</summary>
    public static void BeginTopologyMutation(string reason)
    {
        Interlocked.Increment(ref _topologyMutationDepth);
        try
        {
            lock (VisualRoot)
            {
                ReleaseAllLocked();
                RequestIdleMaskReleaseLocked();
                _nextScanAt = 0f;
                _status = "topology changing: " + reason;
            }
        }
        catch { /* 前置屏障失败时保持 depth > 0，不能把异常传入原生游戏。 */ }
    }

    public static void CompleteTopologyMutation(string reason)
    {
        try
        {
            lock (VisualRoot)
            {
                if (_topologyMutationDepth > 0) _topologyMutationDepth--;
                if (_topologyMutationDepth == 0)
                {
                    _nextScanAt = 0f;
                    _status = "topology changed: " + reason;
                }
            }
        }
        catch { Interlocked.CompareExchange(ref _topologyMutationDepth, 1, 0); }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void ScanAndApply(RuntimeUiTargetSetSnapshot targetSet, long firstScanStarted)
    {
        long revision;
        lock (VisualRoot)
        {
            if (_suspended || _topologyMutationDepth > 0 || !IsCurrent(targetSet)) return;
            revision = _sourceRevision;
            _nextScanAt = Time.realtimeSinceStartup + ScanIntervalSeconds;
        }
        try
        {
            // 目录与安全撤回不受视觉预算限制。只保存本调用栈的目录项，先核验全部当前身份。
            IReadOnlyList<RuntimeCookerControllerEntry> entries;
            var live = new Dictionary<string, RuntimeUiTargetKinds>(StringComparer.Ordinal);
            var unclaimed = new HashSet<string>(StringComparer.Ordinal);
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.directory"))
            {
                entries = ReadCurrentDirectory(targetSet, revision, live, unclaimed);
            }
            lock (VisualRoot)
            {
                if (!IsCurrent(targetSet, revision)) return;
                StaleKeys.Clear();
                foreach (var key in ActiveVisuals.Keys)
                    if (!live.ContainsKey(key)) StaleKeys.Add(key);
                foreach (var key in StaleKeys)
                {
                    if (unclaimed.Contains(key)) RetainIdleLocked(key); else ReleaseVisualLocked(key);
                    // 入池Hide/Dispose可同步撤销并修改共享集合；不把正常屏障当成枚举故障。
                    if (!IsCurrent(targetSet, revision)) return;
                }
                foreach (var pair in ActiveVisuals)
                {
                    pair.Value.Blocks.HideIfColorsChanged(live[pair.Key], targetSet.Palette);
                    if (!IsCurrent(targetSet, revision)) return;
                }
                if (_surfaceGeneration != targetSet.Generation || PendingSurfaces.Count == 0)
                {
                    PendingSurfaces.Clear();
                    foreach (var key in live.Keys) PendingSurfaces.Add(key);
                    _surfaceGeneration = targetSet.Generation;
                }
                PendingSurfaces.RemoveWhere(key => !live.ContainsKey(key));
                foreach (var key in PreparedSurfaces.Keys.Where(key => !live.ContainsKey(key)).ToArray()) PreparedSurfaces.Remove(key);
                foreach (var key in SourcePreparations.Keys.Where(key => !live.ContainsKey(key)).ToArray()) SourcePreparations.Remove(key);
                // 两次冷启动中，第一次目录核对和第一次格网准备叠在同一帧。若首目录已用完
                // 一次视觉软预算，本帧完成上述撤销即可。下一帧从当前游戏目录重新取身份和
                // 坐标；此处只保留代次和原有的字符串键，不让原生包装越过帧边界。
                if (PendingSurfaces.Count != 0 && _firstClaimDirectorySession != targetSet.SessionGeneration)
                {
                    _firstClaimDirectorySession = targetSet.SessionGeneration;
                    if (firstScanStarted != 0 && !RuntimeVisualWorkBudget.CanContinueBatch(firstScanStarted, 1))
                    {
                        _nextScanAt = 0f;
                        return;
                    }
                }
                // 未获预算前不读referenceGrid、模板和表面。顺序只含字符串，原生对象每帧重读。
                var keys = live.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray();
                var start = Array.FindIndex(keys, key => string.CompareOrdinal(key, _surfaceCursor) > 0);
                if (start < 0) start = 0;
                var rejected = new List<string>();
                for (var offset = 0; offset < keys.Length; offset++)
                {
                    var key = keys[(start + offset) % keys.Length];
                    if (!PendingSurfaces.Contains(key)) continue;
                    if (!RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Cooker)) break;
                    PendingSurfaces.Remove(key);
                    if (_continuingKey != key) { _continuingKey = key; _continuingGrants = 0; }
                    _continuingGrants++;
                    try
                    {
                        var started = System.Diagnostics.Stopwatch.GetTimestamp();
                        var steps = 0;
                        var complete = false;
                        var defer = false;
                        do
                        {
                            if (!TryAdvanceSurface(targetSet, revision, entries, live, key, out complete, out defer)) return;
                            steps++;
                            // 每个步骤完成后才检查软预算；一个原生调用不能被中断。每许可至多
                            // 四步防止单锅独占，热态可合并微步骤，避免八锅积成长时间空白。
                        } while (!complete && !defer && steps < 8 && (!RuntimeVisualWorkBudget.IsFrameBudgetActive
                            || steps < 4 && RuntimeVisualWorkBudget.CanContinueBatch(started, steps)));
                        if (!complete) PendingSurfaces.Add(key);
                        // 冷来源新增两段只读预算检查，但不扩大连续六次许可上限；热步骤仍可合并。
                        // 若慢来源六次仍未完成，必须轮换，不能以优先完成一锅饿死后锅。
                        if (complete || _continuingGrants >= 6)
                        { _surfaceCursor = key; _continuingKey = ""; _continuingGrants = 0; }
                    }
                    catch (Exception exception)
                    {
                        _surfaceCursor = key; _continuingKey = ""; _continuingGrants = 0;
                        ReleaseVisualLocked(key);
                        // 原生步骤在抛异常前可能已同步完成拓扑撤销；不要再遍历本栈中余下的旧目录包装。
                        if (!IsCurrent(targetSet, revision)) { RevokePending(); return; }
                        if (rejected.Count < 8) rejected.Add($"{key}: {exception.GetBaseException().Message}");
                    }
                }
                if (PendingSurfaces.Count > 0) _nextScanAt = 0f;
                if (ActiveVisuals.Count == 0 && (live.Count == 0 || rejected.Count > 0)) RequestIdleMaskReleaseLocked();
                if (rejected.Count > 0) _status += "; skipped=" + string.Join(" | ", rejected);
            }
        }
        catch (Exception exception)
        {
            lock (VisualRoot)
            {
                ReleaseAllLocked(); RequestIdleMaskReleaseLocked();
                _status = "unavailable: " + exception.GetBaseException().Message;
            }
        }
    }

    /// <summary>目录及已有视觉的撤回始终先执行；本方法不消耗重建预算，也不保留游戏包装。</summary>
    private static IReadOnlyList<RuntimeCookerControllerEntry> ReadCurrentDirectory(
        RuntimeUiTargetSetSnapshot targetSet, long revision, Dictionary<string, RuntimeUiTargetKinds> live, HashSet<string> unclaimed)
    {
        if (!RuntimeCookerReflection.TryReadLockedCookerPositions(out var lockedPositions, out var lockStatus))
            throw new InvalidOperationException(lockStatus);
        var cookSystem = RuntimeCookerReflection.GetCookSystemManager()
            ?? throw new InvalidOperationException("cooker system unavailable");
        if (!RuntimeCookerReflection.TryReadCookerControllerEntriesFromCookSystem(cookSystem, lockedPositions, out var entries, out var directoryStatus))
            throw new InvalidOperationException(directoryStatus);
        foreach (var entry in entries)
        {
            // 前一个目录项的原生读取/Hide可能已同步完成拆锅或关闭；此后只返回本栈目录，
            // 上层会再次验证修订并丢弃，不能继续解引用后续旧控制器。
            if (!IsCurrent(targetSet, revision)) return entries;
            if (lockedPositions.Contains(entry.GridPosition)) continue;
            if (!RuntimeCookerReflection.TryReadCookerControllerState(entry.Controller, out var state, out var stateStatus))
                throw new InvalidOperationException(stateStatus);
            if (!state.CouldOpen) throw new InvalidOperationException("unclassified unavailable cooker");
            if (state.IsEmptyDesk) continue;
            var claims = RuntimeUiTargetKinds.None;
            var modelId = targetSet.HasCookerModelClaims && RuntimeReflectionUtility.GetMemberValue(state.Cooker, "Id") is int id ? id : -1;
            foreach (var cookerTypeId in state.TypeIds) claims |= targetSet.GetCookerClaims(cookerTypeId, modelId);
            // 已有显示的锚点/可见性核验不延后；昂贵的格心/模板/精灵几何仍留在预算后。
            lock (VisualRoot)
            if (ActiveVisuals.TryGetValue(entry.ControllerIdentity, out var bound))
            {
                try
                {
                var visual = RuntimeReflectionUtility.GetMemberValue(entry.Controller, "visual");
                var source = visual == null ? null : RuntimeReflectionUtility.GetMemberValue(visual, "m_CookerSpriteRenderer") as SpriteRenderer;
                if (visual?.GetType().FullName != "NightScene.UI.CookingUtility.CookAnimator"
                    || visual is not Component component || source == null || !source.enabled
                    || !component.gameObject.activeInHierarchy || !source.gameObject.activeInHierarchy
                    || !source.transform.IsChildOf(component.transform)
                    || !RuntimeReflectionUtility.TryReadNativeObjectPointer(source.transform, out var anchor)
                    || anchor != bound.AnchorPointer || source.transform.GetInstanceID() != bound.AnchorInstance)
                    ReleaseVisualLocked(entry.ControllerIdentity);
                else if (RuntimeCookerBackgroundSurface.ReadIdentity(entry.GridPosition) != bound.SourceIdentity)
                    bound.Blocks.Hide(); // 原图/模板/矩阵换代先撤回；预算只决定何时重新构建。
                }
                catch { ReleaseVisualLocked(entry.ControllerIdentity); } // 局部美术身份失败不撤销其它已确证锅。
            }
            if (claims != RuntimeUiTargetKinds.None && !live.TryAdd(entry.ControllerIdentity, claims))
                throw new InvalidOperationException("ambiguous cooker identity");
            if (claims == RuntimeUiTargetKinds.None) unclaimed.Add(entry.ControllerIdentity);
        }
        return entries;
    }

    /// <summary>
    /// 将一次许可内的单个步骤从大调度方法分离。隐藏构造使用精确来源轻检和纯值，发布前始终完整重读；
    /// 避免首次进入调度方法时把创建、构图、上传等所有分支混成一个不可分辨的入口。
    /// </summary>
    private static bool TryAdvanceSurface(RuntimeUiTargetSetSnapshot targetSet, long revision,
        IReadOnlyList<RuntimeCookerControllerEntry> entries, Dictionary<string, RuntimeUiTargetKinds> live,
        string key, out bool complete, out bool defer)
    {
        complete = false;
        defer = false;
        if (!IsCurrent(targetSet, revision)) return RevokePending();
        // 每个步骤都只使用本次主线程栈中新解析的原生包装。即使同一许可内
        // 合并少量热步骤，也重新核验当前目标/来源，不能续用过期Candidate。
        var entry = entries.First(value => value.ControllerIdentity == key);
        if (!PreparedSurfaces.ContainsKey(key) && !IdleVisuals.ContainsKey(key))
        {
            SourcePreparations.TryGetValue(key, out var preparation);
            if (preparation == null || preparation.Position != entry.GridPosition
                || preparation.Session != targetSet.SessionGeneration)
            {
                // 首个只读步骤核对格网和锚点。完成后由调度器检查本许可累计1.5ms软预算；
                // 首次 getter 已耗尽预算时，不继续进入图块、模板枚举或 Mesh 创建。
                AnchorSource? anchor;
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.prepareGrid"))
                    anchor = ReadAnchor(entry, ReadReferenceGrid());
                if (!IsCurrent(targetSet, revision)) return RevokePending();
                if (anchor == null) { ReleaseVisualLocked(key); complete = true; return true; }
                var preparedAnchorInstance = anchor.Value.Anchor.GetInstanceID();
                if (!IsCurrent(targetSet, revision)) return RevokePending();
                SourcePreparations[key] = new(entry.GridPosition, targetSet.SessionGeneration,
                    anchor.Value.Pointer, preparedAnchorInstance, null);
                return true;
            }
            if (preparation.Identity == null)
            {
                // 第二个步骤仅触达当前 CookDesk/图块矩阵/来源身份，不枚举模板、不读回图片。
                // 此值用于发现准备期间的替换，绝不免除后续完整现场读取。
                RuntimeCookerBackgroundSurface.SourceIdentity identity;
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.prepareIdentity"))
                    identity = RuntimeCookerBackgroundSurface.ReadIdentity(entry.GridPosition);
                if (!IsCurrent(targetSet, revision)) return RevokePending();
                SourcePreparations[key] = preparation with { Identity = identity };
                return true;
            }
        }
        if (PreparedSurfaces.TryGetValue(key, out var pendingSurface))
        {
            if (ActiveVisuals.TryGetValue(key, out var preparedVisual) && preparedVisual.Blocks.HasPreparedStep)
            {
                Texture2D? texture = null;
                if (preparedVisual.Blocks.PreparedStepNeedsTexture)
                {
                    // 遮罩只需当前纹理与精确来源身份；模板完整遍历/形状数组校验留在最终提交门。
                    // 所有包装只存在于这个栈，原生回调改变目标或拓扑后立即撤销纯进度。
                    using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.preparedSource"))
                    {
                        var current = ReadPreparedSource(entry, pendingSurface);
                        if (!IsCurrent(targetSet, revision)) return RevokePending();
                        if (current == null) { ReleaseVisualLocked(key); defer = RuntimeVisualWorkBudget.IsFrameBudgetActive; return true; }
                        texture = current.Value.Sprite.texture;
                    }
                }
                preparedVisual.Blocks.AdvancePreparedStep(texture);
                if (!IsCurrent(targetSet, revision)) return RevokePending();
                return true;
            }
            if (!ActiveVisuals.ContainsKey(key) && !IdleVisuals.ContainsKey(key))
            {
                // 创建的自有节点始终隐藏，不必再次枚举模板；完整表面已冻结，发布前还会重读。
                (Transform Anchor, Sprite Sprite)? current;
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.preparedSource"))
                    current = ReadPreparedSource(entry, pendingSurface);
                if (!IsCurrent(targetSet, revision)) return RevokePending();
                if (current == null) { ReleaseVisualLocked(key); defer = RuntimeVisualWorkBudget.IsFrameBudgetActive; return true; }
                RuntimeCookerColorBlocks blocks;
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.create")) blocks = RuntimeCookerColorBlocks.Create(current.Value.Anchor);
                if (!IsCurrent(targetSet, revision)) { blocks.Dispose(); return RevokePending(); }
                ActiveVisuals.Add(key, new(blocks, pendingSurface.Anchor, pendingSurface.AnchorInstance,
                    targetSet.SessionGeneration, pendingSurface.Identity));
                return true;
            }
        }
        Candidate? candidate;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface"))
            candidate = ReadCookerAnchor(entry, ReadReferenceGrid(), live[key]);
        if (!IsCurrent(targetSet, revision)) return RevokePending();
        if (candidate == null) { ReleaseVisualLocked(key); complete = true; return true; }
        var sourceIdentity = candidate.Surface.Identity;
        var anchorInstance = candidate.Anchor.GetInstanceID();
        if (!IsCurrent(targetSet, revision)) return RevokePending();
        if (SourcePreparations.TryGetValue(key, out var ready)
            && (ready.Position != entry.GridPosition || ready.Session != targetSet.SessionGeneration
                || ready.Anchor != candidate.AnchorPointer || ready.AnchorInstance != anchorInstance
                || ready.Identity != sourceIdentity))
        {
            // 两次只读期间来源发生变化：撤回这口锅并从格网阶段重来，不将旧准备升级为许可。
            ReleaseVisualLocked(key);
            defer = RuntimeVisualWorkBudget.IsFrameBudgetActive;
            return true;
        }
        if (!ActiveVisuals.ContainsKey(key) && IdleVisuals.Remove(key, out var retained))
        {
            // 池命中仅省去自有节点创建。原生锚点变更、会话变更或自有资源失效一律丢弃，
            // 同锚点的图块/几何/颜色变化仍由下面的完整surface与ApplyStep逐值核验。
            var cached = retained.Visual;
            var reusable = cached.AnchorPointer == candidate.AnchorPointer && cached.AnchorInstance == anchorInstance
                && cached.Session == targetSet.SessionGeneration && cached.Blocks.CanRetainIdle;
            if (!IsCurrent(targetSet, revision)) { cached.Blocks.Dispose(); RequestIdleMaskReleaseLocked(); return RevokePending(); }
            if (reusable)
                ActiveVisuals.Add(key, cached);
            else cached.Blocks.Dispose();
        }
        if (ActiveVisuals.TryGetValue(key, out var active)
            && (active.AnchorPointer != candidate.AnchorPointer || active.AnchorInstance != anchorInstance
                || active.Session != targetSet.SessionGeneration || !active.Blocks.IsAlive))
            ReleaseVisualLocked(key);
        var stamp = new PreparedSurface(sourceIdentity, candidate.AnchorPointer, anchorInstance,
            targetSet.SessionGeneration, candidate.Surface.Position, candidate.Surface.Geometry,
            candidate.Surface.Layer, candidate.Surface.SortingLayer, candidate.Surface.SortingOrder,
            candidate.Surface.TemplatePointer);
        if (!PreparedSurfaces.TryGetValue(key, out var prepared) || prepared != stamp)
        {
            // 来源核实本身是一个步骤，完成后由调度器检查是否需要交还本帧；
            // 记录只有纯值，不持有Sprite/Transform/目录包装或原生数组。
            PreparedSurfaces[key] = stamp;
            SourcePreparations.Remove(key);
            if (ActiveVisuals.TryGetValue(key, out active)) active.Blocks.CancelPreparedStep();
        }
        else if (!ActiveVisuals.TryGetValue(key, out active))
        {
            RuntimeCookerColorBlocks blocks;
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.create"))
                blocks = RuntimeCookerColorBlocks.Create(candidate.Anchor);
            if (!IsCurrent(targetSet, revision))
            {
                blocks.Dispose();
                return RevokePending();
            }
            active = new ActiveVisual(blocks, candidate.AnchorPointer, anchorInstance,
                targetSet.SessionGeneration, sourceIdentity);
            ActiveVisuals.Add(key, active);
        }
        else
        {
            ActiveVisuals[key] = active = active with { SourceIdentity = sourceIdentity };
            complete = active.Blocks.ApplyStep(candidate.Claims, targetSet.Palette,
                candidate.Surface, targetSet.SessionGeneration);
            if (!IsCurrent(targetSet, revision))
            {
                // 原生资源操作可能同步回调并撤销目标。渲染发生前再关一次发布门，
                // 不允许旧许可完成的自有节点留到下一帧才被撤回。
                active.Blocks.Hide();
                return RevokePending();
            }
            if (complete && !RefreshPublishedDiagnostics(targetSet, key, candidate, stamp, active))
            {
                // 完成诊断同样可能进入原生组件读取；同步回调撤销目标后不能留住旧显示。
                active.Blocks.Hide();
                return RevokePending();
            }
        }
        return true;
    }

    /// <summary>回调撤销目标后清空纯进度并同帧隐藏自有显示；不读取已失效游戏包装。</summary>
    private static bool RevokePending()
    {
        // 撤销只快照Mod自有引用，不保存游戏包装。某个Hide同步清空活动集合时，
        // 仍可安全撤回本批次剩余自有显示；已被Dispose的项Hide为空操作。
        foreach (var stale in ActiveVisuals.Values.ToArray()) stale.Blocks.Hide();
        PendingSurfaces.Clear(); PreparedSurfaces.Clear(); SourcePreparations.Clear(); _nextScanAt = 0f;
        return false;
    }

    /// <summary>
    /// 隐藏中间态的轻量复核，只返回当前栈的锚点/精灵；不读取模板子节点或shape数组。
    /// 完整几何与排序在最终ApplyStep之前必须再次通过ReadCookerAnchor，不能把此轻检当作发布许可。
    /// </summary>
    private static (Transform Anchor, Sprite Sprite)? ReadPreparedSource(RuntimeCookerControllerEntry entry, PreparedSurface expected)
    {
        var anchor = ReadAnchor(entry, ReadReferenceGrid());
        if (anchor == null || anchor.Value.Pointer != expected.Anchor || anchor.Value.Anchor.GetInstanceID() != expected.AnchorInstance)
            return null;
        var source = RuntimeCookerBackgroundSurface.ReadIdentitySource(entry.GridPosition);
        return source.Identity == expected.Identity ? (anchor.Value.Anchor, source.Sprite) : null;
    }

    private static bool RefreshPublishedDiagnostics(RuntimeUiTargetSetSnapshot targetSet, string key,
        Candidate candidate, PreparedSurface stamp, ActiveVisual active)
    {
        RuntimeCookerBackgroundSurface.SortingDiagnostics diagnostics;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.sortingDiagnostics"))
            diagnostics = RuntimeCookerBackgroundSurface.ReadSortingDiagnostics(candidate.Source, candidate.Surface.Identity);
        // 诊断读取也可能同步触发关闭/拆锅。即使拓扑屏障已在同一栈内结束，原记录已被释放，
        // 不能仅凭目标generation相同就将已销毁的自有视觉重新放回ActiveVisuals。
        if (_suspended || _topologyMutationDepth > 0 || !IsCurrent(targetSet)
            || !ActiveVisuals.TryGetValue(key, out var current) || !ReferenceEquals(current.Blocks, active.Blocks))
            return false;
        // 每次完成复核仍观察动态SortingGroup；相同纯值只保留原文本，不重复格式化。
        // 首次提交与来源/几何变化一定更新，未完成的隐藏中间产物不冒充已经发布的诊断。
        if (active.Diagnostics == diagnostics && active.DiagnosticSurface == stamp
            && active.DiagnosticGeometry == active.Blocks.GeometryStatus)
        {
            // 复用成功文本也要恢复当前状态，不能把上轮别锅的暂时skipped提示永久留住。
            _status = active.DiagnosticStatus;
            return true;
        }
        var status = "active: cooker native placement bands; "
            + $"sprite:{candidate.Surface.Sprite.Pointer:x}/template:{candidate.Surface.TemplatePointer:x}"
            + $"/position:{candidate.Surface.Position.x:F3},{candidate.Surface.Position.y:F3},{candidate.Surface.Position.z:F3}"
            + $"/sorting:{candidate.Surface.SortingLayer}:{candidate.Surface.SortingOrder}"
            + $"/anchor:{candidate.AnchorPointer:x}/{diagnostics.Format()}/{active.Blocks.GeometryStatus}";
        ActiveVisuals[key] = active with { Diagnostics = diagnostics, DiagnosticSurface = stamp,
            DiagnosticGeometry = active.Blocks.GeometryStatus, DiagnosticStatus = status };
        _status = status;
        return true;
    }

    private static object ReadReferenceGrid()
    {
        var mapType = RuntimeReflectionUtility.FindType("NightScene.MapManager")
            ?? throw new InvalidOperationException("night map type unavailable");
        var map = RuntimeReflectionUtility.GetStaticMemberValue(mapType, "Instance")
            ?? throw new InvalidOperationException("night map unavailable");
        var grid = RuntimeReflectionUtility.GetMemberValue(map, "referenceGrid");
        if (grid?.GetType().FullName != "UnityEngine.Grid") throw new InvalidOperationException("reference grid unavailable");
        return grid;
    }

    /// <summary>
    /// Native CookSystemManager.Initialize（0x527FE0）把 referenceGrid.GetCellCenterWorld 的结果
    /// 传入 CookAnimator.Initialize（0x579C10），后者直接设置 visual.transform.position。
    /// metadata 与 #783 interop 同时确认 visual、m_CookerSpriteRenderer、referenceGrid 字段。
    /// 因而使用该已知中心及相邻格距，不用子节点枚举、图片边界或固定相机像素猜测桌格。
    /// </summary>
    private static Candidate? ReadCookerAnchor(RuntimeCookerControllerEntry entry, object grid, RuntimeUiTargetKinds claims)
    {
        AnchorSource? anchor;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface.anchor"))
            anchor = ReadAnchor(entry, grid);
        return anchor is not { } current ? null : new Candidate(current.Anchor, current.Pointer, claims, current.Source,
            RuntimeCookerBackgroundSurface.Read(entry.GridPosition, current.Source));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static AnchorSource? ReadAnchor(RuntimeCookerControllerEntry entry, object grid)
    {
        var visual = RuntimeReflectionUtility.GetMemberValue(entry.Controller, "visual");
        if (visual?.GetType().FullName != "NightScene.UI.CookingUtility.CookAnimator" || visual is not Component component)
            throw new InvalidOperationException("cooker visual identity unavailable");
        var source = RuntimeReflectionUtility.GetMemberValue(visual, "m_CookerSpriteRenderer") as SpriteRenderer
            ?? throw new InvalidOperationException("cooker renderer identity unavailable");
        if (!source.transform.IsChildOf(component.transform))
            throw new InvalidOperationException("cooker renderer is outside its visual hierarchy");
        if (!source.enabled || !component.gameObject.activeInHierarchy || !source.gameObject.activeInHierarchy) return null;
        var anchor = component.transform;
        Vector3 Center(int x, int y) => RuntimeCookerBackgroundSurface.ReadCellCenterWorld(grid,
            new Vector3Int(x, y, entry.GridPosition.Z));
        var center = Center(entry.GridPosition.X, entry.GridPosition.Y);
        var right = Center(checked(entry.GridPosition.X + 1), entry.GridPosition.Y);
        var up = Center(entry.GridPosition.X, checked(entry.GridPosition.Y + 1));
        var width = MathF.Abs(right.x - center.x);
        var height = MathF.Abs(up.y - center.y);
        var position = anchor.position;
        // 当前游戏桌格为 XY 平面的矩形网格；未来版本形状或锚点不匹配时停止显示，避免错误贴标。
        if (!Finite(center) || !Finite(right) || !Finite(up) || !Finite(position) || width <= 0 || height <= 0
            || MathF.Abs(right.y - center.y) > .001f || MathF.Abs(up.x - center.x) > .001f
            || MathF.Abs(right.z - center.z) > .001f || MathF.Abs(up.z - center.z) > .001f
            || MathF.Abs(position.x - center.x) > .001f || MathF.Abs(position.y - center.y) > .001f || MathF.Abs(position.z - center.z) > .001f)
            throw new InvalidOperationException("cooker grid anchor mismatch");
        // 网格位置验证使用 CookAnimator 根；实际背景挂载使用它明确持有的 SpriteRenderer。
        // 原资源中二者之间隔着动态 SortingGroup，挂根会丢失组排序；源图标还有(-0.5,-0.5)偏移，
        // 所以不能用源图标位置冒充桌格中心。Create 保留世界变换，Apply 再设置精确桌格位置。
        var renderAnchor = source.transform;
        if (!RuntimeReflectionUtility.TryReadNativeObjectPointer(renderAnchor, out var pointer) || pointer == 0)
            throw new InvalidOperationException("cooker renderer anchor identity unavailable");
        return new AnchorSource(renderAnchor, pointer, source);
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    private static bool IsCurrent(RuntimeUiTargetSetSnapshot targetSet)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        return lifecycle.IsActive && lifecycle.Generation == targetSet.SessionGeneration && ReferenceEquals(Volatile.Read(ref _desiredTargetSet), targetSet);
    }
    // 单调修订戳覆盖同步 Begin+Complete：即使深度已归零且目标没换，也不能续用旧调用栈。
    private static bool IsCurrent(RuntimeUiTargetSetSnapshot targetSet, long revision) =>
        !_suspended && _topologyMutationDepth == 0 && _sourceRevision == revision && IsCurrent(targetSet);
    private static bool HasCookerHighlightTargets(RuntimeUiTargetSetSnapshot targetSet)
    {
        for (var index = 0; index < targetSet.Targets.Count; index++)
            if (targetSet.Targets[index].CookerHighlightEnabled) return true;
        return false;
    }

    private static void ReleaseVisualLocked(string key)
    {
        PreparedSurfaces.Remove(key);
        SourcePreparations.Remove(key);
        if (IdleVisuals.Remove(key, out var cached)) DisposeOwnedLocked(cached.Visual.Blocks);
        if (!ActiveVisuals.Remove(key, out var active)) return;
        DisposeOwnedLocked(active.Blocks);
    }

    private static void DisposeOwnedLocked(RuntimeCookerColorBlocks blocks)
    {
        if (Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId) blocks.Dispose();
        else PendingDisposals.Add(blocks);
    }

    /// <summary>仅主线程的正常声明撤回允许进入池；故障、暂停、跨代和拓扑变更仍完整释放。</summary>
    private static void RetainIdleLocked(string key)
    {
        PreparedSurfaces.Remove(key); SourcePreparations.Remove(key); PendingSurfaces.Remove(key);
        if (!ActiveVisuals.Remove(key, out var active)) return;
        var revision = _sourceRevision;
        active.Blocks.Hide();
        var retainable = active.Blocks.CanRetainIdle;
        // SetActive/资源存活检查也可能同步重入撤回。该对象已从Active移出，ReleaseAll无法
        // 替我们回收，因此必须在入池前重新核对修订与经营门槛，不能在暂停后复活一个隐藏条目。
        bool StillCurrent() => !_suspended && _topologyMutationDepth == 0 && revision == _sourceRevision
            && RuntimeNightBusinessLifecycle.Snapshot.IsActive && RuntimeNightBusinessLifecycle.Snapshot.Generation == active.Session;
        if (!retainable || !StillCurrent())
        {
            DisposeOwnedLocked(active.Blocks);
            if (!StillCurrent()) RequestIdleMaskReleaseLocked();
            return;
        }
        if (IdleVisuals.Remove(key, out var previous)) DisposeOwnedLocked(previous.Visual.Blocks);
        while (IdleVisuals.Count >= MaximumIdleVisuals)
        {
            var oldest = IdleVisuals.OrderBy(pair => pair.Value.Sequence).First().Key;
            var evicted = IdleVisuals[oldest]; IdleVisuals.Remove(oldest); DisposeOwnedLocked(evicted.Visual.Blocks);
        }
        if (!StillCurrent()) { DisposeOwnedLocked(active.Blocks); RequestIdleMaskReleaseLocked(); return; }
        IdleVisuals.Add(key, (active, ++_idleSequence));
    }

    private static void RetainAllIdleLocked()
    {
        if (ActiveVisuals.Count == 0 && PendingSurfaces.Count == 0 && PreparedSurfaces.Count == 0 && SourcePreparations.Count == 0) return;
        _sourceRevision++;
        foreach (var key in ActiveVisuals.Keys.ToArray()) RetainIdleLocked(key);
        PendingSurfaces.Clear(); PreparedSurfaces.Clear(); SourcePreparations.Clear(); _surfaceGeneration = 0;
        _continuingKey = ""; _continuingGrants = 0; _nextScanAt = 0f;
    }
    private static void ReleaseAllLocked()
    {
        _sourceRevision++;
        PendingSurfaces.Clear(); PreparedSurfaces.Clear(); SourcePreparations.Clear(); _surfaceGeneration = 0;
        _continuingKey = ""; _continuingGrants = 0;
        // 先在纯托管阶段摘下全部所有权，再处理可能同步回调的Unity资源。
        // 若Dispose中的SetActive重新进入Suspend/拓扑屏障，内层只能看到空活动/空闲集合，
        // 不能修改外层正在遍历的字典，也不会重复取得尚未回收的后续项。
        foreach (var active in ActiveVisuals.Values)
            PendingDisposals.Add(active.Blocks);
        foreach (var idle in IdleVisuals.Values)
            PendingDisposals.Add(idle.Visual.Blocks);
        ActiveVisuals.Clear();
        IdleVisuals.Clear();
        StaleKeys.Clear();
        if (Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId) DrainDisposalsLocked();
    }
    private static void DrainDisposalsLocked()
    {
        // 原生回调可以同步请求第二次回收；只能追加队列/置位，不能递归枚举同一List。
        // 当前批次已从队列移除，外层会继续处理回调追加项，并在全部租约归还后清理闲置遮罩。
        if (_drainingDisposals) return;
        _drainingDisposals = true;
        try
        {
            while (PendingDisposals.Count > 0 || _releaseIdleMasks)
            {
                if (PendingDisposals.Count > 0)
                {
                    var batch = PendingDisposals.ToArray();
                    PendingDisposals.Clear();
                    foreach (var blocks in batch) blocks.Dispose();
                }
                if (_releaseIdleMasks)
                {
                    _releaseIdleMasks = false;
                    RuntimeCookerAlphaMask.ReleaseUnused();
                }
            }
        }
        finally { _drainingDisposals = false; }
    }
    private static void RequestIdleMaskReleaseLocked()
    {
        _releaseIdleMasks = true;
        if (Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId) DrainDisposalsLocked();
    }

    // 仅自有视觉及纯值身份跨帧保留。游戏 Transform 只在本次扫描 Candidate 的局部生命周期内存在。
    private sealed record SourcePreparation(RuntimeCookerGridPosition Position, long Session,
        nint Anchor, int AnchorInstance, RuntimeCookerBackgroundSurface.SourceIdentity? Identity);
    // 仅作为当前调用栈的返回值，避免为拆分的锚点核验额外分配包装记录；不得放入跨帧容器。
    private readonly record struct AnchorSource(Transform Anchor, nint Pointer, SpriteRenderer Source);
    private readonly record struct PreparedSurface(RuntimeCookerBackgroundSurface.SourceIdentity Identity,
        nint Anchor, int AnchorInstance, long Session, Vector3 Position, Matrix4x4 Geometry,
        int Layer, int SortingLayer, int SortingOrder, nint Regional);
    private sealed record ActiveVisual(RuntimeCookerColorBlocks Blocks, nint AnchorPointer, int AnchorInstance, long Session,
        RuntimeCookerBackgroundSurface.SourceIdentity SourceIdentity,
        RuntimeCookerBackgroundSurface.SortingDiagnostics? Diagnostics = null,
        PreparedSurface? DiagnosticSurface = null, string DiagnosticGeometry = "", string DiagnosticStatus = "");
    private sealed record Candidate(Transform Anchor, nint AnchorPointer, RuntimeUiTargetKinds Claims,
        SpriteRenderer Source, RuntimeCookerBackgroundSurface Surface);
}
