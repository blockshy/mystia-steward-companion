using System.Reflection;
using System.Runtime.CompilerServices;
using MystiaStewardCompanion.Save;

/// <summary>
/// 验证编译观测独立于墙钟、可用性和线程归属。真实PrepareMethod仅编译本测试模块中的
/// 哨兵方法；若错误执行方法体会直接失败，不以虚假业务请求触发任何生产动作。
/// </summary>
internal static class RuntimeThreadJitTests
{
    internal static void Run(Action<bool, string> check)
    {
        var window = new RuntimePerformanceDiagnostics();
        window.Reset(0);
        window.Record("cold", 10);
        window.RecordJit("cold", new(true, 2, 3, 120));
        window.Record("cold", 6);
        window.RecordJit("cold", new(true, 4, 1, 30));
        window.Record("cold", 1);
        window.RecordJit("cold", default);
        window.RecordJit("missing-wall-scope", new(true, 99, 99, 99));
        check(window.TryDrain(5, out var report), "编译数据应随正常五秒窗口排出。");
        check(report.Contains("jitSamples=2; jitUnavailable=1; jitTotalMs=6; jitMaxMs=4; jitMethods=4; jitIlBytes=150"),
            "当前线程编译统计应保留总量、最大值、计数与不可用观测。");
        check(!report.Contains("missing-wall-scope"), "编译观测不能创建额外动态阶段或伪造墙钟样本。");
        check(report.Contains("jitAtMaxWallAvailable=True; jitAtMaxWallMs=2; wallAtMaxJitMs=6"),
            "墙钟最大值与编译最大值来自不同调用时，必须保留各自真实配对而非拼接两个max。");
        window.Record("cold", 0);
        window.RecordJit("cold", new(true, 0, 0, 0));
        check(window.TryDrain(10, out report) && report.Contains("jitSamples=1; jitUnavailable=0; jitTotalMs=0; jitMaxMs=0; jitMethods=0; jitIlBytes=0"),
            "新窗口必须清空编译增量，已观测零值与不可用必须区分。");

        // 先准备测量器本身，实际冷目标直到scope建立后才准备，覆盖调用者包住首次编译的边界。
        for (var i = 0; i < 16; i++) _ = RuntimePerformanceDiagnostics.StageStamp.Start().ReadJitDelta();
        var method = typeof(RuntimeThreadJitTests).GetMethod(nameof(ColdTarget), BindingFlags.NonPublic | BindingFlags.Static)!;
        var stamp = RuntimePerformanceDiagnostics.StageStamp.Start();
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        var actual = stamp.ReadJitDelta();
        check(actual.Available && actual.Methods >= 1 && actual.IlBytes > 0 && actual.Milliseconds >= 0,
            "实际CLR首次编译应由调用者的同线程观测覆盖，目标方法体不能被执行。");
        var repeated = RuntimePerformanceDiagnostics.StageStamp.Start();
        RuntimeHelpers.PrepareMethod(method.MethodHandle);
        var repeat = repeated.ReadJitDelta();
        check(repeat.Available && repeat.Methods == 0, "重复准备同方法不应虚构新的编译计数。");
        check(!RuntimePerformanceDiagnostics.StageStamp.Start(collectJit: false).ReadJitDelta().Available,
            "关闭编译采样时不能把未观测标成零编译。");

        var sameThreadStamp = RuntimePerformanceDiagnostics.StageStamp.Start();
        var crossThread = Task.Run(sameThreadStamp.ReadJitDelta).GetAwaiter().GetResult();
        check(!crossThread.Available, "不同线程不能相减CLR线程累计计数。");

        var owner = new object();
        var wallCalls = 0;
        var jitCalls = 0;
        RuntimePerformanceDiagnostics.BindStageRecorder(owner, (_, _) => wallCalls++, (_, value) =>
        {
            check(value.Available, "同线程服务scope应提供有效编译观测。");
            jitCalls++;
        });
        using (RuntimePerformanceDiagnostics.MeasureStage("service")) { }
        check(wallCalls == 1 && jitCalls == 1, "服务scope须把同次墙钟和编译数据交给各自记录器。");
        var cancelled = RuntimePerformanceDiagnostics.MeasureStage("cancelled");
        RuntimePerformanceDiagnostics.ClearStageRecorder(owner);
        cancelled.Dispose();
        check(wallCalls == 1 && jitCalls == 1, "关闭诊断后旧scope不得写入墙钟或编译记录。");

        Action<string, double> sameWallRecorder = (_, _) => wallCalls++;
        RuntimePerformanceDiagnostics.BindStageRecorder(owner, sameWallRecorder, (_, _) => jitCalls++);
        var replacedJitSink = RuntimePerformanceDiagnostics.MeasureStage("replaced-jit");
        RuntimePerformanceDiagnostics.BindStageRecorder(owner, sameWallRecorder, (_, _) => throw new InvalidOperationException("不能调用替换后的接收器"));
        replacedJitSink.Dispose();
        check(wallCalls == 1 && jitCalls == 1, "仅替换JIT接收器时旧scope也必须整体撤销，不能跨记录代次。");
        RuntimePerformanceDiagnostics.ClearStageRecorder(owner);

        var gate = new RuntimeManagedPreparationGate();
        check(!gate.Observe("Main", false, false, false) && gate.Observe("Main", false, false, false),
            "同一主菜单须连续两个Update确认后才准备。");
        check(!gate.Observe("Work", true, true, false) && !gate.Observe("Work", true, true, true),
            "Work即使残留准备页ready、经营尚未active，也不能提前编译。");
        check(!gate.Observe("Day", false, true, false), "未载入的Day不能借用旧准备标记。");
        check(!gate.Observe("Day", true, false, false) && gate.Observe("Day", true, false, false),
            "真实已载入白天场景可独立恢复准备。");
        check(!gate.Observe("Day", true, false, true), "活动经营事实优先撤销任何场景许可。");
        check(!gate.Observe("WorkPrep", false, true, false) && gate.Observe("WorkPrep", false, true, false),
            "真正准备页就绪后须跨一个正常Update再开始。");
        check(!gate.Observe("Loading", true, true, false) && !gate.Observe("", true, true, false),
            "未知或加载场景永远不靠ready标记获得许可。");

        // 这是诊断读取的分配边界，不是游戏FPS基准；稳定同步计数不应产生每帧托管垃圾。
        for (var i = 0; i < 128; i++) _ = RuntimePerformanceDiagnostics.StageStamp.Start().ReadJitDelta();
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10000; i++) _ = RuntimePerformanceDiagnostics.StageStamp.Start().ReadJitDelta();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        check(allocated == 0, "稳定阶段的CLR编译观测必须零托管分配。");
        Console.WriteLine($"Thread JIT diagnostics: actual methods={actual.Methods}; ilBytes={actual.IlBytes}; stable10000AllocatedBytes={allocated}; not-FPS");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ColdTarget(int value) => throw new InvalidOperationException("诊断测试不得调用冷目标方法体：" + value);
}
