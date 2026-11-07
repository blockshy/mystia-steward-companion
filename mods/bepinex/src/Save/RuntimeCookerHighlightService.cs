using System.Reflection;
using UnityEngine;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在厨具摆放区的原生交互背景形状内绘制多订单分色。目标集逐笔保存订单声明，显示仅合并同色；
/// 不改写交互图块身份、厨具、蒸汽或成品，也不按截图比例推算独立标记的位置。
/// </summary>
internal static class RuntimeCookerHighlightService
{
    private const float ScanIntervalSeconds = 1.25f;
    private static readonly object VisualRoot = new();
    private static readonly Dictionary<string, ActiveVisual> ActiveVisuals = new(StringComparer.Ordinal);
    private static readonly List<string> StaleKeys = new();
    // 仅存 Mod 自有视觉；非主线程关闭时延迟到下一次主线程 Tick 释放 Unity 资源。
    private static readonly List<RuntimeCookerColorBlocks> PendingDisposals = new();
    private static bool _releaseIdleMasks;
    private static RuntimeUiTargetSetSnapshot _desiredTargetSet = RuntimeUiTargetSetSnapshot.Disabled;
    private static long _appliedTargetGeneration;
    private static bool _suspended = true;
    private static int _topologyMutationDepth;
    private static float _nextScanAt;
    private static string _status = "disabled";
    // 跨帧仅保留精确控制器键和游标，不保存目录项、Transform、Sprite或Candidate。
    // 游标在目标版本变化时也保留，使持续更新的目标不会总从第一口锅重建。
    private static readonly HashSet<string> PendingSurfaces = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, PreparedSurface> PreparedSurfaces = new(StringComparer.Ordinal);
    private static string _surfaceCursor = "";
    private static string _continuingKey = "";
    private static int _continuingGrants;
    private static long _surfaceGeneration;

    public static string Status
    {
        get
        {
            var desired = Volatile.Read(ref _desiredTargetSet);
            lock (VisualRoot)
                return $"{_status}; desired={desired.Generation}/session:{desired.SessionGeneration}; applied={_appliedTargetGeneration}; cookers={ActiveVisuals.Count}; suspended={_suspended}; topologyMutationDepth={_topologyMutationDepth}";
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
            if (!lifecycle.IsActive || desired.SessionGeneration != lifecycle.Generation || !HasCookerHighlightTargets(desired))
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Cooker);
                ReleaseAllLocked();
                if (!lifecycle.IsActive || desired.SessionGeneration != lifecycle.Generation || desired.Generation == 0)
                    RequestIdleMaskReleaseLocked();
                _status = "disabled";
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
            foreach (var key in StaleKeys) ReleaseVisualLocked(key);
        }
        // 普通帧只有存活检查，不分配集合、不修改渲染属性；扫描沿用既有低频目录检查。
        if (Time.realtimeSinceStartup >= _nextScanAt) ScanAndApply(desired);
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

    private static void ScanAndApply(RuntimeUiTargetSetSnapshot targetSet)
    {
        using var scanScope = RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.scan");
        lock (VisualRoot)
        {
            if (_suspended || _topologyMutationDepth > 0 || !IsCurrent(targetSet)) return;
            _nextScanAt = Time.realtimeSinceStartup + ScanIntervalSeconds;
        }
        try
        {
            // 目录与安全撤回不受视觉预算限制。只保存本调用栈的目录项，先核验全部当前身份。
            IReadOnlyList<RuntimeCookerControllerEntry> entries;
            var live = new Dictionary<string, RuntimeUiTargetKinds>(StringComparer.Ordinal);
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.directory"))
            {
            if (!RuntimeCookerReflection.TryReadLockedCookerPositions(out var lockedPositions, out var lockStatus))
                throw new InvalidOperationException(lockStatus);
            var cookSystem = RuntimeCookerReflection.GetCookSystemManager()
                ?? throw new InvalidOperationException("cooker system unavailable");
            if (!RuntimeCookerReflection.TryReadCookerControllerEntriesFromCookSystem(cookSystem, lockedPositions, out entries, out var directoryStatus))
                throw new InvalidOperationException(directoryStatus);
            foreach (var entry in entries)
            {
                if (lockedPositions.Contains(entry.GridPosition)) continue;
                if (!RuntimeCookerReflection.TryReadCookerControllerState(entry.Controller, out var state, out var stateStatus))
                    throw new InvalidOperationException(stateStatus);
                if (!state.CouldOpen) throw new InvalidOperationException("unclassified unavailable cooker");
                if (state.IsEmptyDesk) continue;
                var claims = RuntimeUiTargetKinds.None;
                foreach (var cookerTypeId in state.TypeIds) claims |= targetSet.GetCookerClaims(cookerTypeId);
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
            }
            }
            lock (VisualRoot)
            {
                if (_suspended || _topologyMutationDepth > 0 || !IsCurrent(targetSet)) return;
                StaleKeys.Clear();
                foreach (var key in ActiveVisuals.Keys)
                    if (!live.ContainsKey(key)) StaleKeys.Add(key);
                foreach (var key in StaleKeys) ReleaseVisualLocked(key);
                foreach (var pair in ActiveVisuals) pair.Value.Blocks.HideIfColorsChanged(live[pair.Key], targetSet.Palette);
                if (_surfaceGeneration != targetSet.Generation || PendingSurfaces.Count == 0)
                {
                    PendingSurfaces.Clear();
                    foreach (var key in live.Keys) PendingSurfaces.Add(key);
                    _surfaceGeneration = targetSet.Generation;
                }
                PendingSurfaces.RemoveWhere(key => !live.ContainsKey(key));
                foreach (var key in PreparedSurfaces.Keys.Where(key => !live.ContainsKey(key)).ToArray()) PreparedSurfaces.Remove(key);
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
                        do
                        {
                            // 每个步骤都只使用本次主线程栈中新解析的原生包装。即使同一许可内
                            // 合并少量热步骤，也重新核验当前目标/来源，不能续用过期Candidate。
                            var entry = entries.First(value => value.ControllerIdentity == key);
                            Candidate? candidate;
                            using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.surface"))
                                candidate = ReadCookerAnchor(entry, ReadReferenceGrid(), live[key]);
                            if (!IsCurrent(targetSet))
                            {
                                foreach (var stale in ActiveVisuals.Values) stale.Blocks.Hide();
                                PendingSurfaces.Clear(); PreparedSurfaces.Clear(); _nextScanAt = 0f;
                                return;
                            }
                            if (candidate == null) { ReleaseVisualLocked(key); complete = true; break; }
                            var sourceIdentity = RuntimeCookerBackgroundSurface.ReadIdentity(entry.GridPosition);
                            var anchorInstance = candidate.Anchor.GetInstanceID();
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
                                // 来源核实本身是一个步骤。首次昂贵surface读取后先交还本帧；
                                // 记录只有纯值，不持有Sprite/Transform/目录包装或原生数组。
                                PreparedSurfaces[key] = stamp;
                                if (ActiveVisuals.TryGetValue(key, out active)) active.Blocks.Hide();
                            }
                            else if (!ActiveVisuals.TryGetValue(key, out active))
                            {
                                RuntimeCookerColorBlocks blocks;
                                using (RuntimePerformanceDiagnostics.MeasureStage("ui.cooker.create"))
                                    blocks = RuntimeCookerColorBlocks.Create(candidate.Anchor);
                                active = new ActiveVisual(blocks, candidate.AnchorPointer, anchorInstance,
                                    targetSet.SessionGeneration, sourceIdentity);
                                ActiveVisuals.Add(key, active);
                            }
                            else
                            {
                                ActiveVisuals[key] = active = active with { SourceIdentity = sourceIdentity };
                                complete = active.Blocks.ApplyStep(candidate.Claims, targetSet.Palette,
                                    candidate.Surface, targetSet.SessionGeneration);
                                if (!IsCurrent(targetSet))
                                {
                                    // 原生资源操作可能同步回调并撤销目标。渲染发生前再关一次发布门，
                                    // 不允许旧许可完成的自有节点留到下一帧才被撤回。
                                    active.Blocks.Hide(); PendingSurfaces.Clear(); PreparedSurfaces.Clear();
                                    _nextScanAt = 0f;
                                    return;
                                }
                                if (complete)
                                    _status = "active: cooker native placement bands; "
                                        + $"sprite:{candidate.Surface.Sprite.Pointer:x}/template:{candidate.Surface.TemplatePointer:x}"
                                        + $"/position:{candidate.Surface.Position.x:F3},{candidate.Surface.Position.y:F3},{candidate.Surface.Position.z:F3}"
                                        + $"/sorting:{candidate.Surface.SortingLayer}:{candidate.Surface.SortingOrder}"
                                        + $"/anchor:{candidate.AnchorPointer:x}/{candidate.Surface.SortingContext}/{active.Blocks.GeometryStatus}";
                            }
                            steps++;
                            // 每个步骤完成后才检查软预算；一个原生调用不能被中断。每许可至多
                            // 四步防止单锅独占，热态可合并微步骤，避免八锅积成长时间空白。
                        } while (!complete && steps < 8 && (!RuntimeVisualWorkBudget.IsFrameBudgetActive
                            || steps < 4 && RuntimeVisualWorkBudget.CanContinueBatch(started, steps)));
                        if (!complete) PendingSurfaces.Add(key);
                        // 先让一口稳定锅完成六个阶段，避免八锅按阶段齐步前进导致长时间
                        // 全部空白；最多连续六次许可后强制轮换，持续变动的前锅不能饿死后锅。
                        if (complete || _continuingGrants >= 6)
                        { _surfaceCursor = key; _continuingKey = ""; _continuingGrants = 0; }
                    }
                    catch (Exception exception)
                    {
                        _surfaceCursor = key; _continuingKey = ""; _continuingGrants = 0;
                        ReleaseVisualLocked(key);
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
        var visual = RuntimeReflectionUtility.GetMemberValue(entry.Controller, "visual");
        if (visual?.GetType().FullName != "NightScene.UI.CookingUtility.CookAnimator" || visual is not Component component)
            throw new InvalidOperationException("cooker visual identity unavailable");
        var source = RuntimeReflectionUtility.GetMemberValue(visual, "m_CookerSpriteRenderer") as SpriteRenderer
            ?? throw new InvalidOperationException("cooker renderer identity unavailable");
        if (!source.transform.IsChildOf(component.transform))
            throw new InvalidOperationException("cooker renderer is outside its visual hierarchy");
        if (!source.enabled || !component.gameObject.activeInHierarchy || !source.gameObject.activeInHierarchy) return null;
        var anchor = component.transform;
        var method = grid.GetType().GetMethod("GetCellCenterWorld", BindingFlags.Instance | BindingFlags.Public,
            null, new[] { typeof(Vector3Int) }, null);
        if (method == null || method.ReturnType != typeof(Vector3)) throw new InvalidOperationException("grid geometry unavailable");
        Vector3 Center(int x, int y) => method.Invoke(grid, new object[] { new Vector3Int(x, y, entry.GridPosition.Z) }) is Vector3 center
            ? center : throw new InvalidOperationException("grid center unavailable");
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
        return new Candidate(renderAnchor, pointer, claims, RuntimeCookerBackgroundSurface.Read(entry.GridPosition, source));
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.x) && float.IsFinite(value.y) && float.IsFinite(value.z);
    private static bool IsCurrent(RuntimeUiTargetSetSnapshot targetSet)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        return lifecycle.IsActive && lifecycle.Generation == targetSet.SessionGeneration && ReferenceEquals(Volatile.Read(ref _desiredTargetSet), targetSet);
    }
    private static bool HasCookerHighlightTargets(RuntimeUiTargetSetSnapshot targetSet)
    {
        for (var index = 0; index < targetSet.Targets.Count; index++)
            if (targetSet.Targets[index].CookerHighlightEnabled) return true;
        return false;
    }

    private static void ReleaseVisualLocked(string key)
    {
        PreparedSurfaces.Remove(key);
        if (!ActiveVisuals.Remove(key, out var active)) return;
        if (Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId) active.Blocks.Dispose();
        else PendingDisposals.Add(active.Blocks);
    }
    private static void ReleaseAllLocked()
    {
        PendingSurfaces.Clear(); PreparedSurfaces.Clear(); _surfaceGeneration = 0;
        _continuingKey = ""; _continuingGrants = 0;
        var isMainThread = Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId;
        foreach (var active in ActiveVisuals.Values)
            if (isMainThread) active.Blocks.Dispose(); else PendingDisposals.Add(active.Blocks);
        ActiveVisuals.Clear();
        StaleKeys.Clear();
        if (isMainThread) DrainDisposalsLocked();
    }
    private static void DrainDisposalsLocked()
    {
        foreach (var blocks in PendingDisposals) blocks.Dispose();
        PendingDisposals.Clear();
        if (_releaseIdleMasks)
        {
            RuntimeCookerAlphaMask.ReleaseUnused();
            _releaseIdleMasks = false;
        }
    }
    private static void RequestIdleMaskReleaseLocked()
    {
        _releaseIdleMasks = true;
        if (Environment.CurrentManagedThreadId == RuntimeNightBusinessLifecycle.Snapshot.ThreadId) DrainDisposalsLocked();
    }

    // 仅自有视觉及纯值身份跨帧保留。游戏 Transform 只在本次扫描 Candidate 的局部生命周期内存在。
    private readonly record struct PreparedSurface(RuntimeCookerBackgroundSurface.SourceIdentity Identity,
        nint Anchor, int AnchorInstance, long Session, Vector3 Position, Matrix4x4 Geometry,
        int Layer, int SortingLayer, int SortingOrder, nint Regional);
    private sealed record ActiveVisual(RuntimeCookerColorBlocks Blocks, nint AnchorPointer, int AnchorInstance, long Session,
        RuntimeCookerBackgroundSurface.SourceIdentity SourceIdentity);
    private sealed record Candidate(Transform Anchor, nint AnchorPointer, RuntimeUiTargetKinds Claims,
        RuntimeCookerBackgroundSurface Surface);
}
