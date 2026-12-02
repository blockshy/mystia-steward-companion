using System.Reflection;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MystiaStewardCompanion.Save;
using UnityEngine;

namespace MystiaStewardCompanion.Ui;

/// <summary>
/// 资源准备只消费控制器已经确认的托管场景事实。先观察一次真实就绪场景，下一次正常
/// Update才允许准备自有字体，避免在场景切换回调中增加Unity工作；未知/加载场景不放行。
/// Main是游戏已使用的精确主菜单场景名，可覆盖不经过经营准备页的直接特殊挑战入口。
/// </summary>
internal sealed class GameFocusResourcePreparationGate
{
    private string _readyScene = "";
    internal bool Observe(string scene, bool enabled, bool runtimeLoaded, bool prepReady)
    {
        var ready = enabled && !string.IsNullOrEmpty(scene) && (prepReady || string.Equals(scene, "Main", StringComparison.Ordinal)
            || runtimeLoaded && string.Equals(scene, "Day", StringComparison.Ordinal));
        if (!ready) { Reset(); return false; }
        if (string.Equals(_readyScene, scene, StringComparison.Ordinal)) return true;
        _readyScene = scene;
        return false;
    }
    internal void Reset() => _readyScene = "";
}

/// <summary>
/// 游戏内的Flutter专注卡片展示层。只消费已冻结的身份、文字、颜色及图片键，不计算候选、不读游戏对象。
/// 节点均由 Mod 创建；正文穿透，只有顶部移动带与边缘接收 UGUI 指针事件，不接管游戏输入或暂停状态。
/// 图像解码、节点布局和销毁均在Unity主线程进行；图像后台读取由独立有界缓存承载。
/// </summary>
internal sealed partial class RuntimeGameFocusOverlay : IDisposable
{
    private readonly Action<string>? _failure;
    /// <summary>仅在自有卡片完成排版、对应方案的菜酒、合计或超额发生变化时发布。回调接收纯托管展示值。</summary>
    internal Action<string, GameFocusOverlayGroup>? AmountPresented { private get; init; }
    private readonly RuntimeGameFocusImageCache _images;
    private readonly List<CardVisual> _cards = new();
    // _cards 仅拥有至多64张自有卡片；顺序映射单独保存，避免插入/删除订单时把后续
    // 相同身份的卡片误当成新订单重做文本测量与标签布局。空槽尚未获预算，绝不提前建Unity节点。
    private readonly List<CardVisual?> _orderedCards = new();
    private readonly List<ImageVisual> _borders = new();
    // 仅缓存本渲染器独占组件最后成功写入的纯值。采用CLR引用相等，避免Unity重载相等运算
    // 解引用原生对象；随整棵自有视图销毁清空，不把旧场景对象或失败写入当作有效状态。
    private readonly Dictionary<object, (int Rgb, float Alpha)> _writtenColors = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<RectTransform, RectState> _writtenRects = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, long> _rowObservedTicks = new(StringComparer.Ordinal);
    private long _renderTicks, _completedContent, _readyTotalFrames, _readyMaximumFrames, _cancelledContent;
    // 由控制器只在五秒诊断窗口读取；这里是本实例累计值，不是每窗口新增数量。
    // ready表示正文/样式完成并可见，图片允许暂用占位；不把等待延迟冒充CPU执行scope。
    /// <summary>
    /// 主线程排出性能窗口时核对已分配颜色与该订单的自有图形节点。分子只计已激活、已写入
    /// 对应颜色和非零矩形的色条，分母计本次投影中应有色条的卡片。它们是采样时的节点状态，
    /// 不代表每帧的持续时间或 GPU 像素，也不查询游戏场景中的订单和对象。
    /// </summary>
    internal string PresentationDiagnostics
    {
        get
        {
            var assigned = 0;
            var active = 0;
            var count = ShouldShow ? Math.Min(64, _frame.Rows.Count) : 0;
            for (var i = 0; i < count; i++)
            {
                var row = _frame.Rows[i];
                if (!row.ShowColorBand || row.HighlightHex == null) continue;
                assigned++;
                if (i >= _orderedCards.Count || _orderedCards[i] is not { } card
                    || card.Row?.Identity != row.Identity || card.Accent.Root == null || !card.Accent.Root.activeInHierarchy) continue;
                if (_writtenRects.TryGetValue(card.Accent.Rect, out var rect) && rect.Width > 0 && rect.Height > 0
                    && _writtenColors.TryGetValue(card.Accent.Component, out var color)
                    && color.Alpha > 0 && color.Rgb == ParseColor(row.HighlightHex)) active++;
            }
            return $"scope=overlay-lifetime; completed={_completedContent}; totalFrames={_readyTotalFrames}; maxFrames={_readyMaximumFrames}; cancelled={_cancelledContent}; unit=Update-ticks; ready=visible-content-with-image-placeholders; activeBands={active}/{assigned}";
        }
    }
    private GameFocusOverlaySettings _settings = new();
    private GameFocusOverlayFrame _frame = GameFocusOverlayFrame.Hidden;
    private long _firstRowsGeneration;
    private long _deferredRowsGeneration;

    /// <summary>
    /// 同一营业代次仅在首次从空面板添加订单时，让出刚发布快照的这一帧。只保存代次，
    /// 下次 Update 重新取得现场快照、方案和权限；换单、清空及已有卡片的撤销仍即时执行。
    /// </summary>
    internal bool DeferFirstRows(long generation, bool publishedThisUpdate, bool hasIncomingRows)
    {
        if (!hasIncomingRows || generation <= 0 || generation == _firstRowsGeneration) return false;
        _firstRowsGeneration = generation;
        if (!publishedThisUpdate || _frame.Rows.Count != 0 || _frame.Visible && _frame.Generation != generation) return false;
        _deferredRowsGeneration = generation;
        return true;
    }

    /// <summary>只为刚让帧的首次投影检查一次视觉软预算，持续来单不能反复推迟布局。</summary>
    internal bool TakeDeferredProjection(long generation)
    {
        var matches = generation > 0 && generation == _deferredRowsGeneration;
        _deferredRowsGeneration = 0;
        return matches;
    }

    /// <summary>仅对实际待创建、布局、样式工作细分 Tick 开销；稳定显示不增加逐帧子计时。</summary>
    internal bool HasPendingPresentation => ShouldShow && (_layoutDirty || _styleDirty || _root is null);
    private GameFocusOverlayRect _rect;
    private GameObject? _root;
    private ImageVisual? _panel;
    private RectTransform? _viewport;
    private TextVisual? _emptyState;
    private object? _font;
    private Texture2D? _shapeTexture;
    private Sprite? _shape;
    private Texture2D? _outlineTexture;
    private Sprite? _outline;
    private UiMembers? _members;
    private bool _disposed, _layoutDirty, _styleDirty;
    // 与客户端的短暂刷新窗口一致。没有借用旧高度的卡片时，稳定 Tick 连时钟都不读取。
    private const float HeightGraceSeconds = 3;
    private float _nextHeightExpiry = float.PositiveInfinity;
    private int _screenWidth, _screenHeight;
    private float _nextRetryAt;
    private string _lastFailure = "";
    private int _initializationStep;

    public RuntimeGameFocusOverlay(Func<string, string, byte[]?> readImage, Action<string>? onFailure = null,
        Func<long, GameFocusOverlayLayout, GameFocusOverlayGeometry.Handle, Task<bool>>? saveLayout = null)
    {
        _failure = onFailure;
        _saveLayout = saveLayout;
        _images = new(readImage, onFailure);
    }

    /// <summary>只在内容/外观真正改变时置脏；普通快照反复发布同一张卡片不会重新计算标签布局。</summary>
    public void Apply(GameFocusOverlaySettings settings, GameFocusOverlayFrame frame, long revision = 0)
    {
        if (_disposed) return;
        var previouslyVisible = ShouldShow;
        var next = settings.Normalize();
        if (revision != _layoutRevision || frame.Generation != _frame.Generation || !frame.Visible || !next.Enabled)
            ResetWindowGesture();
        _layoutRevision = revision;
        var contentChanged = !SameFrame(_frame, frame);
        if (next.Content != _settings.Content)
            foreach (var card in _cards) { card.LastReadyHeight = 0; card.HeightExpiry = 0; }
        if (contentChanged)
        {
            ReconcileCardIdentities(frame);
        }
        _layoutDirty |= next != _settings || contentChanged;
        _styleDirty |= next != _settings || contentChanged;
        _settings = next; _frame = frame;
        if (!ShouldShow)
        {
            RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Focus);
            RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Image);
            // 经营结束只撤回视图；字体/固定形状属于本控制器，跨经营有界复用。
            DestroyVisuals(releaseResources: !_settings.Enabled);
            _images.Apply("", Array.Empty<string>());
        }
        else if (contentChanged || !previouslyVisible)
            _images.Apply(frame.MediaGeneration, ImageKeys(frame));
    }

    // 是否保留面板由启用状态与经营生命周期决定，不能再由当前订单数量决定。
    // 零订单、显示过滤后零行或短暂没有完整订单时，只隐藏卡片并显示空态；不借用旧订单补位。
    private bool ShouldShow => _settings.Enabled && _frame.Visible && _frame.Generation > 0;
    private float Scale => _settings.FontSize / 16f;
    private bool Dark => _settings.Theme == "dark";

    /// <summary>
    /// 先保留全部唯一、同代的精确身份，再把未占用的自有卡片分给新行；不能先从池中
    /// 随便取一张而抢走稍后才出现的旧身份。歧义身份不享受快捷复用，仍按普通重绑路径处理。
    /// 这里仅移动托管引用和撤回旧显示，真正创建节点仍服从LayoutVisuals的公平预算。
    /// </summary>
    private void ReconcileCardIdentities(GameFocusOverlayFrame frame)
    {
        var count = Math.Min(64, frame.Rows.Count);
        var rows = frame.Rows.Take(count).ToArray();
        var uniqueRows = rows.GroupBy(row => row.Identity, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var existing = _cards.Where(card => card.Row != null)
            .GroupBy(card => card.Row!.Identity, StringComparer.Ordinal).Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var assigned = new HashSet<CardVisual>();
        _orderedCards.Clear();
        for (var index = 0; index < count; index++)
        {
            var row = rows[index];
            CardVisual? card = null;
            if (_frame.Generation == frame.Generation && uniqueRows.ContainsKey(row.Identity)
                && existing.TryGetValue(row.Identity, out var matched))
            { card = matched; assigned.Add(card); }
            _orderedCards.Add(card);
            if (card == null || !SameRow(card.Row, row)) _rowObservedTicks[row.Identity] = _renderTicks + 1;
        }
        for (var index = 0; index < count; index++)
        {
            if (_orderedCards[index] != null) continue;
            var spare = _cards.FirstOrDefault(card => !assigned.Contains(card));
            if (spare != null) { assigned.Add(spare); _orderedCards[index] = spare; }
        }
        var currentRows = new Dictionary<CardVisual, GameFocusOverlayRow>();
        for (var index = 0; index < count; index++)
            if (_orderedCards[index] is { } card) currentRows.Add(card, rows[index]);
        foreach (var card in _cards)
        {
            if (_frame.Generation == frame.Generation && currentRows.TryGetValue(card, out var row)
                && SameRow(card.Row, row) && (!card.FieldsWithdrawn || card.Steps != null))
            {
                // 开关只改变独立的顶部图形，即使本帧没有正文排版额度，也立即热切换。
                if (card.ShowColorBand != row.ShowColorBand) ApplyIdentityColor(card, row.HighlightHex, row.ShowColorBand);
                continue;
            }
            // 已确认的同笔订单保留自己的卡框、位置和识别色。差异字段当帧撤下，
            // 防止已送酒/菜、失效预算或旧配方在分帧测量期间仍被看作当前事实。
            if (card.Placed && _frame.Generation == frame.Generation && currentRows.TryGetValue(card, out row)
                && uniqueRows.ContainsKey(row.Identity) && card.Row?.Identity == row.Identity)
                RetainCurrentFields(card, row);
            else
            {
                card.Placed = false;
                card.LastReadyHeight = 0;
                card.HeightExpiry = 0;
                SetVisible(card.Background.Root, false);
            }
            if (card.Steps != null || card.ReadyToCount) _cancelledContent++;
            card.Steps?.Dispose(); card.Steps = null; card.ReadyToCount = false;
        }
        var identities = rows.Select(row => row.Identity).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _rowObservedTicks.Keys.Where(key => !identities.Contains(key)).ToArray()) _rowObservedTicks.Remove(key);
    }

    private void RetainCurrentFields(CardVisual card, GameFocusOverlayRow row)
    {
        // 两次 Apply 之间可能没有任何可用于排版的 Tick。即使新值恢复成上次完成值，
        // 上一条中间快照已经撤回过字段，仍须走一次正式布局提交来恢复这些节点。
        card.FieldsWithdrawn = true;
        if (!row.KeepHeightWhileRefreshing) card.HeightExpiry = 0;
        ApplyIdentityColor(card, row.HighlightHex, row.ShowColorBand);
        if (card.HeadingSource != row.Heading || card.BudgetSource != row.BudgetLabel) SetVisible(card.Heading.Root, false);
        for (var i = 0; i < card.Badges.Count; i++)
            if (i >= row.Badges.Count || card.Badges[i].Tag != row.Badges[i]) SetVisible(card.Badges[i].Border.Root, false);
        for (var i = 0; i < card.Avatars.Count; i++)
            if (i >= Math.Max(1, row.AvatarKeys.Count) || card.Avatars[i].Key != row.AvatarKeys.ElementAtOrDefault(i))
                SetVisible(card.Avatars[i].Root, false);
        // 第一处变化之后的组可能换行或移动。只保留仍具有相同前缀、内容和位置的已完成组。
        var samePrefix = true;
        for (var i = 0; i < card.Groups.Count; i++)
        {
            var group = card.Groups[i];
            samePrefix &= i < row.Groups.Count && group.Data is { } old && old.Prefix == row.Groups[i].Prefix
                && old.Tags.SequenceEqual(row.Groups[i].Tags);
            if (!samePrefix) SetVisible(group.Root, false);
        }
    }

    /// <summary>识别色由当前行独立提供。即使本帧无排版额度，撤销或换色也不等旧配方重排完毕。</summary>
    private void ApplyIdentityColor(CardVisual card, string? color, bool showBand)
    {
        card.DisplayColor = color;
        card.ShowColorBand = showBand;
        SetVisible(card.Accent.Root, color != null && showBand);
        Colorize(card.Background.Component, ParseColor(color), .11f * BackgroundAlpha);
        if (color != null && showBand) Colorize(card.Accent.Component, ParseColor(color), ForegroundAlpha);
    }

    /// <summary>
    /// 仅由真实准备场景就绪后的Unity Update调用。不开面板、不读订单；禁用时不准备资源。
    /// 原生字体创建仍为不可中断的一次调用，预算只避免和其它重建叠加。
    /// </summary>
    internal void PrepareResources(GameFocusOverlaySettings settings)
    {
        if (_disposed || !settings.Enabled) return;
        if (Time.unscaledTime < _nextRetryAt) return;
        try
        {
            if (_initializationStep > 1 && (_font is not UnityEngine.Object liveFont || liveFont == null))
                DestroyVisuals();
            while (_initializationStep < 3 && RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus))
                CreateVisualsStep();
        }
        catch (Exception error) { HandleVisualFailure(error); }
    }

    private void HandleVisualFailure(Exception error)
    {
        DestroyVisuals(); _nextRetryAt = Time.unscaledTime + 5f;
        var reason = error.GetBaseException().Message;
        if (_lastFailure != reason)
        { _lastFailure = reason; _failure?.Invoke("游戏内专注显示暂不可用：" + reason); }
    }

    /// <summary>稳定帧只核对资源、屏幕尺寸和有界图片作业，不读取输入或改变焦点。</summary>
    public void Tick()
    {
        _renderTicks++;
        if (_disposed || !ShouldShow) return;
        try
        {
            if (_initializationStep > 1 && (_font is not UnityEngine.Object liveFont || liveFont == null))
                DestroyVisuals(); // 外部销毁或原生失效必须重新建字库，不能让旧Text引用伪存活字体。
            while (_root == null)
            {
                if (Time.unscaledTime < _nextRetryAt) return;
                if (!RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus)) return;
                CreateVisualsStep();
            }
            var width = Math.Max(1, Screen.width); var height = Math.Max(1, Screen.height);
            if (_screenWidth != width || _screenHeight != height)
            { ResetWindowGesture(); _screenWidth = width; _screenHeight = height; _layoutDirty = true; }
            TickWindowInteraction();
            if (_nextHeightExpiry < float.PositiveInfinity) ExpireWaitingHeights(Time.realtimeSinceStartup);
            if (_layoutDirty)
            {
                _rect = GameFocusOverlayGeometry.Resolve(_settings.Layout, width, height);
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.layout"))
                    _layoutDirty = !LayoutVisuals();
                // 真实订单变化仍会按已确认宽度更新正文。手势期间仅覆盖外壳与裁剪视口，
                // 不让每个像素的宽度变化重新排版全部订单；松开、修订确认后再排一次正文。
                if (_previewRect is { } preview) SetWindowRect(preview);
            }
            if (_styleDirty)
            {
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.style")) ApplyStyle();
                _styleDirty = false;
            }
            if (_images.Tick()) RefreshImages();
            // 首张订单的创建与布局优先于输入把手。只有正文完成后才使用剩余的本帧视觉预算。
            if (!_layoutDirty) StepWindowChrome();
            if (_root != null && !_root.activeSelf) SetVisible(_root, true);
            foreach (var card in _cards)
            {
                if (!card.ReadyToCount || !card.Background.Root.activeSelf) continue;
                var waited = Math.Max(1, _renderTicks - card.PendingSinceTick + 1);
                _completedContent++; _readyTotalFrames += waited; _readyMaximumFrames = Math.Max(_readyMaximumFrames, waited);
                card.ReadyToCount = false;
                ReportChangedAmounts(card);
            }
        }
        catch (Exception error)
        {
            HandleVisualFailure(error);
        }
    }

    /// <summary>Worker 长时间未回包时，单靠主线程时钟也能退回当前等待正文的自然高度。
    /// 仅在最早期限到达时扫描有界卡池；已确认的颜色和身份不受此几何更新影响。</summary>
    private void ExpireWaitingHeights(float now)
    {
        if (now < _nextHeightExpiry) return;
        _nextHeightExpiry = float.PositiveInfinity;
        foreach (var card in _cards)
        {
            if (card.HeightExpiry == 0) continue;
            if (card.HeightExpiry > now) { _nextHeightExpiry = Math.Min(_nextHeightExpiry, card.HeightExpiry); continue; }
            card.HeightExpiry = 0;
            card.LastReadyHeight = 0;
            // 复用已测量的分组，走原有布局提交同步更新分隔线、后续卡片位置与滚动距离。
            // 没有新的就绪结果时，后续等待快照也无法重新启动同一段保高。
            card.FieldsWithdrawn = true;
            _layoutDirty = true;
        }
    }

    // 点单一行、八套方案及各八种做法，另留足主方案说明、八条阻断与当前动作限制。
    // 上限仅裁剪异常输入，池仍在实际布局时按需分帧创建，不会按此容量提前创建 UGUI 节点。
    private const int MaxCardGroups = 1 + GameFocusOverlayContent.MaximumLimit * (1 + GameFocusOverlayContent.MaximumLimit) + 10;

    /// <summary>上次回执随卡片池复用，按完整订单身份区分复用前后的同价订单。库存刷新、改变窗口宽度
    /// 或重复发布同一预算不会重复写入。只核对已布局的方案组；等待推荐的空行不会冒充已给出估价。</summary>
    private void ReportChangedAmounts(CardVisual card)
    {
        if (AmountPresented == null || card.Row is not { } row) return;
        var previous = card.LastPresentedAmounts;
        if (ReferenceEquals(previous, row)) return;
        card.LastPresentedAmounts = row;
        for (var i = 0; i < Math.Min(MaxCardGroups, row.Groups.Count); i++)
        {
            var group = row.Groups[i];
            // 每套方案的最后一个标签为右对齐合计，游戏内每组最多实际创建 32 个标签。
            if (group.Tags.Count is 0 or > 32 || !group.Tags[^1].AlignEnd) continue;
            if (previous?.Identity == row.Identity && i < previous.Groups.Count)
            {
                var before = previous.Groups[i];
                if (before.Prefix == group.Prefix && before.Tags.SequenceEqual(group.Tags)) continue;
            }
            AmountPresented(row.Identity, group);
        }
    }

    private static IEnumerable<string> ImageKeys(GameFocusOverlayFrame frame)
    {
        foreach (var row in frame.Rows.Take(64))
        {
            foreach (var key in row.AvatarKeys.Take(4)) yield return key;
            foreach (var tag in row.Badges.Concat(row.Groups.Take(MaxCardGroups).SelectMany(group => group.Tags.Take(32))))
                if (tag.IconKey != null) yield return tag.IconKey;
        }
    }

    /// <summary>
    /// 初始化分成元数据/字体/固定图形/外壳四个独立帧单元。字体原生创建本身无法中断，但不会再
    /// 与本帧其它高亮创建及全部卡片布局叠加；只有最终外壳就绪后才可能显示内容。
    /// </summary>
    private void CreateVisualsStep()
    {
        if (_initializationStep == 0)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.members"))
                _members ??= UiMembers.Resolve();
            _initializationStep = 1;
            return;
        }
        if (_initializationStep == 1)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.font"))
            {
                _font = _members!.CreateFont.Invoke(null, new object[] { "Microsoft YaHei", 18 })
                    ?? throw new InvalidOperationException("中文字体创建失败");
                // 分帧初始化时，字体先于首个Text创建，普通CLR字段不构成Unity原生组件引用。
                // 显式保护本组件自有字体，避免场景清理未使用资源时卸载它，导致后续测字宽为零、
                // 卡片仅剩图标。保护不转移所有权：禁用、失败或销毁仍由DestroyVisuals统一释放。
                if (_font is not UnityEngine.Object ownedFont || ownedFont == null)
                    throw new InvalidOperationException("中文字体原生对象不可用");
                ownedFont.hideFlags = HideFlags.HideAndDontSave;
            }
            _initializationStep = 2;
            return;
        }
        if (_initializationStep == 2)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.shape")) CreateShape();
            _initializationStep = 3;
            return;
        }
        using var shellScope = RuntimePerformanceDiagnostics.MeasureStage("ui.focus.shell");
        _members ??= UiMembers.Resolve();
        _root = CreateObject("MystiaStewardCompanion.GameFocus", null, _members.Canvas);
        _chromeStage = _saveLayout == null ? -1 : 0;
        SetVisible(_root, false); UnityEngine.Object.DontDestroyOnLoad(_root);
        var canvas = Component(_root, _members.Canvas);
        _members.SetEnum(canvas, "renderMode", 0);
        _members.Set(canvas, "overrideSorting", true); _members.Set(canvas, "sortingOrder", 32760);
        _panel = CreateImage("Panel", _root.transform, rounded: true);
        _viewport = RectOf(CreateObject("ContentViewport", _panel.Root.transform, _members.Mask));
        _emptyState = CreateText("EmptyState", _viewport, false);
        SetText(_emptyState, "当前无可显示订单");
        _members.SetEnum(_emptyState.Component, "alignment", 4); // MiddleCenter，仅正文空态，不新增顶栏。
        foreach (var edge in new[] { "Top", "Bottom", "Left", "Right" })
            _borders.Add(CreateImage("Border" + edge, _panel.Root.transform));
        _layoutDirty = _styleDirty = true;
    }

    /// <summary>
    /// 所有圆角使用本组件一次性生成的白色九宫格精灵，不读取/复制游戏UI纹理。
    /// 静态形状只含alpha，颜色由Image指定；非可读纹理在创建后释放CPU副本，随组件统一销毁。
    /// </summary>
    private void CreateShape()
    {
        const int size = 16; const float radius = 5;
        _shapeTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
        { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        var pixels = new Il2CppStructArray<Color32>(size * size);
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++)
        {
            var dx = Math.Max(0, Math.Abs(x + .5f - size / 2f) - (size / 2f - radius));
            var dy = Math.Max(0, Math.Abs(y + .5f - size / 2f) - (size / 2f - radius));
            var alpha = Math.Clamp(radius + .5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
            pixels[y * size + x] = new Color32(255, 255, 255, (byte)(alpha * 255));
        }
        _shapeTexture.SetPixels32(pixels); _shapeTexture.Apply(false, true);
        _shape = Sprite.Create(_shapeTexture, new Rect(0, 0, size, size), new Vector2(.5f, .5f),
            100, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius), false);
        if (_shape == null) throw new InvalidOperationException("专注卡片圆角创建失败");
        _shape.hideFlags = HideFlags.HideAndDontSave;
        // 独立一像素圆角轮廓避免把半透明边框当作整块底图，再与填充叠加后错误加深标签背景。
        _outlineTexture = new Texture2D(size, size, TextureFormat.RGBA32, false)
        { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++)
        {
            var dx = Math.Max(0, Math.Abs(x + .5f - size / 2f) - (size / 2f - radius));
            var dy = Math.Max(0, Math.Abs(y + .5f - size / 2f) - (size / 2f - radius));
            var distance = MathF.Sqrt(dx * dx + dy * dy);
            var alpha = Math.Clamp(radius + .5f - distance, 0, 1) - Math.Clamp(radius - .5f - distance, 0, 1);
            pixels[y * size + x] = new Color32(255, 255, 255, (byte)(Math.Max(0, alpha) * 255));
        }
        _outlineTexture.SetPixels32(pixels); _outlineTexture.Apply(false, true);
        _outline = Sprite.Create(_outlineTexture, new Rect(0, 0, size, size), new Vector2(.5f, .5f),
            100, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius), false);
        if (_outline == null) throw new InvalidOperationException("专注标签边框创建失败");
        _outline.hideFlags = HideFlags.HideAndDontSave;
    }

    private bool LayoutVisuals()
    {
        if (_panel == null || _viewport == null) return false;
        var inset = 8 * Scale;
        var width = Math.Max(1, (float)_rect.Width - 2 * inset);
        var height = Math.Max(1, (float)_rect.Height - ContentTop(inset) - inset);
        SetWindowRect(_rect);
        var count = Math.Min(64, _frame.Rows.Count);
        // 资源失败后的重建可能没有新的Apply；映射与自有节点一起被清空，恢复时以当前
        // 不可变帧重新建立空槽，不能要求上游伪造一次内容变化才能恢复显示。
        if (_orderedCards.Count != count) ReconcileCardIdentities(_frame);
        if (_emptyState != null)
        {
            // 空态与卡片共用固定正文视口，订单进出不改变外壳、边框、透明度或图标缓存代次。
            SetVisible(_emptyState.Root, count == 0);
            SetFont(_emptyState, Math.Max(10, (int)Math.Round(_settings.FontSize * .8125f)));
            SetRect(_emptyState.Rect, 0, 0, width, height);
        }
        var y = 0f;
        var layoutComplete = true;
        var canWork = true;
        for (var index = 0; index < count; index++)
        {
            var row = _frame.Rows[index];
            var existing = _orderedCards[index];
            var needsLayout = existing == null || !existing.Placed || existing.FieldsWithdrawn || existing.Steps != null || existing.LayoutWidth != width
                || existing.LayoutFontSize != _settings.FontSize || !SameRow(existing.Row, row);
            if (needsLayout && canWork)
            {
                // 新身份须等首份布局完成才可见；同一身份可继续使用已确认的外框及未变字段。
                if (existing == null)
                {
                    if (!RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus))
                    { canWork = false; layoutComplete = false; continue; }
                    using (RuntimePerformanceDiagnostics.MeasureStage("ui.focus.cardCreate"))
                    {
                        existing = CreateCard(); _cards.Add(existing); _orderedCards[index] = existing;
                    }
                }
                var pending = existing;
                if (pending.Steps == null || !SameRow(pending.Row, row)
                    || pending.PendingWidth != width || pending.PendingFontSize != _settings.FontSize)
                {
                    if (pending.Steps != null || pending.ReadyToCount) _cancelledContent++;
                    pending.PendingSinceTick = !SameRow(pending.Row, row) && _rowObservedTicks.TryGetValue(row.Identity, out var observed)
                        ? observed : _renderTicks;
                    pending.ReadyToCount = false;
                    pending.Steps?.Dispose();
                    pending.Row = row; pending.PendingWidth = width; pending.PendingFontSize = _settings.FontSize;
                    ApplyIdentityColor(pending, row.HighlightHex, row.ShowColorBand);
                    pending.Steps = LayoutCardSteps(pending, row, width).GetEnumerator();
                }
                while (pending.Steps != null && RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Focus))
                {
                    var started = System.Diagnostics.Stopwatch.GetTimestamp(); var completedSteps = 0;
                    do
                    {
                        using var timing = RuntimePerformanceDiagnostics.MeasureStage("ui.focus.card");
                        if (!pending.Steps.MoveNext())
                        {
                            pending.Steps.Dispose(); pending.Steps = null;
                            pending.LayoutWidth = width; pending.LayoutFontSize = _settings.FontSize;
                            pending.Placed = true;
                            pending.FieldsWithdrawn = false;
                            pending.ReadyToCount = true;
                            break;
                        }
                        completedSteps++;
                    } while (RuntimeVisualWorkBudget.CanContinueBatch(started, completedSteps));
                }
                if (pending.Steps != null) canWork = false;
            }
            var card = _orderedCards[index];
            if (needsLayout && (!canWork || card?.Steps != null)) layoutComplete = false;
            if (card == null) continue;
            // 调整宽度或字号时旧坐标不能用于当前布局。平常只改推荐时，后续已就绪的卡片仍按
            // 完整列表参与位置和滚动计算，不能因第一张正在分帧重排就消失或跳到视口外。
            var positioned = card.Placed && card.LayoutWidth == width && card.LayoutFontSize == _settings.FontSize;
            SetVisible(card.Background.Root, positioned);
            if (!positioned) continue;
            card.Y = y;
            y += card.Height + 8 * Scale;
        }
        var offset = Math.Max(0, y - 8 * Scale - height) * _settings.ScrollPercent / 100f;
        foreach (var card in _orderedCards)
        {
            if (card != null && card.Background.Root.activeSelf)
                SetRect(card.Background.Rect, 0, card.Y - offset, width, card.Height);
        }
        _styleDirty = true; RefreshImages();
        return layoutComplete;
    }

    private CardVisual CreateCard()
    {
        var background = CreateImage("OrderCard", _viewport!, rounded: true);
        // 每张池化卡只创建一条身份色带；布局和样式在换单时随同一份行对象更新。
        var accent = CreateImage("OrderColorBand", background.Root.transform);
        var heading = CreateText("OrderHeading", background.Root.transform, true);
        _members!.SetEnum(heading.Component, "horizontalOverflow", 1); // 单行省略由真实字宽测量完成。
        _members.SetEnum(heading.Component, "verticalOverflow", 0);
        var separator = CreateImage("OrderSeparator", background.Root.transform);
        return new(background, heading, separator, accent);
    }

    /// <summary>卡片分为头像、徽标、标题与逐组逐标签工作；只在全部尺寸可靠后发布。</summary>
    private IEnumerable<int> LayoutCardSteps(CardVisual visual, GameFocusOverlayRow row, float available)
    {
        var padX = 8 * Scale; var padY = 10 * Scale; var gap = 5 * Scale;
        var width = Math.Max(1, available - 2 * padX); var avatarSize = 28 * Scale;
        // 分帧枚举可能早于本次开关变更创建。可见性由最新行的 ApplyIdentityColor 维护，此处只排版。
        SetRect(visual.Accent.Rect, 5 * Scale, Scale, Math.Max(1, available - 10 * Scale), 3 * Scale);
        var avatars = Math.Max(1, Math.Min(4, row.AvatarKeys.Count));
        for (var i = 0; i < Math.Max(avatars, visual.Avatars.Count); i++)
        {
            var created = i >= visual.Avatars.Count;
            if (created) visual.Avatars.Add(CreateIcon("GuestAvatar", visual.Background.Root.transform));
            var avatar = visual.Avatars[i];
            if (created || i >= avatars) SetVisible(avatar.Root, false);
            var key = i < row.AvatarKeys.Count ? row.AvatarKeys[i] : null;
            if (i < avatars)
            {
                var changed = created || avatar.Key != key || avatar.Size != avatarSize;
                avatar.Key = key; PositionIcon(avatar, padX + i * (avatarSize + gap), padY, avatarSize);
                if (changed) yield return 0;
            }
        }
        var badgeCount = Math.Min(4, row.Badges.Count); var badgeWidth = 0f; var badgeHeight = 30 * Scale;
        for (var i = 0; i < Math.Max(badgeCount, visual.Badges.Count); i++)
        {
            if (i >= visual.Badges.Count)
            {
                visual.Badges.Add(CreateTag(visual.Background.Root.transform));
                SetVisible(visual.Badges[i].Border.Root, false);
            }
            var badge = visual.Badges[i]; if (i >= badgeCount) SetVisible(badge.Border.Root, false);
            if (i < badgeCount)
            {
                var changed = LayoutTag(badge, row.Badges[i], width);
                badgeWidth += badge.Width + (i == 0 ? 0 : gap); badgeHeight = Math.Max(badgeHeight, badge.Height);
                if (changed) yield return 0;
            }
        }
        var headingWidth = Math.Max(1, width - avatars * (avatarSize + gap) - (badgeCount == 0 ? 0 : badgeWidth + gap));
        var headingChanged = visual.HeadingSource != row.Heading || visual.BudgetSource != row.BudgetLabel || visual.HeadingWidth != headingWidth
            || visual.Heading.FontSize != _settings.FontSize;
        if (headingChanged)
        {
            SetFont(visual.Heading, _settings.FontSize); FitHeading(visual.Heading, row.Heading, headingWidth, row.BudgetLabel);
            visual.HeadingSource = row.Heading; visual.BudgetSource = row.BudgetLabel; visual.HeadingWidth = headingWidth;
        }
        var headingHeight = _settings.FontSize * 1.45f;
        var headerHeight = Math.Max(Math.Max(avatarSize, badgeHeight), headingHeight);
        SetRect(visual.Heading.Rect, padX + avatars * (avatarSize + gap), padY + Math.Max(0, (headerHeight - headingHeight) / 2), headingWidth, headingHeight);
        var badgeX = padX + width - badgeWidth;
        for (var i = 0; i < badgeCount; i++)
        {
            var badge = visual.Badges[i]; SetRect(badge.Border.Rect, badgeX, padY + (headerHeight - badge.Height) / 2, badge.Width, badge.Height);
            badgeX += badge.Width + gap;
        }
        if (headingChanged) yield return 0;
        var groupCount = Math.Min(MaxCardGroups, row.Groups.Count);
        var lineY = padY + headerHeight;
        var prefixWidth = Math.Min(width, 3.1f * TagFontSize); var prefixGap = 8 * Scale;
        var tagWidth = Math.Max(1, width - prefixWidth - prefixGap);
        for (var i = 0; i < Math.Max(groupCount, visual.Groups.Count); i++)
        {
            var created = i >= visual.Groups.Count;
            if (created) visual.Groups.Add(CreateGroup(visual.Background.Root.transform));
            var group = visual.Groups[i]; if (created || i >= groupCount) SetVisible(group.Root, false);
            if (created) yield return 0;
            if (i >= groupCount) continue;
            var data = row.Groups[i];
            // 高频状态变化只重做变化的单元；已完成的标签/分组可在新的不可变行中复用，
            // 防止卡片尚未完成就因下一次观察更新从头排队而长期无法显示。
            if (group.PreparedWidth != width || group.PreparedFontSize != _settings.FontSize
                || group.Data == null || group.Data.Prefix != data.Prefix || !group.Data.Tags.SequenceEqual(data.Tags))
            {
                var tags = Math.Min(32, data.Tags.Count);
                for (var j = 0; j < Math.Max(tags, group.Tags.Count); j++)
                {
                    if (j >= group.Tags.Count) group.Tags.Add(CreateTag(group.Root.transform));
                    var tag = group.Tags[j]; SetVisible(tag.Border.Root, j < tags);
                    var joined = j < tags && data.Tags[j].JoinPrevious;
                    if (joined && tag.Join == null)
                    {
                        tag.Join = CreateText("ItemPlus", group.Root.transform, false);
                        _members!.SetEnum(tag.Join.Component, "alignment", 4); // MiddleCenter 与右侧材料标签居中对齐。
                    }
                    if (tag.Join != null)
                    {
                        SetVisible(tag.Join.Root, joined);
                        if (joined) { SetFont(tag.Join, TagFontSize); SetText(tag.Join, "+"); }
                    }
                    if (j < tags && LayoutTag(tag, data.Tags[j],
                        data.Tags[j].AlignEnd ? width : Math.Max(1, tagWidth - (joined ? JoinWidth : 0)))) yield return 0;
                }
                // 每个标签只测量一次；方案行的右侧合价依据已经测量的宽度排版，无须二次测量。
                LayoutGroup(group, data, width, prefixWidth, prefixGap);
                group.PreparedWidth = width; group.PreparedFontSize = _settings.FontSize; group.Data = data;
                yield return 0;
            }
            lineY += gap;
            SetRect(group.Rect, padX, lineY, width, group.Height);
            lineY += group.Height;
        }
        // 只在同一身份、同一显示设置的短暂重算期间保留上次高度。新单、明确无解和最新完成
        // 都按各自正文测量，不能把占位高度永久留给已就绪结果。
        visual.Height = lineY + padY;
        if (row.KeepHeightWhileRefreshing && visual.LayoutWidth == available && visual.LayoutFontSize == _settings.FontSize
            && visual.LastReadyHeight > visual.Height)
        {
            visual.Height = visual.LastReadyHeight;
            // 只有确实借用了额外高度才启动截止时间。新到的等待正文、余额和库存变化均沿用原期限。
            if (visual.HeightExpiry == 0) visual.HeightExpiry = Time.realtimeSinceStartup + HeightGraceSeconds;
            _nextHeightExpiry = Math.Min(_nextHeightExpiry, visual.HeightExpiry);
        }
        else
        {
            visual.LastReadyHeight = row.KeepHeightWhileRefreshing ? 0 : visual.Height;
            visual.HeightExpiry = 0;
        }
        SetVisible(visual.Heading.Root, true);
        for (var i = 0; i < avatars; i++) SetVisible(visual.Avatars[i].Root, true);
        for (var i = 0; i < badgeCount; i++) SetVisible(visual.Badges[i].Border.Root, true);
        for (var i = 0; i < groupCount; i++) SetVisible(visual.Groups[i].Root, true);
        SetRect(visual.Separator.Rect, padX, visual.Height - 1, width, 1);
    }

    private GroupVisual CreateGroup(Transform parent)
    {
        var root = CreateObject("InfoGroup", parent);
        return new(root, RectOf(root), CreateText("Prefix", root.transform, false));
    }

    /// <summary>
    /// 字段名占相同左栏，换行只发生在右侧。连接号跟随其后酒水或首份加料换行。合价在剩余空间足够时靠右，放不下时另起一行右对齐。
    /// </summary>
    private void LayoutGroup(GroupVisual visual, GameFocusOverlayGroup group, float width, float prefixWidth, float prefixGap)
    {
        var gap = 5 * Scale;
        var tagsWidth = Math.Max(1, width - prefixWidth - prefixGap);
        SetText(visual.Prefix, group.Prefix); SetFont(visual.Prefix, TagFontSize);
        var prefixHeight = MeasureHeight(visual.Prefix, prefixWidth);
        var count = Math.Min(32, group.Tags.Count);
        var x = 0f; var y = 0f; var lineHeight = 0f; var firstHeight = 30 * Scale;
        for (var i = 0; i < count; i++)
        {
            var tag = visual.Tags[i];
            var join = group.Tags[i].JoinPrevious ? JoinWidth : 0;
            // 金额占位仅依据合计、字号与卡片宽度；超额切换不能挤走酒水、重排配方或改变后续订单位置。
            // 极窄窗口可在下一行借用左栏空间，不能让提示画到左侧面板外。
            var occupied = group.Tags[i].AlignEnd ? tag.CostSlotWidth : tag.Width;
            if (x > 0 && x + join + occupied > tagsWidth + .01f) { y += lineHeight + gap; x = 0; lineHeight = 0; }
            else if (i == 0 && group.Tags[i].AlignEnd && occupied > tagsWidth + .01f) y += prefixHeight + gap;
            if (group.Tags[i].AlignEnd) x = tagsWidth - tag.Width;
            if (i == 0) firstHeight = tag.Height;
            if (join > 0) SetRect(tag.Join!.Rect, prefixWidth + prefixGap + x, y, join, tag.Height);
            SetRect(tag.Border.Rect, prefixWidth + prefixGap + x + join, y, tag.Width, tag.Height);
            x += join + tag.Width;
            x += gap; lineHeight = Math.Max(lineHeight, tag.Height);
        }
        SetRect(visual.Prefix.Rect, 0, Math.Max(0, (firstHeight - prefixHeight) / 2), prefixWidth, prefixHeight);
        visual.Height = Math.Max(prefixHeight, y + lineHeight);
    }

    private float JoinWidth => TagFontSize + 3 * Scale;
    private int TagFontSize => Math.Max(9, (int)Math.Round(_settings.FontSize * .75f));

    private TagVisual CreateTag(Transform parent)
    {
        var border = CreateImage("TagBorder", parent, rounded: true);
        _members!.Set(border.Component, "sprite", _outline);
        var fill = CreateImage("TagFill", border.Root.transform, rounded: true);
        return new(border, fill, CreateText("TagLabel", border.Root.transform, true), CreateIcon("TagIcon", border.Root.transform));
    }

    private bool LayoutTag(TagVisual visual, GameFocusOverlayTag tag, float available)
    {
        if (visual.Tag == tag && visual.PreparedWidth == available && visual.PreparedFontSize == TagFontSize) return false;
        visual.Tag = tag; visual.PreparedWidth = available; visual.PreparedFontSize = TagFontSize;
        var padX = 8 * Scale; var padY = 5 * Scale; var iconSize = 20 * Scale; var gap = 5 * Scale;
        var hasIcon = tag.IconKey != null;
        var iconWidth = hasIcon ? iconSize + gap : 0;
        SetFont(visual.Label, TagFontSize); SetText(visual.Label, tag.Text);
        var preferred = Convert.ToSingle(_members!.Get(visual.Label.Component, "preferredWidth"));
        var maximum = Math.Max(1, available);
        if (visual.Notice != null) SetVisible(visual.Notice.Root, tag.BudgetNotice != null);
        if (tag.AlignEnd)
        {
            // 短金额按其实际字宽绘制边框。左侧预留常见四位超额的宽度；长金额自动多预留一段。
            // 空提示不创建节点、也不绘制空边框。父矩形的左侧空间已包含在上面使用的换行占位内。
            var noticeIdeal = Math.Max(TagFontSize * 6.5f, preferred + TagFontSize);
            visual.CostSlotWidth = Math.Min(maximum, preferred + 2 * padX + gap + noticeIdeal);
            visual.Width = Math.Min(preferred + 2 * padX, visual.CostSlotWidth * .55f);
            var amountWidth = Math.Max(1, visual.Width - 2 * padX);
            FitAmount(visual.Label, preferred, amountWidth);
            var amountHeight = MeasureHeight(visual.Label, amountWidth);
            var line = Math.Max(iconSize, Math.Max(amountHeight, TagFontSize * 1.45f));
            visual.Height = line + padY * 2;
            SetRect(visual.Fill.Rect, 1, 1, Math.Max(0, visual.Width - 2), visual.Height - 2);
            SetRect(visual.Label.Rect, padX, padY + (line - amountHeight) / 2, amountWidth, amountHeight);
            SetVisible(visual.Icon.Root, false); visual.Icon.Key = null;
            if (tag.BudgetNotice != null)
            {
                if (visual.Notice == null)
                {
                    visual.Notice = CreateText("BudgetNotice", visual.Border.Root.transform, false);
                    _members.SetEnum(visual.Notice.Component, "alignment", 5); // MiddleRight，紧贴固定的合计框左侧。
                }
                var notice = visual.Notice;
                SetFont(notice, TagFontSize); SetText(notice, tag.BudgetNotice);
                var noticeWidth = Math.Max(1, visual.CostSlotWidth - visual.Width - gap);
                FitAmount(notice, Convert.ToSingle(_members.Get(notice.Component, "preferredWidth")), noticeWidth);
                SetRect(notice.Rect, -noticeWidth - gap, padY, noticeWidth, line);
            }
            return true;
        }
        visual.Width = Math.Min(maximum, Math.Max(1, preferred + padX * 2 + iconWidth));
        var textWidth = Math.Max(1, visual.Width - padX * 2 - iconWidth);
        var textHeight = MeasureHeight(visual.Label, textWidth);
        visual.Height = Math.Max(iconSize, textHeight) + padY * 2;
        SetRect(visual.Fill.Rect, 1, 1, Math.Max(0, visual.Width - 2), visual.Height - 2);
        SetRect(visual.Label.Rect, padX + iconWidth, padY + Math.Max(0, (iconSize - textHeight) / 2), textWidth, textHeight);
        SetVisible(visual.Icon.Root, hasIcon); visual.Icon.Key = tag.IconKey;
        if (hasIcon) PositionIcon(visual.Icon, padX, padY, iconSize);
        return true;
    }

    /// <summary>极长数值在固定的金额槽内缩小到能容纳完整一行的字号。按 UGUI 实测字宽复核，
    /// 防止整数字号取整与像素舍入使最后一位单独换行；字宽充足的普通金额保持原字号。</summary>
    private void FitAmount(TextVisual text, float preferred, float width)
    {
        if (preferred <= width) return;
        var size = Math.Max(1, (int)Math.Floor(TagFontSize * width / preferred));
        SetFont(text, size);
        while (size > 1 && Convert.ToSingle(_members!.Get(text.Component, "preferredWidth")) > width)
            SetFont(text, --size);
    }

    private float MeasureHeight(TextVisual text, float width)
    {
        SetRect(text.Rect, 0, 0, width, 1);
        var result = Convert.ToSingle(_members!.Get(text.Component, "preferredHeight"));
        return float.IsFinite(result) ? Math.Max(text.FontSize * 1.4f, result) : text.FontSize * 1.4f;
    }

    /// <summary>
    /// 使用同一UGUI字体实测单行宽度后省略，不用字符串长度估算中文/拉丁宽度。
    /// 截断位置按Unicode字素边界选择，避免割裂代理对或组合字符；只有内容/布局变化才调用。
    /// </summary>
    private void FitHeading(TextVisual text, string value, float width, string? budget = null)
    {
        value = value.Replace('\n', ' ').Replace('\r', ' ');
        var suffix = string.IsNullOrEmpty(budget) ? "" : " · " + budget;
        SetText(text, value + suffix);
        float Measured() => Convert.ToSingle(_members!.Get(text.Component, "preferredWidth"));
        if (Measured() <= width) return;
        const string ellipsis = "…";
        SetText(text, ellipsis + suffix);
        // 客名过长时优先省略客名，保留桌号与余额；窄到仅容得下余额时沿用无后缀的省略算法。
        if (suffix.Length > 0 && Measured() > width) { FitHeading(text, budget!, width); return; }
        if (Measured() > width) { SetText(text, ""); return; }
        var boundaries = System.Globalization.StringInfo.ParseCombiningCharacters(value);
        var low = 0; var high = boundaries.Length;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            var end = middle < boundaries.Length ? boundaries[middle] : value.Length;
            SetText(text, value[..end] + ellipsis + suffix);
            if (Measured() <= width) low = middle; else high = middle - 1;
        }
        SetText(text, value[..(low < boundaries.Length ? boundaries[low] : value.Length)] + ellipsis + suffix);
    }

    private void ApplyStyle()
    {
        if (_panel == null) return;
        Colorize(_panel.Component, Dark ? 0x1e1d1b : 0xf4f1e9, BackgroundAlpha);
        var foreground = Dark ? 0xf0e9df : 0x342f29;
        var muted = Dark ? 0xc1b7a9 : 0x726859;
        var border = Dark ? 0x554b40 : 0xd8cebd;
        foreach (var grip in _gripMarks) Colorize(grip.Component, muted, .72f * ForegroundAlpha);
        if (_emptyState != null) Colorize(_emptyState.Component, muted, ForegroundAlpha);
        foreach (var edge in _borders) Colorize(edge.Component, border, BackgroundAlpha);
        foreach (var card in _cards)
        {
            if (!card.Background.Root.activeSelf || card.Row == null) continue;
            ApplyIdentityColor(card, card.DisplayColor, card.ShowColorBand);
            Colorize(card.Heading.Component, foreground, ForegroundAlpha);
            Colorize(card.Separator.Component, border, BackgroundAlpha);
            foreach (var avatar in card.Avatars) StyleIcon(avatar, muted);
            foreach (var badge in card.Badges) StyleTag(badge);
            foreach (var group in card.Groups)
            {
                Colorize(group.Prefix.Component, muted, ForegroundAlpha);
                foreach (var tag in group.Tags) StyleTag(tag);
            }
        }
    }
    private float BackgroundAlpha => _settings.BackgroundOpacity / 100f;
    private float ForegroundAlpha => _settings.ContentOpacity / 100f;
    private void StyleTag(TagVisual tag)
    {
        var tone = Tone(tag.Tag?.Tone ?? GameFocusOverlayTone.Neutral);
        // 标签边界和底色是分别绘制的圆角图形；透明度不叠乘文字/图片，遵循Flutter组件同一语义。
        Colorize(tag.Border.Component, tone, (Dark ? .33f : .23f) * ForegroundAlpha);
        Colorize(tag.Fill.Component, tone, (Dark ? .10f : .07f) * BackgroundAlpha);
        Colorize(tag.Label.Component, tone, ForegroundAlpha); StyleIcon(tag.Icon, tone);
        if (tag.Join != null) Colorize(tag.Join.Component, Tone(GameFocusOverlayTone.Neutral), ForegroundAlpha);
        if (tag.Notice != null) Colorize(tag.Notice.Component, Tone(GameFocusOverlayTone.Warning), ForegroundAlpha);
    }
    private void StyleIcon(IconVisual icon, int tone)
    { Colorize(icon.Raw, 0xffffff, ForegroundAlpha); Colorize(icon.Fallback.Component, tone, ForegroundAlpha); }
    private int Tone(GameFocusOverlayTone tone) => (tone, Dark) switch
    {
        (GameFocusOverlayTone.Recipe, false) => 0x8b4328, (GameFocusOverlayTone.Recipe, true) => 0xffba94,
        (GameFocusOverlayTone.Ingredient, false) => 0x416336, (GameFocusOverlayTone.Ingredient, true) => 0xa6d291,
        (GameFocusOverlayTone.Extra, false) => 0x71538b, (GameFocusOverlayTone.Extra, true) => 0xd1baec,
        (GameFocusOverlayTone.Cooker, false) => 0x4f6377, (GameFocusOverlayTone.Cooker, true) => 0xb1cbe4,
        (GameFocusOverlayTone.Beverage, false) => 0x276a74, (GameFocusOverlayTone.Beverage, true) => 0x95d5d4,
        (GameFocusOverlayTone.Request, false) => 0x805d25, (GameFocusOverlayTone.Request, true) => 0xe5cb91,
        (GameFocusOverlayTone.Warning, false) => 0x965230, (GameFocusOverlayTone.Warning, true) => 0xffc195,
        (GameFocusOverlayTone.Success, false) => 0x30694e, (GameFocusOverlayTone.Success, true) => 0x9fddbb,
        (_, false) => 0x726859, _ => 0xc1b7a9,
    };
    private static int ParseColor(string? hex) => hex is { Length: 7 } && hex[0] == '#'
        && int.TryParse(hex[1..], System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value : 0x929aa6;
    private void Colorize(object graphic, int rgb, float alpha)
    {
        var value = (rgb, alpha);
        if (_writtenColors.TryGetValue(graphic, out var previous) && previous == value) return;
        _members!.Set(graphic, "color", new Color(((rgb >> 16) & 255) / 255f,
            ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f, alpha));
        _writtenColors[graphic] = value;
    }

    private IconVisual CreateIcon(string name, Transform parent)
    {
        var root = CreateObject(name, parent);
        var image = CreateObject("EntityImage", root.transform, _members!.RawImage);
        var raw = Component(image, _members.RawImage); _members.Set(raw, "raycastTarget", false);
        var fallback = CreateText("ImagePlaceholder", root.transform, false); SetText(fallback, "◇");
        _members.SetEnum(fallback.Component, "alignment", 4); // MiddleCenter，不影响相邻文字基线。
        return new(root, RectOf(root), image, RectOf(image), raw, fallback);
    }
    private void PositionIcon(IconVisual icon, float x, float y, float size)
    {
        icon.Size = size; SetRect(icon.Rect, x, y, size, size);
        SetFont(icon.Fallback, TagFontSize); SetRect(icon.Fallback.Rect, 0, 0, size, size);
    }
    private void RefreshImages()
    {
        foreach (var card in _cards)
        {
            if (!card.Background.Root.activeSelf) continue;
            foreach (var avatar in card.Avatars) RefreshImage(avatar);
            foreach (var badge in card.Badges) RefreshImage(badge.Icon);
            foreach (var group in card.Groups) foreach (var tag in group.Tags) RefreshImage(tag.Icon);
        }
    }
    private void RefreshImage(IconVisual icon)
    {
        if (!icon.Root.activeSelf) return;
        var texture = _images.Get(icon.Key);
        if (texture == null) texture = null; // 原生已销毁的自有图片也必须撤成占位，不能沿用CLR包装。
        if (icon.ImageBound && ReferenceEquals(icon.BoundTexture, texture) && icon.BoundSize == icon.Size) return;
        _members!.Set(icon.Raw, "texture", texture);
        SetVisible(icon.ImageRoot, texture != null); SetVisible(icon.Fallback.Root, texture == null);
        // 槽位在加载前后完全相同，仅在内部等比缩放PNG，人物头像也不会被拉扁或挤动标签文字。
        var width = icon.Size; var height = icon.Size;
        if (texture != null)
        {
            var scale = icon.Size / Math.Max(texture.width, texture.height);
            width = texture.width * scale; height = texture.height * scale;
        }
        SetRect(icon.ImageRect, (icon.Size - width) / 2, (icon.Size - height) / 2, width, height);
        icon.BoundTexture = texture; icon.BoundSize = icon.Size; icon.ImageBound = true;
    }

    private ImageVisual CreateImage(string name, Transform parent, bool rounded = false)
    {
        var root = CreateObject(name, parent, _members!.Image);
        var graphic = Component(root, _members.Image); _members.Set(graphic, "raycastTarget", false);
        if (rounded) { _members.Set(graphic, "sprite", _shape); _members.SetEnum(graphic, "type", 1); }
        return new(root, RectOf(root), graphic);
    }
    private TextVisual CreateText(string name, Transform parent, bool bold)
    {
        var root = CreateObject(name, parent, _members!.Text); var text = Component(root, _members.Text);
        _members.Set(text, "font", _font); _members.Set(text, "supportRichText", false); _members.Set(text, "raycastTarget", false);
        _members.Set(text, "lineSpacing", 1.1f); _members.SetEnum(text, "alignment", 0); _members.SetEnum(text, "fontStyle", bold ? 1 : 0);
        _members.SetEnum(text, "horizontalOverflow", 0); _members.SetEnum(text, "verticalOverflow", 1);
        return new(root, RectOf(root), text);
    }
    private static GameObject CreateObject(string name, Transform? parent, params Type[] types)
    {
        var native = new Il2CppReferenceArray<Il2CppSystem.Type>(types.Length + 1); native[0] = Il2CppType.From(typeof(RectTransform));
        for (var index = 0; index < types.Length; index++) native[index + 1] = Il2CppType.From(types[index]);
        var result = new GameObject(name, native); if (parent != null) result.transform.SetParent(parent, false); return result;
    }
    private static object Component(GameObject root, Type type) => RuntimeReflectionUtility.TryCastRuntimeObject(
        root.GetComponent(Il2CppType.From(type)), type.FullName!) ?? throw new InvalidOperationException("无法创建专注组件 " + type.FullName);
    private static RectTransform RectOf(GameObject root) => (RectTransform)Component(root, typeof(RectTransform));
    private void SetRect(RectTransform rect, float x, float y, float width, float height)
    {
        var next = new RectState(x, -y, Math.Max(0, width), Math.Max(0, height));
        var known = _writtenRects.TryGetValue(rect, out var previous);
        if (known && previous == next) return;
        if (!known) rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0, 1);
        if (!known || previous.X != next.X || previous.Y != next.Y)
            rect.anchoredPosition = new Vector2(next.X, next.Y);
        if (!known || previous.Width != next.Width || previous.Height != next.Height)
            rect.sizeDelta = new Vector2(next.Width, next.Height);
        _writtenRects[rect] = next;
    }
    private readonly record struct RectState(float X, float Y, float Width, float Height);
    private static void SetVisible(GameObject owned, bool visible)
    { if (owned.activeSelf != visible) owned.SetActive(visible); }
    private void SetFont(TextVisual text, int size)
    {
        if (text.FontSize == size) return;
        _members!.Set(text.Component, "fontSize", size); text.FontSize = size;
    }
    private void SetText(TextVisual text, string value) { if (text.Value == value) return; _members!.Set(text.Component, "text", value); text.Value = value; }

    private static bool SameFrame(GameFocusOverlayFrame left, GameFocusOverlayFrame right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Visible != right.Visible || left.Generation != right.Generation || left.MediaGeneration != right.MediaGeneration || left.Rows.Count != right.Rows.Count) return false;
        for (var i = 0; i < left.Rows.Count; i++)
        {
            if (left.Rows[i].ShowColorBand != right.Rows[i].ShowColorBand || !SameRow(left.Rows[i], right.Rows[i])) return false;
        }
        return true;
    }

    /// <summary>逐值比较不可变展示行；后台重新投影出相同内容时不依赖集合引用偶然相等。</summary>
    private static bool SameRow(GameFocusOverlayRow? a, GameFocusOverlayRow b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || a.Identity != b.Identity || a.Heading != b.Heading || a.BudgetLabel != b.BudgetLabel || a.HighlightHex != b.HighlightHex
            || a.KeepHeightWhileRefreshing != b.KeepHeightWhileRefreshing
            || !a.AvatarKeys.SequenceEqual(b.AvatarKeys) || !a.Badges.SequenceEqual(b.Badges) || a.Groups.Count != b.Groups.Count) return false;
        for (var index = 0; index < a.Groups.Count; index++)
            if (a.Groups[index].Prefix != b.Groups[index].Prefix || !a.Groups[index].Tags.SequenceEqual(b.Groups[index].Tags)) return false;
        return true;
    }
    private void DestroyVisuals(bool releaseResources = true)
    {
        _nextHeightExpiry = float.PositiveInfinity;
        if (ReferenceEquals(RuntimeFocusGamePointerGuard.Owner, this)) RuntimeFocusGamePointerGuard.Owner = null;
        ResetWindowGesture(); _chrome = null; _chromeRect = null; _capture = null; _chromeStage = -1;
        _handles.Clear(); _gripMarks.Clear();
        if (_root != null) { SetVisible(_root, false); UnityEngine.Object.Destroy(_root); }
        foreach (var card in _cards)
        {
            if (card.Steps != null || card.ReadyToCount) _cancelledContent++;
            card.Steps?.Dispose();
        }
        _writtenRects.Clear(); _writtenColors.Clear();
        foreach (var key in _rowObservedTicks.Keys.ToArray()) _rowObservedTicks[key] = _renderTicks;
        _root = null; _panel = null; _viewport = null; _emptyState = null;
        _cards.Clear(); _orderedCards.Clear(); _borders.Clear();
        if (!releaseResources) return;
        if (_font is UnityEngine.Object font && font != null) UnityEngine.Object.Destroy(font);
        if (_shape != null) UnityEngine.Object.Destroy(_shape);
        if (_shapeTexture != null) UnityEngine.Object.Destroy(_shapeTexture);
        if (_outline != null) UnityEngine.Object.Destroy(_outline);
        if (_outlineTexture != null) UnityEngine.Object.Destroy(_outlineTexture);
        _root = null; _panel = null; _viewport = null; _emptyState = null; _font = null; _shape = null; _shapeTexture = null; _outline = null; _outlineTexture = null;
        _cards.Clear(); _orderedCards.Clear(); _borders.Clear();
        _initializationStep = 0;
    }
    public void Dispose() { if (_disposed) return; _disposed = true; DestroyVisuals(); _images.Dispose(); }

    private sealed class TextVisual
    {
        public TextVisual(GameObject root, RectTransform rect, object component) { Root = root; Rect = rect; Component = component; }
        public readonly GameObject Root; public readonly RectTransform Rect; public readonly object Component;
        public string Value = ""; public int FontSize;
    }
    private sealed record ImageVisual(GameObject Root, RectTransform Rect, object Component);
    private sealed class IconVisual
    {
        public IconVisual(GameObject root, RectTransform rect, GameObject imageRoot, RectTransform imageRect, object raw, TextVisual fallback)
        { Root = root; Rect = rect; ImageRoot = imageRoot; ImageRect = imageRect; Raw = raw; Fallback = fallback; }
        public readonly GameObject Root, ImageRoot; public readonly RectTransform Rect, ImageRect; public readonly object Raw; public readonly TextVisual Fallback;
        public string? Key; public float Size;
        public Texture2D? BoundTexture; public float BoundSize; public bool ImageBound;
    }
    private sealed class TagVisual
    {
        public TagVisual(ImageVisual border, ImageVisual fill, TextVisual label, IconVisual icon) { Border = border; Fill = fill; Label = label; Icon = icon; }
        public readonly ImageVisual Border, Fill; public readonly TextVisual Label; public readonly IconVisual Icon;
        public GameFocusOverlayTag? Tag; public TextVisual? Join, Notice; public float Width, Height, CostSlotWidth;
        public int PreparedFontSize;
        public float PreparedWidth = float.NaN;
    }
    private sealed class GroupVisual
    {
        public GroupVisual(GameObject root, RectTransform rect, TextVisual prefix) { Root = root; Rect = rect; Prefix = prefix; }
        public readonly GameObject Root; public readonly RectTransform Rect; public readonly TextVisual Prefix;
        public readonly List<TagVisual> Tags = new();
        public GameFocusOverlayGroup? Data;
        public float PreparedWidth = float.NaN, Height;
        public int PreparedFontSize;
    }
    private sealed class CardVisual
    {
        public CardVisual(ImageVisual background, TextVisual heading, ImageVisual separator, ImageVisual accent)
        { Background = background; Heading = heading; Separator = separator; Accent = accent; }
        public readonly ImageVisual Background, Separator, Accent; public readonly TextVisual Heading;
        public readonly List<IconVisual> Avatars = new(); public readonly List<TagVisual> Badges = new(); public readonly List<GroupVisual> Groups = new();
        public GameFocusOverlayRow? Row, LastPresentedAmounts; public float Y, Height;
        public bool Placed, FieldsWithdrawn;
        public float LastReadyHeight, HeightExpiry;
        public string? DisplayColor;
        public bool ShowColorBand;
        public string? HeadingSource;
        public string? BudgetSource;
        public float HeadingWidth = float.NaN;
        public float LayoutWidth = float.NaN;
        public int LayoutFontSize;
        public IEnumerator<int>? Steps;
        public float PendingWidth;
        public int PendingFontSize;
        public long PendingSinceTick;
        public bool ReadyToCount;
    }
    /// <summary>缓存明确的UGUI公开属性元数据；不建立任何输入系统、游戏节点或原生业务方法的反射入口。</summary>
    private sealed class UiMembers
    {
        public Type Canvas = null!, Image = null!, RawImage = null!, Text = null!, Mask = null!;
        public MethodInfo CreateFont = null!;
        private readonly Dictionary<(Type, string), PropertyInfo> _properties = new();
        public static UiMembers Resolve()
        {
            static Type Exact(string name) => RuntimeReflectionUtility.FindType(name) ?? throw new InvalidOperationException("缺少UI类型 " + name);
            var font = Exact("UnityEngine.Font");
            return new() {
                Canvas = Exact("UnityEngine.Canvas"), Image = Exact("UnityEngine.UI.Image"), RawImage = Exact("UnityEngine.UI.RawImage"),
                Text = Exact("UnityEngine.UI.Text"), Mask = Exact("UnityEngine.UI.RectMask2D"),
                CreateFont = font.GetMethod("CreateDynamicFontFromOSFont", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(int) }, null)
                    ?? throw new InvalidOperationException("缺少精确中文字体创建接口"),
            };
        }
        private PropertyInfo Property(object target, string name)
        {
            var key = (target.GetType(), name); if (_properties.TryGetValue(key, out var value)) return value;
            value = key.Item1.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) ?? throw new InvalidOperationException("缺少UI属性 " + name);
            _properties.Add(key, value); return value;
        }
        public void Set(object target, string name, object? value) => Property(target, name).SetValue(target, value);
        public object? Get(object target, string name) => Property(target, name).GetValue(target);
        public void SetEnum(object target, string name, int value)
        { var property = Property(target, name); property.SetValue(target, Enum.ToObject(property.PropertyType, value)); }
    }
}
