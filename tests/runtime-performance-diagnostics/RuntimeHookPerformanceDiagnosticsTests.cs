using System.Globalization;
using MystiaStewardCompanion.Save;

/// <summary>验证完整Hook观测与原Update观测分离、嵌套不重复、关闭零分配及窗口有界。</summary>
internal static class RuntimeHookPerformanceDiagnosticsTests
{
    internal static void Run(Action<bool, string> check)
    {
        var owner = new object();
        RuntimeHookPerformanceDiagnostics.Clear(owner);
        for (var index = 0; index < 100; index++) using (RuntimeHookPerformanceDiagnostics.Measure("disabled")) { }
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 10000; index++) using (RuntimeHookPerformanceDiagnostics.Measure("disabled", 1, 2)) { }
        check(GC.GetAllocatedBytesForCurrentThread() == bytes, "关闭Hook观测的10000次入口零托管分配");
        check(!Drain(owner, out _), "未绑定窗口不得输出虚假Hook观测");

        RuntimeHookPerformanceDiagnostics.Bind(owner);
        using (var outer = RuntimeHookPerformanceDiagnostics.Measure("hook.outer", 7))
        {
            outer.SetLifecycle(91);
            using (RuntimeHookPerformanceDiagnostics.Measure("hook.inner", 7, 92))
            { GC.KeepAlive(new byte[1024]); Thread.Sleep(4); }
        }
        using (RuntimeHookPerformanceDiagnostics.EnterModFrameWork())
            using (RuntimeHookPerformanceDiagnostics.Measure("hook.inside", 7, 93)) { }
        check(Drain(owner, out var report), "Update之外的Hook也应进入窗口");
        check(report.Contains("outermostCalls: 2;") && report.Contains("outsideModCalls=1"), "嵌套只计一个根调用，Mod内部与外部范围分开");
        check(report.Contains("hook: hook.outer; count=1;") && report.Contains("hook: hook.inner; count=1;"), "子Hook仍保留独立明细");
        check(report.Contains("maxGeneration=7; maxLifecycle=91") && report.Contains("lastGeneration=7; lastLifecycle=91"), "出生后可补精确生命周期关联");
        var outerValues = ReadMetric(report, "hook.outer"); var innerValues = ReadMetric(report, "hook.inner");
        check(outerValues["inclusiveMs"] >= innerValues["inclusiveMs"] && outerValues["exclusiveMs"] <= outerValues["inclusiveMs"], "独占墙钟必须扣除嵌套范围");
        check(Math.Abs(outerValues["inclusiveMs"] - outerValues["exclusiveMs"] - innerValues["inclusiveMs"]) < .01, "父独占值与子包含值不能重复累加");
        check(outerValues["allocatedBytes"] >= 1024 && innerValues["allocatedBytes"] >= 1024
            && outerValues["exclusiveBytes"] < outerValues["allocatedBytes"], "当前线程分配同样扣除嵌套Hook");
        check(report.Contains("jitSamples=1;") && report.Contains("jitAtMaxAvailable=True"), "JIT观测与同次最大墙钟配对");
        check(!Drain(owner, out _), "已排出数据不可重复输出");

        // 固定键状态在排出后复用，避免第一次使用每个窗口都创建Metric对象。
        for (var index = 0; index < 100; index++) using (RuntimeHookPerformanceDiagnostics.Measure("hook.hot")) { }
        bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 10000; index++) using (RuntimeHookPerformanceDiagnostics.Measure("hook.hot")) { }
        check(GC.GetAllocatedBytesForCurrentThread() == bytes, "启用后的稳定10000次Hook观测零托管分配");
        Drain(owner, out _);
        var held = RuntimeHookPerformanceDiagnostics.Measure("hook.held");
        Task.Run(held.Dispose).GetAwaiter().GetResult();
        check(!Drain(owner, out _), "错误线程释放不可关闭主线程尚在执行的Hook");
        held.Dispose();
        check(Drain(owner, out report) && report.Contains("hook: hook.held; count=1;"), "原线程可正常关闭自己的Hook");
        held.Dispose();
        check(!Drain(owner, out _), "重复Dispose不得重复记录");

        var cancelled = RuntimeHookPerformanceDiagnostics.Measure("hook.cancelled");
        RuntimeHookPerformanceDiagnostics.Clear(owner); cancelled.Dispose();
        check(!Drain(owner, out _), "解绑后旧scope整体丢弃");
        RuntimeHookPerformanceDiagnostics.Bind(owner);
        var parent = RuntimeHookPerformanceDiagnostics.Measure("bad.parent");
        var child = RuntimeHookPerformanceDiagnostics.Measure("bad.child");
        parent.Dispose(); child.Dispose();
        check(Drain(owner, out report) && report.Contains("scopeFailures=1"), "错序释放显式报告且恢复栈，不产生负时间");
        for (var index = 0; index < 70; index++) using (RuntimeHookPerformanceDiagnostics.Measure("bounded." + index)) { }
        check(Drain(owner, out report) && report.Contains("dropped=8"), "固定64键上限包含已有两键并报告多余观测");
        RuntimeHookPerformanceDiagnostics.Reset(owner);
        var scopes = new RuntimeHookPerformanceDiagnostics.Scope[RuntimeHookPerformanceDiagnostics.MaximumDepth + 1];
        for (var index = 0; index < scopes.Length; index++) scopes[index] = RuntimeHookPerformanceDiagnostics.Measure("deep");
        for (var index = scopes.Length - 1; index >= 0; index--) scopes[index].Dispose();
        check(Drain(owner, out report) && report.Contains("outermostCalls: 1;")
            && report.Contains("dropped=1"), "32层深度边界不得无限增长，内层超额显式报告");
        RuntimeHookPerformanceDiagnostics.Reset(owner);
        for (var index = 0; index < 20; index++) using (RuntimeHookPerformanceDiagnostics.Measure("slow", 8, index + 1)) { Thread.Sleep(3); }
        check(Drain(owner, out report) && report.Split("hookSample:").Length - 1 == 16
            && report.Contains("omittedSlowSamples=4"), "慢调用样本固定16条，汇总仍保留全部调用");
        RuntimeHookPerformanceDiagnostics.Clear(owner);

        // 游戏可能先在自己的 Update 触发订单，再轮到 Mod Update；两个编号各有含义。
        // 即使没有达到慢阈值也必须留下一对时钟和帧号，后台线程不能读取 Unity 帧号。
        var unityFrame = 2100;
        var reads = 0;
        RuntimeHookPerformanceDiagnostics.Bind(owner, () => { reads++; return unityFrame; });
        RuntimeHookPerformanceDiagnostics.BeginInterval(owner, 9, 801);
        Task.Run(() => RuntimeHookPerformanceDiagnostics.Measure("hook.order.normal", 9, orderSource: "OffThread").Dispose()).Wait();
        var pending = RuntimeHookPerformanceDiagnostics.Measure("hook.order.normal", 9, orderSource: "ControllerOrderAdd");
        RuntimeHookPerformanceDiagnostics.RecordOrderBirth("hook.order.normal", "ControllerOrderAdd", 9, 15);
        RuntimeHookPerformanceDiagnostics.RecordOrderBirth("hook.order.rare", "ControllerOrderAdd", 9, 16);
        RuntimeHookPerformanceDiagnostics.RecordOrderBirth("hook.order.normal", "ControllerOrderAdd", 10, 17);
        RuntimeHookPerformanceDiagnostics.BeginInterval(owner, 9, 802);
        unityFrame++;
        pending.Dispose();
        check(reads == 2 && Drain(owner, out report)
            && report.Contains("source=ControllerOrderAdd; generation=9; lifecycle=15; intervalFrame=801; exitIntervalFrame=802; unityFrame=2100; exitUnityFrame=2101; enterTicks=")
            && report.Contains("; exitTicks=") && !report.Contains("OffThread"), "同步订单入退与Unity、Mod双帧号配对");
        for (var i = 0; i < RuntimeHookPerformanceDiagnostics.MaximumOrderSamples + 3; i++)
            RuntimeHookPerformanceDiagnostics.Measure("hook.order.rare", 10, orderSource: "ManualOrderSet").Dispose();
        check(Drain(owner, out report) && report.Contains("; omitted=3")
            && report.Contains("intervalFrame=na; exitIntervalFrame=na") && report.Split("\norderHook:").Length - 1 == 32,
            "换代不给新订单旧帧号，短订单样本也有独立上限");
        check(reads == 2 + 2 * RuntimeHookPerformanceDiagnostics.MaximumOrderSamples, "满窗后仍反复读取原生帧号");
        // 计数器和数组已准备，模拟同一热入口的大量通知，只丢日志细项，不产生额外业务操作。
        for (var i = 0; i < 100; i++) RuntimeHookPerformanceDiagnostics.Measure("hook.order.normal", 9, orderSource: "ControllerOrderAdd").Dispose();
        bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10000; i++) RuntimeHookPerformanceDiagnostics.Measure("hook.order.normal", 9, orderSource: "ControllerOrderAdd").Dispose();
        check(GC.GetAllocatedBytesForCurrentThread() == bytes, "满窗稳定订单通知应零托管分配");
        RuntimeHookPerformanceDiagnostics.Clear(owner);
        RuntimeHookPerformanceDiagnostics.Bind(owner, static () => throw new InvalidOperationException("不可读"));
        RuntimeHookPerformanceDiagnostics.Measure("hook.order.normal", 11, orderSource: "ControllerOrderAdd").Dispose();
        check(Drain(owner, out report) && report.Contains("unityFrame=na; exitUnityFrame=na")
            && report.Contains("scopeFailures=0"), "原生帧号不可读只影响诊断字段");
        RuntimeHookPerformanceDiagnostics.Clear(owner);
    }

    /// <summary>生产环境由聚合消费者调用 Format；断言也从独立线程格式化，验证不读取生产线程现场。</summary>
    private static bool Drain(object owner, out string text)
    {
        text = "";
        if (!RuntimeHookPerformanceDiagnostics.TryDrain(owner, out var frozen)) return false;
        text = Task.Run(frozen.Format).GetAwaiter().GetResult();
        return true;
    }

    private static Dictionary<string, double> ReadMetric(string report, string key)
    {
        var line = report.Split('\n').Single(value => value.StartsWith("hook: " + key + ";", StringComparison.Ordinal));
        return line.Split(';').Skip(1).Select(value => value.Trim().Split('='))
            .Where(value => value.Length == 2 && double.TryParse(value[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            .ToDictionary(value => value[0], value => double.Parse(value[1], CultureInfo.InvariantCulture));
    }
}
