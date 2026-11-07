using MystiaStewardCompanion.Save;

/// <summary>对真实观察器验证6/8/12/16ms边界、无GC小帧、精确身份与固定容量，不测游戏FPS。</summary>
internal static class RuntimeOrderArrivalDiagnosticsTests
{
    internal static void Run(Action<bool, string> check)
    {
        const long frequency = 1_000_000;
        var diagnostics = new RuntimeFrameStallDiagnostics();
        long now = 0;
        diagnostics.BeginFrame(now, frequency, "Work", 1, true, 0, 0, 0);
        diagnostics.ObserveOrder(now, 1, false, 1, "R0001");
        diagnostics.ObserveOrder(now, 1, false, 1, "different-name-is-not-a-new-order");
        foreach (var gap in new[] { 5_999, 6_000, 7_999, 8_000, 11_999, 12_000, 15_999, 16_000, 16_666, 16_667, 33_333 })
        {
            diagnostics.RecordUpdate(.25, 0);
            diagnostics.RecordLateUpdate(.5, 0);
            now += gap;
            diagnostics.BeginFrame(now, frequency, "Work", 1, true, 0, 0, 0);
        }
        check(diagnostics.TryDrain(5_000_000, frequency, out var report), "完整分桶窗口应输出。");
        check(report.Contains("gapAtLeast6Ms: 10\ngapAtLeast8Ms: 8\ngapAtLeast12Ms: 6\ngapAtLeast16Ms: 4"),
            "6/8/12/16ms阈值含等号且不受是否伴随GC影响。");
        check(report.Split("smallFrameSample:").Length - 1 == 8
            && report.Contains("gapMs=6;") && report.Contains("gapMs=16.666;"), "四个小帧区间应独立保留2个代表，不能被长帧挤掉。");
        check(report.Contains("orderObservations: total=1; kept=1; omitted=0; identityEvictions=0")
            && report.Contains("orderKind=rare; orderLifecycle=1; orderTrace=R0001;"), "相同生命周期改名/重复刷新不产生新单，样本必须关联精确身份。");
        check(report.Contains("arrivalFrames: kept=8; omitted=2; associationMs=2000")
            && report.Contains("first-observed-after-capture-not-native-birth"), "到单窗口独立有界并明确这是采集观察时刻，不冒充原生出生。");

        // 跨汇总保留去重身份，但同 trace 新生命周期及不同订单类型不能被吞。
        diagnostics.ObserveOrder(now, 1, false, 1, "R0001");
        diagnostics.ObserveOrder(now, 1, false, 2, "R0001");
        diagnostics.ObserveOrder(now, 1, true, 2, "N0002");
        diagnostics.RecordUpdate(1, 0);
        now = 5_006_000;
        diagnostics.BeginFrame(now, frequency, "Work", 1, true, 0, 0, 0);
        check(diagnostics.TryDrain(10_000_000, frequency, out report)
            && report.Contains("orderObservations: total=2; kept=2;")
            && report.Contains("arrivalFrames: kept=0; omitted=0;"), "相同trace新单需记录；距观察超过2秒的长间隔不能被归为到单附近样本。");

        // 新代次同一生命周期号应重新观察；旧代次/缺失身份/倒退时戳不能污染新窗口。
        diagnostics.BeginFrame(10_000_001, frequency, "Work", 2, true, 0, 0, 0);
        diagnostics.ObserveOrder(10_000_002, 1, false, 9, "wrong-generation");
        diagnostics.ObserveOrder(10_000_002, 2, false, -1, "unknown");
        diagnostics.ObserveOrder(10_000_000, 2, false, 9, "old-clock");
        diagnostics.ObserveOrder(10_000_002, 2, false, 1, "R0001");
        diagnostics.RecordUpdate(1, 0);
        diagnostics.BeginFrame(10_006_001, frequency, "Work", 2, true, 0, 0, 0);
        check(diagnostics.TryDrain(15_000_001, frequency, out report)
            && report.Contains("orderObservations: total=1; kept=1;")
            && report.Contains("orderObservation: sequence=1; kind=rare; lifecycle=1;"), "换场/代次必须清除去重与关联，非法身份不计为到单。");

        diagnostics.Reset();
        diagnostics.BeginFrame(0, frequency, "Work", 3, true, 0, 0, 0);
        for (var id = 1; id <= 140; id++) diagnostics.ObserveOrder(id, 3, true, id, "bounded");
        diagnostics.RecordUpdate(1, 0);
        diagnostics.BeginFrame(8_000, frequency, "Work", 3, true, 0, 0, 0);
        check(diagnostics.TryDrain(5_000_000, frequency, out report)
            && report.Contains("orderObservations: total=140; kept=32; omitted=108; identityEvictions=12")
            && report.Split("\norderObservation:").Length - 1 == 32, "观察事件及去重集合都必须有明确容量和省略统计。");
        check(report.Contains("sequence=109; kind=normal; lifecycle=109;")
            && report.Contains("sequence=140; kind=normal; lifecycle=140;"), "环形事件应按时间保留最近32笔，不无限驻留旧订单。");

        // 包括重复身份探测与新小帧路径，稳定观测不得创建对象、格式化或写日志。
        diagnostics.Reset();
        now = 0;
        for (var frame = 0; frame < 100; frame++) Observe();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < 10_000; frame++) Observe();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        check(allocated == 0, "小帧和重复新单关联的稳定路径必须零托管分配。");
        Console.WriteLine($"ORDER-ARRIVAL-FRAME-HOT-PATH frames=10000; allocatedBytes={allocated}; not-FPS");

        void Observe()
        {
            now += 8_000;
            diagnostics.BeginFrame(now, frequency, "Work", 3, true, 0, 0, 0);
            diagnostics.ObserveOrder(now, 3, false, 1, "stable");
            diagnostics.RecordUpdate(.25, 0);
            diagnostics.RecordLateUpdate(.5, 0);
        }
    }
}
