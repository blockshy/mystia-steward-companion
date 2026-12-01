using MystiaStewardCompanion.Save;
using Stage = MystiaStewardCompanion.Save.RuntimeFirstOrderFrameTrace.Stage;

internal static class FirstOrderFrameTraceTests
{
    internal static void Run(Action<bool, string> check)
    {
        var trace = new RuntimeFirstOrderFrameTrace();
        var batches = new List<RuntimeFirstOrderFrameTrace.Batch>(8);
        Action<RuntimeFirstOrderFrameTrace.Batch> save = batches.Add;
        // 与后段“已有普客、等待首稀客”的 10,000 帧分开验证，覆盖经营空场到第一单前的长期等待。
        var idle = new RuntimeFirstOrderFrameTrace();
        for (var i = 1; i <= 128; i++) Idle(i);
        var idleBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 129; i < 10129; i++) Idle(i);
        var idleAllocated = GC.GetAllocatedBytesForCurrentThread() - idleBefore;
        check(idleAllocated == 0, "空场等首单的稳定 10,000 帧必须零分配。");
        void Idle(int id)
        {
            idle.Begin(id, id, 1000, 4, true, save);
            idle.Record(Stage.Update, 0.1, 0, 64);
            idle.Record(Stage.Focus, 0.02, 0, 0);
        }
        // 此测试为本进程第一次封存。记录冻结固定容量纯值的成本，与后台格式化分开；
        // 真机的 Mod 是 R2R 编译，离线冷 JIT 数字仅用于发现测试宿主内的回归。
        double coldFreezeMs = 0, warmFreezeMs = 0;
        long coldFreezeBytes = 0;
        for (var i = 1; i <= 450; i++)
        {
            var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            var stamp = System.Diagnostics.Stopwatch.GetTimestamp();
            trace.Begin(i, i * 10, 1000, 5, true, save);
            var duration = (System.Diagnostics.Stopwatch.GetTimestamp() - stamp) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            if (i == 400) { coldFreezeMs = duration; coldFreezeBytes = GC.GetAllocatedBytesForCurrentThread() - beforeBytes; }
            if (i == 403) warmFreezeMs = duration;
            trace.Record(Stage.Update, 1.5, 0, 64);
            if (i == 200)
            {
                trace.Record(Stage.Capture, 10, 4, 1000);
                trace.Record(Stage.FirstSeen, 3, 2, 400); // 嵌套，不能再从 Update 扣第二次。
                trace.Record(Stage.PublishFromUpdate, 6, 2, 200);
                trace.Record(Stage.Update, 25, 9, 2000);
                trace.Observe(4, 9, true, "旧代");
                trace.Observe(5, -1, true, "无生命周期");
                trace.Observe(5, 11, true, "N-0001");
                trace.Observe(5, 12, true, "N-0002");
                trace.Published(123456789, "signature-A");
            }
            if (i == 201) trace.Record(Stage.LateUpdate, 0.5, double.NaN, 64);
            if (i == 203) trace.Observe(5, 11, true, "N-0001", cooked: true);
            if (i == 211) trace.Observe(5, 15, false, "R-0001");
        }

        check(batches.Count == 3 && !trace.Collecting, "三个精确触发窗口各封存一次，后续不再采集。");
        var normal = batches.Single(b => b.Format().Contains("event: first-normal")).Format();
        check(normal.Contains("lifecycle=11; trace=N-0001; frame=200; interrupted=False")
            && normal.Contains("frames=399; before=199; after=199"), "窗口保留连续邻帧及精确事件，拒绝旧代、无身份和后续普客。");
        var focus = normal.Split('\n').Single(row => row.StartsWith("frame: 200,"));
        check(focus.Contains("Capture=1/10/4/1000") && focus.Contains("FirstSeen=1/3/2/400")
            && focus.Contains("otherUpdate,10.5,3,864") && focus.Contains("lastSnapshotUtcTicks=123456789; lastSignature=signature-A"),
            "同一帧合计应排除互斥外层并保留嵌套与快照身份。");
        check(normal.Contains("frame: 201,10,10,1.5,0,64,0.5,na,64"), "缺失的 JIT 与已测零值必须有区别。");
        check(normal.Contains("firstSecond: complete=True; frames=100; coveredMs=1000; over12Ms=0; over16Ms=0; worstMs=10; worstFrame=200; modMs=na; jitMs=na"),
            "整秒并列最长帧取最早帧，缺少 LateUpdate 不能把总成本冒记为已知。");
        check(batches.Any(b => b.Format().Contains("event: first-cook; generation=5; kind=normal; lifecycle=11; trace=N-0001; frame=203")),
            "锅次登记绑定到独立的成功帧。");

        // 切至新代次应覆盖环槽但绝不能污染已交给后台的不可变报告。
        trace.Begin(1, 4800, 1000, 6, true, save);
        trace.Observe(6, 1, false, "R-next");
        trace.Begin(0, 4801, 1000, 6, false, save);
        var closed = batches[^1].Format();
        check(closed.Contains("frame=1; interrupted=True; frames=1; before=0; after=0") && closed.Contains("frame: 1,0,na"),
            "不足两秒即暂停/收店，保存部分窗口并保持末帧间隔未知，不拼上一代。");
        check(normal == batches[0].Format(), "消费线程稍后渲染时不能看到新一场的覆盖内容。");
        trace.Begin(1, 4850, 1000, 6, true, save);
        trace.Observe(6, 1, false, "R-next");
        trace.Finish(save);
        check(batches.Count == 4, "暂停恢复不能将同一经营的首稀客再次计作首单。");

        // 1000 Hz 超过容量时，在覆盖触发帧之前提前封存，并严格保留同帧明细。
        for (var i = 1; i <= 1700; i++)
        {
            trace.Begin(i, 5000 + i, 1000, 7, true, save);
            if (i == 1100) trace.Observe(7, 20, true, "fast");
        }
        check(batches[^1].Format().Contains("frames=1024; before=512; after=511"), "超高帧率仍有硬容量且不会挤掉触发中心。");
        check(batches[^1].Format().Contains("firstSecond: complete=False; frames=512; coveredMs=512"),
            "帧数上限导致不足一秒的窗口应明确标记。");
        CheckFirstSecondBoundaries(check);

        // 单纯等待首位稀客期间持续写满数值环，不应每帧制造托管垃圾。
        for (var i = 1701; i < 2100; i++) Tick(i);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var time = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 2100; i < 12100; i++) Tick(i);
        var steadyMs = (System.Diagnostics.Stopwatch.GetTimestamp() - time) * 1000d / System.Diagnostics.Stopwatch.Frequency;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        check(bytes == 0, "稳定帧环及步骤聚合必须零托管分配。");
        Console.WriteLine($"FIRST-ORDER-FRAMES real numerical ring; waitNormal10000Bytes={idleAllocated}; waitRare10000Bytes={bytes}; steady10000Ms={steadyMs:F3}; " +
            $"coldFreezeMs={coldFreezeMs:F3}; coldFreezeBytes={coldFreezeBytes}; warmFreezeMs={warmFreezeMs:F3}; emitted={batches.Count}; not-FPS");
        void Tick(int id)
        {
            trace.Begin(id, 5000 + id, 1000, 7, true, save);
            trace.Record(Stage.Capture, 0.023, 0, 10);
            trace.Record(Stage.Update, 0.143, 0, 100);
        }
    }

    /// <summary>以不等长帧验证 12/16 ms 严格阈值、一秒末尾跨界长帧、累计数及提前收店。</summary>
    private static void CheckFirstSecondBoundaries(Action<bool, string> check)
    {
        var trace = new RuntimeFirstOrderFrameTrace();
        var batches = new List<RuntimeFirstOrderFrameTrace.Batch>();
        var timestamps = new[] { 0, 12, 28, 48, 98, 1023, 2040 };
        for (var i = 0; i < timestamps.Length; i++)
        {
            trace.Begin(i + 1, timestamps[i], 1000, 1, true, batches.Add);
            if (i == 0) trace.Observe(1, 1, true, "N-boundary");
            trace.Record(Stage.Update, 3, 0.25, 1);
            trace.Record(Stage.LateUpdate, 1, 0.125, 1);
        }
        var report = batches.Single().Format();
        check(report.Contains("firstSecond: complete=True; frames=5; coveredMs=1023; over12Ms=4; over16Ms=3; worstMs=925; worstFrame=5; modMs=20; jitMs=1.875"),
            "跨边界的完整长帧只计一次；缺少后续一整秒不影响已经完成的首秒。");
        trace.Begin(1, 3000, 1000, 2, true, batches.Add);
        trace.Observe(2, 2, true, "N-close");
        trace.Finish(batches.Add);
        check(batches[^1].Format().Contains("firstSecond: complete=False; frames=0; coveredMs=0; over12Ms=0; over16Ms=0; worstMs=na; worstFrame=na; modMs=na; jitMs=na"),
            "只有首见且尚无已完成间隔时不能虚构最长帧或零 JIT。");
    }
}
