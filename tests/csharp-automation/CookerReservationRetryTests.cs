using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application.Automation;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 从实际选锅问题提炼出双料理台订单。使用正式调度器、精确请求回执和可控业务时钟，
/// 验证区分“请求已结束且确认未开锅”和“锅次已提交或结果仍不明”的预约处理。
/// </summary>
internal static class CookerReservationRetryTests
{
    internal static void Run(Action<bool, string> check, Func<JsonObject> rareInput)
    {
        foreach (var rare in new[] { false, true })
        foreach (var reason in new[] { "", "cooking-cooker-waiting", "ingredients-unavailable-before-cooking" })
        {
            var input = Tables(rareInput, normal: !rare, rare: rare);
            var engine = new AutomationCoordinator();
            var first = J.Objects(engine.Advance(input, 1501)["commands"]).Single();
            check(Model(first) == 14, "两台料理台空闲时先预约偏好最高的超·料理台");
            var response = NoStart();
            if (reason.Length != 0)
            {
                // 游戏先成功定位订单，随后在扣料前跳过开锅；前一步的 ok 不能误当成已经制菜。
                response["ok"] = true;
                response["automation"]!["reasonCode"] = reason;
                response["automation"]!["retryAfterMs"] = 1000;
                var steps = new JsonArray(J.Object(("code", ""), ("name", rare ? "选择订单" : "选择普客订单"),
                    ("ok", true), ("skipped", false)));
                if (!rare) steps.Add(J.Object(("code", ""), ("name", "匹配普客订单"), ("ok", true), ("skipped", false)));
                // 这两类订单均关闭送酒，游戏仍记录一次无原因码的 AddSkipped 操作。
                steps.Add(J.Object(("code", ""), ("name", rare ? "自动送达酒水" : "普客送达酒水"), ("ok", true), ("skipped", true)));
                steps.Add(J.Object(("code", reason), ("name", rare ? "自动开始料理" : "普客开始料理"), ("ok", true), ("skipped", true)));
                response["steps"] = steps;
            }
            engine.Complete((long)J.Num(first["requestId"]), response, 1510);

            // 普客 800 ms 后自然再调度；稀客由另一笔已跟踪订单的终态事件提前唤醒。
            // 两次都在同一个 1500 ms 预约周期内，现场空闲状态、模型排序与订单内容相同。
            if (rare) input["snapshot"]!["automationEvents"] = JsonNode.Parse("""
                [{"sequence":7,"targetKind":"normal","traceId":"N1","orderKey":"N1","orderLifecycleSequence":1,
                  "terminal":true,"outcome":"blocked","code":"manual-resolution-required",
                  "reasonCode":"cooking-delivery-commit-uncertain","orderRuntimeKind":"Normal",
                  "orderId":"0x100","orderControllerId":"0x200","message":"另一普客单已进入终态"}]
                """);
            var retry = J.Objects(engine.Advance(input, 2710)["commands"]).Single();
            check(Model(retry) == 14 && J.Num(retry["requestId"]) != J.Num(first["requestId"]),
                $"{(rare ? "稀客" : "普客")}同周期收到未开锅回执后仍可重选首选（{reason}）");
        }

        // 两张订单同帧各自拿到一个槽。第一张确认未开锅时只能退还自己的预约，
        // 第二张请求仍在途；随后到达的重复旧回执也不能更改第二张的保护。
        var mixed = Tables(rareInput, normal: true, rare: true);
        var coordinator = new AutomationCoordinator();
        var commands = J.Objects(coordinator.Advance(mixed, 1501)["commands"]).ToArray();
        var normalCommand = commands.Single(c => J.Str(c["action"]) == "complete-normal");
        var rareCommand = commands.Single(c => J.Str(c["action"]) == "prepare-rare");
        check(Model(normalCommand) == 14 && Model(rareCommand) == 29, "普客与稀客同帧准入时各用一个槽");
        coordinator.Complete((long)J.Num(normalCommand["requestId"]), NoStart(), 1510);
        coordinator.Complete((long)J.Num(normalCommand["requestId"]), NoStart(), 1511);
        check(Reserved(coordinator).SequenceEqual(new[] { 1 }), "未开锅回执只归还本单首选槽，并保护另一单在途的备用槽");
        var next = J.Objects(coordinator.Advance(mixed, 2710)["commands"]).Single();
        check(Model(next) == 14, "另一订单的在途请求未完成时，仍可安全重用已归还的首选槽");
        coordinator.Complete((long)J.Num(normalCommand["requestId"]), NoStart(), 2711);
        check(Reserved(coordinator).SequenceEqual(new[] { 0, 1 }), "旧请求重复返回时不释放同槽的新预约");

        // 宿主在动作入口前发现计划已经过期。构造实际 BuildSupersededOrderResult 的两层编码：
        // 外层指明命令取消，失败的场景检查步骤仍沿用 BuildUnavailableOrderResult 的既有原因码。
        var replaced = NoStart();
        replaced["automation"] = J.Object(("outcome", "cancelled"), ("stage", "command"),
            ("reasonCode", "automation-command-superseded"), ("retryAfterMs", 1000), ("jobId", ""));
        replaced["steps"] = new JsonArray(J.Object(("code", "runtime-unavailable"), ("name", "场景检查"),
            ("ok", false), ("skipped", false)));
        coordinator.Complete((long)J.Num(next["requestId"]), replaced, 2712);
        check(Reserved(coordinator).SequenceEqual(new[] { 1 }), "宿主进入游戏前已撤销普客命令，保留另一笔稀客的在途预约");
        coordinator.Abandon((long)J.Num(rareCommand["requestId"]));
        check(!Reserved(coordinator).Any(), "明确未下发的剩余命令被放弃后两台均可重新预约");

        // 已送料理的稀客走完成预检。此时另一桌普客正在占用首选厨具，
        // 无论预检被宿主拒绝，还是成功移交只送酒的续接，都不能借用或清除普客预约。
        foreach (var cancelled in new[] { false, true })
        {
            var input = Tables(rareInput, normal: true, rare: true);
            input["preferences"]!["autoPrepTakeBeverage"] = true;
            input["snapshot"]!["nightBusiness"]!["orders"]![0]!["hasServedFood"] = true;
            input["recommendations"]!["recommendations"]![0]!["order"]!["hasServedFood"] = true;
            var engine = new AutomationCoordinator();
            var initial = J.Objects(engine.Advance(input, 1501)["commands"]).ToArray();
            var preflight = initial.Single(c => J.Str(c["action"]) == "complete-rare");
            check(!J.Bool(preflight["payload"]!["autoStartCooking"]) && Reserved(engine).SequenceEqual(new[] { 0 }),
                "稀客完成预检与普客开锅同时准入时只有普客持有首选槽");
            var waiting = J.Object(("ok", true), ("steps", new JsonArray()),
                ("automation", J.Object(("outcome", "waiting"), ("stage", "order"), ("retryAfterMs", 0))));
            engine.Complete((long)J.Num(preflight["requestId"]), cancelled ? replaced : waiting, 1510);
            var followup = J.Objects(engine.Advance(input, 1511)["commands"]).ToArray();
            check(cancelled ? followup.Length == 0 : followup.Length == 1
                && J.Str(followup[0]["action"]) == "prepare-rare" && J.Bool(followup[0]["payload"]!["autoTakeBeverage"])
                && !J.Bool(followup[0]["payload"]!["autoStartCooking"]), "预检被拒绝时停止续接，通过时只恢复送酒");
            check(Reserved(engine).SequenceEqual(new[] { 0 }), "预检返回后另一单的在途厨具仍受保护");
        }

        // 同一帧的原生空闲快照可能尚未赶上动作。分别只给出一种开锅或已执行步骤的证据，
        // 以及提交不确定与结构缺失的回执，确保均无法仅凭“等待”二字归还当前预约。
        foreach (var evidence in new[] { "prepared", "job", "started-step", "uncertain", "missing-steps",
                     "empty-step-in-cooker-wait", "failed-cooking-in-cooker-wait", "post-payment" })
        {
            var engine = new AutomationCoordinator();
            var first = J.Objects(engine.Advance(Tables(rareInput, normal: true, rare: false), 1501)["commands"]).Single();
            var response = NoStart();
            switch (evidence)
            {
                case "prepared": response["prepared"] = true; break;
                case "job": response["automation"]!["jobId"] = "CJ-existing"; break;
                case "started-step":
                    response["steps"] = new JsonArray(J.Object(("code", "cooking-started"), ("ok", true), ("skipped", false)));
                    break;
                case "uncertain": response["automation"]!["reasonCode"] = "cooking-start-unowned"; break;
                case "missing-steps": response.Remove("steps"); break;
                case "empty-step-in-cooker-wait":
                case "failed-cooking-in-cooker-wait":
                    // 外层给出常见的等锅原因，内层却有无法确认的步骤或未跳过的制作失败。
                    // 结果归约会优先报告等锅；自动化还须检查每一步，才能确认厨具没有被使用。
                    response["automation"]!["reasonCode"] = "cooking-cooker-waiting";
                    response["steps"] = new JsonArray(evidence == "empty-step-in-cooker-wait" ? new JsonObject()
                        : J.Object(("code", ""), ("name", "普客开始料理"), ("ok", false), ("skipped", false)));
                    break;
                case "post-payment":
                    // 原生 SetCook 前后抛错走失败分支，结果不明时绝不能当成普通扣料前等待。
                    response["automation"]!["outcome"] = "retryable-failure";
                    response["automation"]!["reasonCode"] = "command-failed";
                    response["steps"] = new JsonArray(J.Object(("code", ""), ("name", "自动开始料理"), ("ok", false), ("skipped", false)));
                    break;
            }
            engine.Complete((long)J.Num(first["requestId"]), response, 1510);
            check(Reserved(engine).SequenceEqual(new[] { 0 }), $"已有锅次或提交未获确认时仍保护首选槽：{evidence}");
        }

        // 故意让游戏快照继续显示两台空闲：换周期后，一张订单的原生实物需要重新读取，
        // 另一张还没交回的请求仍持有备用槽，不能把二者都视作已经到期。
        var delayed = new AutomationCoordinator();
        var delayedInput = Tables(rareInput, normal: true, rare: true);
        var pair = J.Objects(delayed.Advance(delayedInput, 1501)["commands"]).ToArray();
        var completed = pair.Single(c => J.Str(c["action"]) == "complete-normal");
        var inFlight = pair.Single(c => J.Str(c["action"]) == "prepare-rare");
        var uncertain = NoStart();
        uncertain["automation"]!["reasonCode"] = "cooking-start-unowned";
        delayed.Complete((long)J.Num(completed["requestId"]), uncertain, 1510);
        check(Reserved(delayed).SequenceEqual(new[] { 0, 1 }), "同周期同时保护有疑义的锅次和在途请求");
        delayed.Advance(delayedInput, 3001);
        check(Reserved(delayed).Contains(1), "跨周期仍保留原稀客在途请求的物理槽");
        delayed.Abandon((long)J.Num(inFlight["requestId"]));
        check(!Reserved(delayed).Contains(1), "跨周期仍能用原请求标识明确归还其厨具");
    }

    /// <summary>沿用普客固定目标和稀客唯一主方案的正式协议，同时写入两台实物的原生型号。</summary>
    private static JsonObject Tables(Func<JsonObject> rareInput, bool normal, bool rare)
    {
        var input = rareInput();
        var settings = input["preferences"]!;
        settings["autoNormalOrderEnabled"] = normal;
        settings["autoRareOrderEnabled"] = rare;
        settings["autoPrepTakeBeverage"] = false;
        var runtime = input["snapshot"]!["recommendationState"]!;
        runtime["nightCookingRules"] = J.Object(("status", "ready"), ("signature", "two-boards"), ("ingredientCostMultiplier", 1));
        runtime["placedCookerTypeIds"] = new JsonArray(5);
        var units = J.Objects(runtime["placedCookers"]).ToArray();
        units[0]["cookerId"] = 14;
        units[1]["cookerId"] = 29;
        foreach (var unit in units) unit["typeIds"] = new JsonArray(5);
        input["data"]!["recipes"]![0]!["cooker"] = "料理台";
        var rarePlan = input["recommendations"]!["recommendations"]![0]!["executionPlans"]![0]!;
        rarePlan["food"]!["recipe"]!["cooker"] = "料理台";
        rarePlan["eligibleCookerIds"] = new JsonArray(14, 29);
        input["normalExecutionTargets"]!["targets"] = JsonNode.Parse("""
            [{"orderKey":"N1|lifecycle:1","message":"","target":{"matchFoodId":100,"matchBeverageId":1,
              "foodId":100,"recipeId":200,"recipeName":"测试料理","cookerName":"料理台",
              "extraIngredientIds":[],"beverageId":1,"eligibleCookerIds":[14,29]}}]
            """);
        return input;
    }

    /// <summary>构造本轮复现所用的等待回执，列明各动作均未提交，保留独立的步骤数组。</summary>
    private static JsonObject NoStart() => J.Object(("ok", false), ("prepared", false), ("servedBeverage", false),
        ("servedFood", false), ("completedOrder", false), ("steps", new JsonArray()),
        ("automation", J.Object(("outcome", "waiting"), ("stage", "cooking-start"), ("reasonCode", ""), ("retryAfterMs", 0), ("jobId", ""))));

    private static int Model(JsonObject command) => (int)J.Num(command["payload"]?["expectedCookerId"], -1);

    /// <summary>从公开调度诊断中提取仍被保护的物理槽，独立于订单状态中文案。</summary>
    private static IEnumerable<int> Reserved(AutomationCoordinator engine) => J.Objects(engine.SchedulingDiagnostics()["availableSlots"])
        .Where(slot => J.Bool(slot["reservedThisPeriod"])).Select(slot => (int)J.Num(slot["index"])).OrderBy(index => index);
}
