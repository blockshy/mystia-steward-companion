using System.Diagnostics;
using System.Runtime;
using System.Text.Json;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

/// <summary>以真实读取与投影代码覆盖“单个 DTO、多条捕获”的歧义和地址复用；游戏读写仍隔离。</summary>
internal static class SingleOrderTests
{
    internal static int Verify()
    {
        var checks = 0;
        var order = new FakeNode { Pointer = 71 }.Set("IsFullfilled", false);
        var controller = new FakeNode { Pointer = 72 }.Set("IsOrdering", true)
            .Set("OnPatientUpdatedCallback", new object()).Set("CurrentPatient", 2).Set("MaxPatient", 5);
        var normal = new CapturedRuntimeNormalOrder(order, controller, 101, 1);
        var rare = new CapturedRuntimeSpecialOrder(4, 2, "测试", 3, 4, false, false,
            DateTime.UnixEpoch, DateTime.UnixEpoch, "ptr:47", "Fixture")
            { OrderObject = order, ControllerObject = controller, OrderLifecycleSequence = 101 };
        var normalDto = new NormalBusinessOrder { OrderLifecycleSequence = 101, PatienceRemainingRatio = .8 };
        var rareDto = new NightBusinessOrder { OrderLifecycleSequence = 101, PatienceRemainingRatio = .8 };
        var normalContext = new NormalBusinessContext { OrdersReadComplete = true, Orders = new() { normalDto } };
        var rareContext = new NightBusinessContext { OrdersReadComplete = true, Orders = new() { rareDto } };
        var identity = (order.Pointer, controller.Pointer);
        RuntimeOrderTerminalReceiptStore.Active[identity] = 101;
        NormalOrderRuntimeCapture.Orders = new() { normal with { OrderLifecycleSequence = 102 }, normal };
        SpecialOrderRuntimeCapture.Orders.Clear();
        SpecialOrderRuntimeCapture.Orders.Add(rare with { OrderLifecycleSequence = 102 });
        SpecialOrderRuntimeCapture.Orders.Add(rare);
        void Expect(double? expected)
        {
            if (CurrentOrderPatienceProbe.Refresh(normalContext)!.Orders[0].PatienceRemainingRatio != expected
                || CurrentOrderPatienceProbe.Refresh(rareContext)!.Orders[0].PatienceRemainingRatio != expected)
                throw new InvalidOperationException("单订单刷新不符合唯一生命周期与动态耐心规则。");
            checks += 2;
        }

        try
        {
            Expect(.4);
            // 重复项在末尾才可见，不能在读到第一条匹配后提前访问游戏 getter。
            NormalOrderRuntimeCapture.Orders.Add(normal);
            SpecialOrderRuntimeCapture.Orders.Add(rare);
            controller.Reads.Clear();
            Expect(null);
            if (controller.Reads.Count != 0) throw new InvalidOperationException("歧义捕获触发了原生读取。");
            checks++;
            NormalOrderRuntimeCapture.Orders.RemoveAt(2);
            SpecialOrderRuntimeCapture.Orders.RemoveAt(2);
            // 原生 getter 内重用同一对指针。两个种类分别重置初始身份，独立检验读后复核。
            controller.OnRead = _ => RuntimeOrderTerminalReceiptStore.Active[identity] = 103;
            if (CurrentOrderPatienceProbe.Refresh(normalContext)!.Orders[0].PatienceRemainingRatio != null)
                throw new InvalidOperationException("普客同步换单恢复了旧耐心。");
            RuntimeOrderTerminalReceiptStore.Active[identity] = 101;
            if (CurrentOrderPatienceProbe.Refresh(rareContext)!.Orders[0].PatienceRemainingRatio != null)
                throw new InvalidOperationException("稀客同步换单恢复了旧耐心。");
            checks += 2;
            controller.OnRead = null;
            RuntimeOrderTerminalReceiptStore.Active[identity] = 101;
            NormalOrderRuntimeCapture.IsBusinessReady = SpecialOrderRuntimeCapture.IsBusinessReady = false;
            Expect(null);
            return checks;
        }
        finally
        {
            NormalOrderRuntimeCapture.IsBusinessReady = SpecialOrderRuntimeCapture.IsBusinessReady = true;
            RuntimeOrderTerminalReceiptStore.Active.Remove(identity);
            NormalOrderRuntimeCapture.Orders.Clear();
            SpecialOrderRuntimeCapture.Orders.Clear();
        }
    }

    /// <summary>
    /// 一次完整生产普客采集与单 DTO 耐心发布，先记录本进程首次执行，再记录热循环。
    /// 只用于解释托管工作量；原生读值由相同替身提供，不把结果换算为游戏帧率。
    /// </summary>
    internal static void Measure(DataRepository repository, bool current, string catalogSha)
    {
        if (!TestEvidence.HasFrozenBaseline) throw new InvalidOperationException("测量需要当前任务的冻结基线。");
        Func<NormalBusinessContext> capture;
        if (current)
        {
            var service = new RuntimeNormalOrderSnapshotService(repository);
            capture = () => CurrentOrderPatienceProbe.Refresh(service.Load())!;
        }
        else
        {
            var service = new BaselineNormalOrderSnapshotService(repository);
            capture = () => BaselineOrderPatienceProbe.Refresh(service.Load())!;
        }
        var watch = new Stopwatch();
        var jit = JitInfo.GetCompilationTime(currentThread: true);
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Start();
        var result = capture();
        watch.Stop();
        var coldAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var coldJitMs = (JitInfo.GetCompilationTime(currentThread: true) - jit).TotalMilliseconds;
        var coldMs = watch.Elapsed.TotalMilliseconds;
        if (result.Orders.Count != 1 || result.Orders[0].PatienceRemainingRatio != .6)
            throw new InvalidOperationException("首单测量未覆盖实际非空订单及耐心发布。");
        for (var i = 0; i < 100; i++) capture();
        const int iterations = 1000;
        allocated = GC.GetAllocatedBytesForCurrentThread();
        watch.Restart();
        for (var i = 0; i < iterations; i++) capture();
        watch.Stop();
        var warmAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Console.WriteLine(JsonSerializer.Serialize(new { current, catalogSha, coldMs, coldJitMs, coldAllocated,
            iterations, warmMs = watch.Elapsed.TotalMilliseconds, warmAllocated }));
    }
}
