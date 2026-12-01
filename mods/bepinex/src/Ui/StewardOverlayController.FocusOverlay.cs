using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save;

namespace MystiaStewardCompanion.Ui;

internal sealed partial class StewardOverlayController
{
    private GameFocusOverlayStore? _gameFocusOverlayStore;
    private RuntimeGameFocusOverlay? _gameFocusOverlay;
    private LocalApiSnapshot? _gameFocusLiveSnapshot;
    private long _gameFocusPublishedUpdate = -1;
    private LocalApiSnapshot? _gameFocusAppliedSnapshot;
    private GameFocusOverlayPlans? _gameFocusAppliedPlans;
    private GameFocusOverlayState? _gameFocusAppliedState;
    private GameFocusOverlaySourceScope? _gameFocusAppliedSourceScope;
    private string _gameFocusMediaGeneration = "";
    private bool _gameFocusVisible;
    private readonly GameFocusResourcePreparationGate _gameFocusPreparationGate = new();

    // 由主控制器仅在诊断窗口排出时调用；稳定Update不为诊断分配字符串。
    private string GetGameFocusPresentationDiagnostics() => _gameFocusOverlay?.PresentationDiagnostics
        ?? "scope=overlay-lifetime; completed=0; totalFrames=0; maxFrames=0; cancelled=0; state=disabled";

    /// <summary>
    /// 每帧只检查不可变引用与场景门槛。文本投影只在快照/计划/设置实际变化时重建，
    /// 读取推荐树与方案选择都留在业务后台，禁用时也不创建Canvas、字体或渲染服务。
    /// </summary>
    private void UpdateGameFocusOverlay()
    {
        var store = _gameFocusOverlayStore;
        if (store == null) return;
        var state = store.Snapshot;
        if (!state.Ready || !state.Settings.Enabled)
        {
            DisposeGameFocusOverlay();
            return;
        }
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        var snapshot = _gameFocusLiveSnapshot;
        var visible = lifecycle.IsActive && snapshot != null && snapshot.NightBusinessGeneration == lifecycle.Generation
            && snapshot.ActiveSceneName == _activeSceneName && snapshot.RuntimeLoaded && _gameMediaService?.IsReady != false;
        var mediaGeneration = _gameMediaService?.Status.Generation ?? "";
        // 只读现有场景名/运行态事实，不为预热新增游戏对象查找。主菜单也可提前准备，
        // 覆盖直接特殊挑战；门槛跨一次正常Update，仍不在原生回调中建字库或显示空Canvas。
        var preparing = _gameFocusPreparationGate.Observe(_activeSceneName, state.Settings.Enabled,
            _runtimeLoaded, RuntimeSceneReadinessCapture.IzakayaPrepReady);
        if (_gameFocusOverlay == null && !visible && !preparing) return;
        // 委托只读取现有媒体缓存，渲染器在后台调用；Unity解码由它在主线程限量完成。
        // 永久穿透的面板没有任何输入、拖动保存或自动暂停回调。
        _gameFocusOverlay ??= new RuntimeGameFocusOverlay(
            (generation, key) => _gameMediaService?.Image(generation, key), message => _log?.LogWarning(message));
        // 只读取快照内已冻结的两个列表长度，完整性与内容过滤和 Compose 共用同一判定。
        // 配置或媒体切换立即应用。让帧时不提前读权限作用域，也不标记此快照已消费。
        if (visible && (_gameFocusAppliedState == null || ReferenceEquals(state, _gameFocusAppliedState)
                && mediaGeneration == _gameFocusMediaGeneration)
            && !ReferenceEquals(snapshot, _gameFocusAppliedSnapshot)
            && _gameFocusOverlay.DeferFirstRows(lifecycle.Generation, _gameFocusPublishedUpdate == _runtimeUpdateSequence,
                GameFocusOverlayProjection.HasCandidateRows(snapshot!, state.Settings.Content))) return;
        var plans = _localApiServer?.FocusOverlayPlans ?? GameFocusOverlayPlans.Empty;
        var firstProjectionStarted = _gameFocusOverlay.TakeDeferredProjection(lifecycle.Generation)
            ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        var sourceScope = snapshot == null ? null : _localApiServer?.ReadFocusOverlaySourceScope(snapshot);
        if (!ReferenceEquals(state, _gameFocusAppliedState) || !ReferenceEquals(snapshot, _gameFocusAppliedSnapshot)
            || !ReferenceEquals(plans, _gameFocusAppliedPlans) || visible != _gameFocusVisible
            || !ReferenceEquals(sourceScope, _gameFocusAppliedSourceScope)
            || mediaGeneration != _gameFocusMediaGeneration)
        {
            var frame = GameFocusOverlayFrame.Hidden;
            if (visible)
            {
                using var compose = RuntimePerformanceDiagnostics.MeasureFrameDetail("ui.focus.compose");
                frame = GameFocusOverlayProjection.Compose(snapshot!, plans, state.Settings, mediaGeneration, sourceScope);
            }
            using (RuntimePerformanceDiagnostics.MeasureFrameDetail("ui.focus.apply"))
                _gameFocusOverlay.Apply(state.Settings, frame);
            _gameFocusAppliedState = state;
            _gameFocusAppliedSnapshot = snapshot;
            _gameFocusAppliedPlans = plans;
            _gameFocusAppliedSourceScope = sourceScope;
            _gameFocusVisible = visible;
            _gameFocusMediaGeneration = mediaGeneration;
            // 空面板已经接收最新模型。首次投影若耗尽软预算，把创建节点留给下次 Tick；
            // 仅对这一次非空投影生效，隐藏、撤销和已有卡片的内容校验始终在 Apply 内完成。
            if (firstProjectionStarted != 0 && frame.Rows.Count > 0
                && !RuntimeVisualWorkBudget.CanContinueBatch(firstProjectionStarted, 0)) return;
        }
        if (preparing) _gameFocusOverlay.PrepareResources(state.Settings);
        using var render = _gameFocusOverlay.HasPendingPresentation
            ? RuntimePerformanceDiagnostics.MeasureFrameDetail("ui.focus.tick") : default;
        _gameFocusOverlay.Tick(); // 绕过准备场景的特殊经营仍由正常Work显示入口完成初始化。
    }

    private void DisposeGameFocusOverlay()
    {
        _gameFocusPreparationGate.Reset();
        _gameFocusOverlay?.Dispose();
        _gameFocusOverlay = null;
        _gameFocusAppliedState = null;
        _gameFocusAppliedSnapshot = null;
        _gameFocusAppliedPlans = null;
        _gameFocusAppliedSourceScope = null;
        _gameFocusVisible = false;
        _gameFocusMediaGeneration = "";
    }
}
