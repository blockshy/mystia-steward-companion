using MystiaStewardCompanion.Save;

namespace MystiaStewardCompanion.Ui;

internal sealed partial class StewardOverlayController
{
    private RuntimeFirstOrderFrameTrace? _firstOrderFrames;
    private Action<string, double, RuntimePerformanceDiagnostics.JitMeasurement, long>? _recordFirstStage;
    private Action<long, long, bool, string>? _recordFirstCook;
    /// <summary>五秒窗口与退出共用此入口；后台只收到已经封存的数值与注册来源名。</summary>
    private void FlushHookPerformanceWindow()
    {
        if (RuntimeHookPerformanceDiagnostics.TryDrain(this, out var report))
            AggregateModLogService.AppendPerformanceReport("Game callback performance window", report);
    }
    private static readonly Action<RuntimeFirstOrderFrameTrace.Batch> EnqueueFirstOrderFrames =
        AggregateModLogService.AppendFirstOrderFrames;

    /// <summary>在开启聚合诊断时创建一次缓冲与实例委托，首单热路径不建立委托、不读取原生对象。</summary>
    private void InitializeFirstOrderDiagnostics()
    {
        _firstOrderFrames = new RuntimeFirstOrderFrameTrace();
        _recordFirstStage ??= RecordFirstOrderStage;
        _recordFirstCook ??= (generation, lifecycle, normal, trace) =>
            _firstOrderFrames?.Observe(generation, lifecycle, normal, trace, cooked: true);
    }

    // 仅本 Mod Update/LateUpdate 栈内转发服务细项。Unity 自己触发的 Hook 继续独立记录，
    // 不会被塞进上一帧的业务步骤；完成三类采样后停止读取新的逐段分配计数。
    private void BindFirstOrderScopes()
    {
        if (_firstOrderFrames?.Collecting == true)
            RuntimePerformanceDiagnostics.SetFrameRecorders(this, _recordFirstStage, _recordFirstCook);
    }

    private void EndFirstOrderFramePart(RuntimeFirstOrderFrameTrace.Stage stage, RuntimePerformanceDiagnostics.StageStamp start,
        double elapsed, long allocated)
    {
        if (_firstOrderFrames?.Collecting != true) return;
        var jit = start.ReadJitDelta();
        _firstOrderFrames.Record(stage, elapsed, jit.Available ? jit.Milliseconds : double.NaN, allocated);
        RuntimePerformanceDiagnostics.SetFrameRecorders(this, null, null);
    }

    private RuntimePerformanceDiagnostics.StageStamp BeginFirstOrderStage() => _firstOrderFrames?.Collecting == true
        ? RuntimePerformanceDiagnostics.StageStamp.Start(collectAllocations: true) : default;

    private void EndFirstOrderStage(RuntimeFirstOrderFrameTrace.Stage stage, RuntimePerformanceDiagnostics.StageStamp started)
    {
        if (started.Timestamp == 0 || _firstOrderFrames?.Collecting != true) return;
        var jit = started.ReadJitDelta();
        _firstOrderFrames.Record(stage, started.ElapsedMilliseconds, jit.Available ? jit.Milliseconds : double.NaN, started.AllocatedBytes);
    }

    /// <summary>把已有同步计时的固定键投向互斥外层或带名的嵌套子阶段，不动态拼接订单键。</summary>
    private void RecordFirstOrderStage(string key, double wall, RuntimePerformanceDiagnostics.JitMeasurement jit, long bytes)
    {
        var stage = key switch {
            "capture.versionRefresh" => RuntimeFirstOrderFrameTrace.Stage.Capture,
            "main.orderPreparations" => RuntimeFirstOrderFrameTrace.Stage.OrderCommands,
            "ui.focusOverlay" => RuntimeFirstOrderFrameTrace.Stage.Focus,
            "ui.cookerHighlight" => RuntimeFirstOrderFrameTrace.Stage.CookerHighlight,
            "capture.normal.firstSeen" => RuntimeFirstOrderFrameTrace.Stage.FirstSeen,
            "capture.normal.project" => RuntimeFirstOrderFrameTrace.Stage.FirstSeenProject,
            "capture.normal.trace" => RuntimeFirstOrderFrameTrace.Stage.FirstSeenTrace,
            "capture.normal.finance" => RuntimeFirstOrderFrameTrace.Stage.NormalFinance,
            "capture.normal.service" => RuntimeFirstOrderFrameTrace.Stage.NormalService,
            "capture.normal.wait" => RuntimeFirstOrderFrameTrace.Stage.NormalWait,
            "ui.focus.compose" => RuntimeFirstOrderFrameTrace.Stage.FocusCompose,
            "ui.focus.apply" => RuntimeFirstOrderFrameTrace.Stage.FocusApply,
            "ui.focus.tick" => RuntimeFirstOrderFrameTrace.Stage.FocusTick,
            "capture.changed.normal" => RuntimeFirstOrderFrameTrace.Stage.NormalRefresh,
            "capture.changed.rare" => RuntimeFirstOrderFrameTrace.Stage.RareRefresh,
            "capture.changed.runtime" => RuntimeFirstOrderFrameTrace.Stage.RuntimeFacts,
            "capture.normal.type" => RuntimeFirstOrderFrameTrace.Stage.NormalType,
            "capture.normal.identity" => RuntimeFirstOrderFrameTrace.Stage.NormalIdentity,
            "capture.normal.guest" => RuntimeFirstOrderFrameTrace.Stage.NormalGuest,
            "capture.normal.request" => RuntimeFirstOrderFrameTrace.Stage.NormalRequest,
            "capture.normal.state" => RuntimeFirstOrderFrameTrace.Stage.NormalState,
            "ui.seatHighlight" => RuntimeFirstOrderFrameTrace.Stage.SeatHighlight,
            "ui.orderHighlight" => RuntimeFirstOrderFrameTrace.Stage.OrderHighlight,
            // 真实界面的最终绑定包含来源核验、图像复制、裁剪和提交。它们嵌套在 OrderHighlight，
            // 分项仅用于定位同帧热点，不能再次从帧的总耗时扣除。
            "ui.order.source" => RuntimeFirstOrderFrameTrace.Stage.OrderSource,
            "ui.order.clone" => RuntimeFirstOrderFrameTrace.Stage.OrderClone,
            "ui.order.geometry" => RuntimeFirstOrderFrameTrace.Stage.OrderGeometry,
            "ui.order.activate" => RuntimeFirstOrderFrameTrace.Stage.OrderActivate,
            // 首条自动化请求可以先送酒；沿用业务层已有的计时范围，将其与稍后的成功开锅区分。
            "action.normal.lookup" => RuntimeFirstOrderFrameTrace.Stage.NormalLookup,
            "action.normal.beverage" => RuntimeFirstOrderFrameTrace.Stage.NormalBeverage,
            "action.delivery.commit" => RuntimeFirstOrderFrameTrace.Stage.DeliveryCommit,
            "action.cook.result" => RuntimeFirstOrderFrameTrace.Stage.CookResult,
            "action.normal.cook" => RuntimeFirstOrderFrameTrace.Stage.NormalCook,
            "action.rare.cook" => RuntimeFirstOrderFrameTrace.Stage.RareCook,
            "action.cook.precheck" => RuntimeFirstOrderFrameTrace.Stage.Precheck,
            "action.cook.validate" => RuntimeFirstOrderFrameTrace.Stage.Validate,
            "action.cook.commit" => RuntimeFirstOrderFrameTrace.Stage.Commit,
            "action.cook.setCook" => RuntimeFirstOrderFrameTrace.Stage.SetCook,
            "action.cook.register" => RuntimeFirstOrderFrameTrace.Stage.Register,
            "ui.cooker.prepareGrid" => RuntimeFirstOrderFrameTrace.Stage.CookerGrid,
            "ui.cooker.geometryMask" => RuntimeFirstOrderFrameTrace.Stage.CookerMask,
            _ => RuntimeFirstOrderFrameTrace.Stage.Count
        };
        if (stage != RuntimeFirstOrderFrameTrace.Stage.Count)
            _firstOrderFrames?.Record(stage, wall, jit.Available ? jit.Milliseconds : double.NaN, bytes);
    }
}
