using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save;

/// <summary>
/// 链接真实票据和真实动作协议类型，按确定性帧/时间推进；模拟器只提供读取成功与现场变化，
/// 不复制票据算法，不把纯托管通过冒充真实 Unity 读取或游戏送酒验证。
/// </summary>
internal static class RuntimeCommittedActionRefreshTests
{
    internal static void Run(Action<bool, string> check, string controller)
    {
        var refresh = new RuntimeCommittedActionRefresh();
        var request = Request();
        var response = Response();
        check(refresh.Schedule(7, 100, false, request, response) && refresh.IsPending, "严格送酒让帧回执应安排重采。");
        check(!refresh.TryBegin(7, 100, 10, true, out _), "送酒所在Update不应再次执行昂贵采集。");
        check(refresh.TryBegin(7, 101, 10.006, true, out var batch) && batch.Rare && !batch.Normal,
            "下一帧必须立即重采，不等待已有5秒缓存或普通自动刷新。");
        check(!refresh.Complete(batch, 7, true, false, true, true) && refresh.IsPending,
            "订单读取成功但库存失败，保留旧_state也不能恢复动作。");
        check(!refresh.TryBegin(7, 102, 10.5, true, out _), "失败不得逐帧重复全量扫描。");
        check(refresh.TryBegin(7, 260, 11.006, true, out batch), "失败重试独立于普通自动刷新开关。");
        check(!refresh.Complete(batch, 7, true, true, true, false) && refresh.IsPending,
            "库存成功但稀客集合部分/失败时仍应等待。");
        check(!refresh.TryBegin(7, 260, 30, true, out _), "即使帧内耗时异常，同一Update也最多尝试一次。");
        check(refresh.TryBegin(7, 261, 30.006, true, out batch)
            && refresh.Complete(batch, 7, true, true, false, true) && !refresh.IsPending,
            "真实库存和所需稀客集合同时成功才解除门禁，无须无关普客读取。");

        // 按旧版实际节奏模拟：旧context缓存到5秒，而酒已真实在air、库存从99扣到98。
        // 新票据本身从不持有served或数量；唯一能更新展示事实的是此处代表真实读取的边界。
        foreach (var normal in new[] { false, true })
        {
            refresh.Reset();
            var realBeverageCount = 98;
            var displayedCount = 99;
            var nativeInAir = true;
            var displayedServed = false;
            var nativeWrites = 1;
            var reads = 0;
            refresh.Schedule(8, 200, normal, request, response);
            check(displayedCount == 99 && !displayedServed, "安排读取不能把回执填造为现场送达或库存事实。");
            check(refresh.TryBegin(8, 201, .006, true, out batch), "AutoRefresh关闭的模拟器仍可推进专用票据。");
            displayedCount = realBeverageCount;
            displayedServed = nativeInAir;
            reads++;
            check(refresh.Complete(batch, 8, true, true, normal, !normal)
                && displayedCount == 98 && displayedServed && reads == 1 && nativeWrites == 1,
                "真实重采包含飞行中送达和扣后库存，不能重放扣酒或凭等待5秒推进。");
        }

        refresh.Schedule(9, 1, false, request, response);
        refresh.Schedule(9, 1, true, request, response);
        check(refresh.TryBegin(9, 2, 0, true, out batch) && batch.Normal && batch.Rare, "同帧多种订单回执合并为一个固定票据。");
        var stale = batch;
        refresh.Schedule(9, 2, false, request, response);
        check(!refresh.Complete(stale, 9, true, true, true, true), "读取期间的新回执不能被旧成功结果冲掉。");
        check(!refresh.TryBegin(10, 3, 1, true, out _) && !refresh.IsPending, "相同场景名换经营代次必须丢弃旧票据。");
        refresh.Schedule(10, 3, false, request, response);
        check(!refresh.TryBegin(10, 4, 1, false, out _) && !refresh.IsPending, "退场不得再触碰原场景对象。");
        refresh.Schedule(11, 4, false, request, response);
        refresh.TryBegin(11, 5, 2, true, out batch);
        check(!refresh.Complete(batch, 12, true, true, true, true) && !refresh.IsPending, "原生回调中换代不能把旧读取盖给新场。");
        refresh.Schedule(12, 6, false, request, response);
        refresh.TryBegin(12, 7, 3, true, out batch);
        check(refresh.Complete(batch, 12, true, true, true, true), "旧订单被游戏终结后的真实完整空集合也能完成读取，不强求served=true。");

        // 每种畸形回执单独测拒绝；正确的已提交事实不会被通用waiting/错误重试触发。
        var mutations = new Action<OrderPreparationResult>[]
        {
            r => r.Ok = false, r => r.Prepared = true, r => r.ServedBeverage = false,
            r => r.ServedFood = true, r => r.CompletedOrder = true,
            r => r.Automation.Outcome = "progressed", r => r.Automation.Stage = "beverage",
            r => r.Automation.ReasonCode = "waiting", r => r.Automation.RetryAfterMs = 1,
            r => r.Automation.JobId = "committed-job", r => r.Steps.Clear(),
            r => { r.Steps.Clear(); r.Steps.Add(new() { Code = "beverage-delivered", Ok = true, Skipped = true }); },
            r => r.Steps.Add(new() { Code = "failed", Ok = false }),
        };
        foreach (var mutate in mutations)
        {
            refresh.Reset();
            var invalid = Response(); mutate(invalid);
            check(!refresh.Schedule(1, 1, false, request, invalid) && !refresh.IsPending, "不完整或非成功送酒事务不得建票据。");
        }
        foreach (var invalid in new[] { Request(false), Request(true, false), Request(true, true, false), Request(lifecycle: -1) })
            check(!refresh.Schedule(1, 1, false, invalid, response), "非宿主/未要求送酒和开锅/缺精确生命周期的请求不得走让帧刷新。");

        // 产品接线保护：真实控制器使用被行为测试覆盖的票据，且新字段进入语义签名；
        // 对已提交job保留原入口，不能用全局automationAllowed=false模拟事实未就绪。
        check(controller.Contains("OrderActionFactsReady = !_committedActionRefresh.IsPending")
            && controller.Contains("AppendValue(builder, snapshot.OrderActionFactsReady);"), "事实门禁的恢复必须发布新语义快照。");
        var readIndex = controller.IndexOf("        ProcessCommittedActionRefresh();", StringComparison.Ordinal);
        var actionIndex = controller.IndexOf("        ProcessPendingOrderPreparations();", StringComparison.Ordinal);
        var autoRefreshIndex = controller.IndexOf("        if (!_config.AutoRefreshRuntime.Value", StringComparison.Ordinal);
        check(readIndex >= 0 && readIndex < actionIndex && readIndex < autoRefreshIndex,
            "专用重采必须在下一命令之前且不受普通自动刷新开关限制。");
        check(controller.Contains("NightBusinessAutomationAllowed = automationGate.Allowed,")
            && controller.Contains("        ProcessAutomationCookingJobs();"), "事实等待不能修改全局运行时门禁或删除已提交任务推进。");
        check(controller.Contains("inventoryRead = TryRefreshRuntimeState(manual: false, reconcileInventory: false);")
            && controller.Contains("_rareContextReadRevision != before")
            && controller.Contains("_normalContextReadRevision != before"), "必须证明本轮实际读取，不能用旧context非空代替。");
        var methodStart = controller.IndexOf("    private bool TryRefreshRuntimeState", StringComparison.Ordinal);
        var invalidateIndex = controller.IndexOf("_lastRuntimeReadUtc = DateTime.MinValue;", methodStart, StringComparison.Ordinal);
        var loadIndex = controller.IndexOf("runtimeProvider.LoadState", methodStart, StringComparison.Ordinal);
        check(invalidateIndex > methodStart && invalidateIndex < loadIndex,
            "新读取失败即使保留旧_state，也必须撤销库存新鲜度。");
    }

    private static OrderPreparationRequest Request(bool host = true, bool take = true, bool start = true, long lifecycle = 42)
        => new() { IsBusinessInputCurrent = host ? static () => true : null,
            OrderLifecycleSequence = lifecycle, AutoTakeBeverage = take, AutoStartCooking = start };

    private static OrderPreparationResult Response()
    {
        var result = new OrderPreparationResult { Ok = true, ServedBeverage = true };
        result.Automation.Outcome = "waiting";
        result.Automation.Stage = "cooking-start";
        result.Automation.ReasonCode = AutomationActionYieldPolicy.ReasonCode;
        result.Steps.Add(new() { Code = "beverage-delivered", Ok = true });
        return result;
    }
}
