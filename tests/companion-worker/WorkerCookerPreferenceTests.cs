using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Application.Automation;
using MystiaStewardCompanion.Business.Domain.Support;
using MystiaStewardCompanion.Worker;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>用真实 Worker 的执行摘要驱动正式调度器。切换锅的可用性时复用完全相同的推荐，
/// 再检查发往游戏的实物型号和控制器，避免只验证引擎顺序或只验证虚构的自动化目标。</summary>
internal static class WorkerCookerPreferenceTests
{
    internal static async Task Run(WorkerProcessClient client, Action<bool, string> check)
    {
        var snapshot = Fixture.Snapshot();
        snapshot["runtimeLoaded"] = true;
        snapshot["nightBusinessAutomationAllowed"] = true;
        snapshot["automationCookingJobs"] = new JsonArray();
        var rare = snapshot["nightBusiness"]!["orders"]![0]!;
        rare["runtimeGuestId"] = 201;
        rare["foodTagId"] = 10;
        rare["beverageTagId"] = 20;
        var normal = snapshot["normalBusiness"]!["orders"]![0]!;
        normal["fund"] = 300;
        foreach (var table in new[] { normal, rare })
        {
            table["hasReorderOverride"] = false;
            table["nextQueuedFreeOrder"] = false;
            table["remainingOrderCount"] = 3;
            table["freeOrderCount"] = 0;
        }
        var runtime = snapshot["recommendationState"]!;
        runtime["nightCookingRules"] = JsonNode.Parse(@"
            {""status"":""ready"",""signature"":""native-reorder"",""activeTimedBuffIds"":[],""lockedRecipeIds"":[],""menuRecipeIds"":[101,102],
             ""sealedIngredientIds"":[],""sealedIngredientTagIds"":[],""extraCookTagIds"":[],""freeCook"":false,""ingredientCostMultiplier"":1,
             ""freeBeverage"":false,""beverageCostMultiplier"":1,""cookTimingAvailable"":true,""quickCook"":false,""cookTimeModifiers"":[],
             ""reorderAvailable"":true,""reorderModifiers"":[],""orderCycleRate"":1}
            ");
        var slots = runtime["placedCookers"]!.AsArray();
        // 故意给两个原生行为换上无关型号编号。第一个槽还有第二种锅类，
        // 可发现调度器是否错误地让“少占多功能锅”凌驾于玩家选择的效果之上。
        var preferred = slots[0]!.AsObject();
        var fallback = J.Obj(J.Clone(preferred));
        preferred["cookerId"] = 90301;
        preferred["nativeEffect"] = Effect("SuspiciousSeries", 1.1, .30);
        preferred["typeIds"] = new JsonArray(1, 2);
        preferred["typeNames"] = new JsonArray("煮锅", "烧烤架");
        preferred["name"] = "煮锅/烧烤架";
        fallback["cookerId"] = 90302;
        fallback["nativeEffect"] = Effect("DefaultSeries", 1, 0);
        fallback["controllerIndex"] = 1;
        fallback["controllerIdentity"] = "0x1001";
        fallback["gridPosition"]!["x"] = 1;
        slots.Add(fallback);
        runtime["placedCookerControllerCount"] = 2;
        runtime["placedCookerTypeIds"] = new JsonArray(1, 2);
        var catalog = Fixture.Catalog();
        foreach (var recipe in J.Objects(catalog["recipes"])) recipe["baseCookTime"] = 10;
        var preferences = JsonNode.Parse(@"
            {""filterMissingCookers"":true,""automationEnabled"":true,""autoNormalStartCooking"":true,""autoPrepStartCooking"":true,
             ""recommendationSortProfile"":{""preset"":""custom"",""objectives"":[{""key"":""cookTime"",""weight"":0},{""key"":""reorderChance"",""weight"":100,""direction"":""desc""}]}}
            ")!.AsObject();
        var components = Fixture.Components() with { CatalogJson = catalog.ToJsonString(), PreferencesJson = preferences.ToJsonString() };
        var data = RuntimeDataNormalizer.Build(catalog);
        var authority = JsonNode.Parse(@"{""sessionId"":""native-night"",""businessGeneration"":1,""authorityRevision"":1,""automationEpoch"":1,""leaseOwned"":true,""allowed"":true}")!;
        long version = 2000;
        var baseline = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        // 冴月麟送来的排头免单不占 freeOrderCount。仅改变这项逐桌事实，要让原来偏好续单的
        // 两桌各自重新挑锅。排头恢复普通订单后应该复现原来的摘要，随后再测试忙闲复用。
        foreach (var table in new[] { normal, rare }) table["nextQueuedFreeOrder"] = true;
        var forced = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        var forcedSummary = JsonNode.Parse(forced.SummaryJson.Span)!;
        var forcedNormal = BusinessQueries.BindNormalTargetRows(forcedSummary["normalExecutionTargets"], snapshot)[0]!["target"];
        var forcedRare = forcedSummary["recommendations"]![0]!["executionPlans"]![0];
        check(!forced.Reused && forced.ResultRevision > baseline.ResultRevision, "下一单变为排头免单后更新经营推荐");
        foreach (var target in new[] { forcedNormal, forcedRare })
            check(J.Numbers(target?["eligibleCookerIds"]).SequenceEqual(new[] { 90302d, 90301d })
                && J.NullableNumber(target?["reorderChanceContribution"]) == 0, "两类订单排头免费时续单边际为零并改选较快锅");
        foreach (var table in new[] { normal, rare }) table["nextQueuedFreeOrder"] = false;
        var restored = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        check(restored.SummaryJson.Span.SequenceEqual(baseline.SummaryJson.Span), "排头免单撤销后恢复原推荐顺序");
        baseline = restored;
        var lastPreferHigh = true;
        var lastRisky = false;
        foreach (var (idle, otherIdle, preferHigh, risky, expected) in new[] {
            (true, true, true, false, 90301), (false, true, true, false, 90302), (false, false, true, false, -1),
            (true, false, true, false, 90301), (true, true, false, false, 90302), (false, true, false, true, 90302),
            (true, true, true, true, 90301), (false, true, true, true, 90302), (false, false, true, true, -1) })
        {
            SetAvailable(preferred, idle);
            SetAvailable(fallback, otherIdle);
            // 型号和外置规则签名相同，只换实际行为。普通锅繁忙时应预约同档空闲核能锅，
            // 最终成品留待原生完工后核对；预约本身既不能伪造送达，也不能预扣重做次数。
            if (risky) fallback["nativeEffect"] = Effect("NuclearSeries", .5, 0);
            preferences["recommendationSortProfile"]!["objectives"]![1]!["direction"] = preferHigh ? "desc" : "asc";
            components = components with { PreferencesJson = preferences.ToJsonString() };
            var result = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
            if (preferHigh == lastPreferHigh && risky == lastRisky)
                check(result.Reused && result.DisplayJson.IsEmpty && result.ResultRevision == baseline.ResultRevision
                    && result.SummaryJson.Span.SequenceEqual(baseline.SummaryJson.Span), "同布局仅切忙闲：整场复用、零新增正文且执行摘要相同");
            else check(!result.Reused && result.ResultRevision > baseline.ResultRevision, "切换有效偏好或原生误产行为后重新计算推荐");
            lastPreferHigh = preferHigh;
            lastRisky = risky;
            baseline = result;
            var summary = JsonNode.Parse(result.SummaryJson.Span)!;
            var targets = BusinessQueries.BindNormalTargetRows(summary["normalExecutionTargets"], snapshot);
            foreach (var forRare in new[] { false, true })
            {
                // 冷启动调度器重放同一时刻，避免上一笔模拟提交占用下一组槽位或留下在途命令。
                var settings = J.Obj(J.Clone(preferences));
                settings["autoNormalOrderEnabled"] = !forRare;
                settings["autoRareOrderEnabled"] = forRare;
                var input = J.Object(("snapshot", snapshot), ("data", data), ("preferences", settings), ("authority", authority),
                    ("recommendations", J.Object(("isCurrent", true), ("recommendations", summary["recommendations"]))),
                    ("normalExecutionTargets", J.Object(("isCurrent", true), ("targets", targets))));
                var target = forRare ? summary["recommendations"]![0]!["executionPlans"]![0] : targets[0]!["target"];
                var ranked = preferHigh ? new[] { 90301d, 90302d } : new[] { 90302d, 90301d };
                check(J.Numbers(target?["eligibleCookerIds"]).SequenceEqual(ranked), "新编号按原生行为获得同档资格与续单优先序");
                var commands = new AutomationCoordinator().Advance(input, 1500);
                var cooking = J.Objects(commands["commands"]).Select(x => x["payload"]).SingleOrDefault(p => J.Bool(p?["autoStartCooking"]));
                check(expected < 0 ? cooking == null : J.Num(cooking?["expectedCookerId"], -1) == expected
                    && J.Num(cooking?["cookerControllerIndex"], -1) == (expected == 90301 ? 0 : 1),
                    $"真实推荐摘要预约到对应空闲实物：稀客={forRare}，首选空闲={idle}，备用空闲={otherIdle}，目标={expected}");
            }
        }
        // 同一份原生现场分别提供型号续单、锅类登记续单和煮锅加速。普客与稀客的推荐、
        // 实物预约，以及仅忙闲变化的复用必须在四个模块组合下分别成立。
        fallback["nativeEffect"] = Effect("DefaultSeries", 1, 0);
        preferences["recommendationSortProfile"]!["objectives"]![1]!["direction"] = "desc";
        var rules = runtime["nightCookingRules"]!.AsObject();
        rules["cookTimeModifiers"] = new JsonArray(J.Object(("cookerTypeId", 1), ("tagId", -100), ("multiplier", .1), ("conditional", false)));
        rules["reorderModifiers"] = new JsonArray(J.Object(("cookerTypeId", 2), ("tagId", -100), ("bonus", .2), ("conditional", false)));
        foreach (var (cookers, buffs, expected, chance, seconds) in new[] {
            (true, true, 90301, .4, 1.1), (true, false, 90301, .3, 11), (false, true, 90301, .2, 1), (false, false, 90302, 0, 0) })
        {
            preferences["cookerEffectsModuleEnabled"] = cookers;
            preferences["buffEffectsModuleEnabled"] = buffs;
            components = components with { PreferencesJson = preferences.ToJsonString() };
            SetAvailable(preferred, true);
            SetAvailable(fallback, true);
            var active = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
            check(!active.Reused, "模块组合切换后按新设置求解");
            var summary = JsonNode.Parse(active.SummaryJson.Span)!;
            var targets = BusinessQueries.BindNormalTargetRows(summary["normalExecutionTargets"], snapshot);
            foreach (var target in new[] { targets[0]!["target"], summary["recommendations"]![0]!["executionPlans"]![0] })
            {
                check(J.Numbers(target?["eligibleCookerIds"]).FirstOrDefault() == expected, $"模块组合选锅：厨具={cookers}，BUFF={buffs}");
                var contribution = J.NullableNumber(target?["reorderChanceContribution"]);
                var time = J.NullableNumber(target?["estimatedBaseCookSeconds"]);
                check(cookers || buffs ? Math.Abs((contribution ?? -1) - chance) < .00001 && Math.Abs((time ?? -1) - seconds) < .00001
                    : contribution == null && time == null, $"模块独立输出续单与耗时：厨具={cookers}，BUFF={buffs}");
            }
            if (cookers != buffs)
            {
                // 一个模块关闭时，其自身参数变化不得污染另一个模块；相同变化在对应模块开启时应使缓存失效。
                var current = cookers ? preferred["nativeEffect"]! : rules["reorderModifiers"]![0]!;
                var inactive = cookers ? rules["reorderModifiers"]![0]! : preferred["nativeEffect"]!;
                var currentField = cookers ? "baseReorderBonus" : "bonus";
                var inactiveField = cookers ? "bonus" : "baseReorderBonus";
                var oldCurrent = J.Num(current[currentField]);
                var oldInactive = J.Num(inactive[inactiveField]);
                inactive[inactiveField] = oldInactive + .01;
                rules["signature"] = $"single-{cookers}";
                var same = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
                check(same.Reused && same.ResultRevision == active.ResultRevision, "单开时忽略已关闭来源的参数变化");
                current[currentField] = oldCurrent + .01;
                var changed = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
                check(!changed.Reused, "单开时重新计算启用来源的参数变化");
                current[currentField] = oldCurrent;
                inactive[inactiveField] = oldInactive;
                active = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
            }
            SetAvailable(expected == 90301 ? preferred : fallback, false);
            var busy = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
            check(busy.Reused && busy.ResultRevision == active.ResultRevision && busy.SummaryJson.Span.SequenceEqual(active.SummaryJson.Span),
                "模块组合下切换首选锅忙闲仅触发预约");
            foreach (var forRare in new[] { false, true })
            {
                var settings = J.Obj(J.Clone(preferences));
                settings["autoNormalOrderEnabled"] = !forRare;
                settings["autoRareOrderEnabled"] = forRare;
                var input = J.Object(("snapshot", snapshot), ("data", data), ("preferences", settings), ("authority", authority),
                    ("recommendations", J.Object(("isCurrent", true), ("recommendations", summary["recommendations"]))),
                    ("normalExecutionTargets", J.Object(("isCurrent", true), ("targets", targets))));
                var commands = new AutomationCoordinator().Advance(input, 1500);
                var cooking = J.Objects(commands["commands"]).Select(c => c["payload"]).SingleOrDefault(p => J.Bool(p?["autoStartCooking"]));
                check(J.Num(cooking?["expectedCookerId"], -1) == (expected == 90301 ? 90302 : 90301),
                    $"模块组合的首选锅繁忙时预约另一台同档空闲实物：厨具={cookers}，BUFF={buffs}，稀客={forRare}");
            }
        }
        // 双关后，原生仍会发布变化的完整签名。纯收益变化应命中推荐缓存，
        // 但物理出品不稳定或制作资源约束改变时必须使同一缓存失效。
        rules["signature"] = "new-native-signature";
        rules["cookTimeModifiers"]![0]!["multiplier"] = .002;
        preferred["nativeEffect"]!["baseReorderBonus"] = .25;
        var ignored = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        check(ignored.Reused, "双关时两种已停用的收益变化不触发全场计算");
        fallback["nativeEffect"] = Effect("NuclearSeries", 1, 0);
        var unsafeCooker = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        var safeTarget = JsonNode.Parse(unsafeCooker.SummaryJson.Span)!["recommendations"]![0]!["executionPlans"]![0];
        check(!unsafeCooker.Reused && J.Numbers(safeTarget?["eligibleCookerIds"]).SequenceEqual(new[] { 90301d, 90302d }),
            "双关且同分时先选确定出品的锅，同时保留误产可回退的核能型号");
        rules["lockedRecipeIds"] = new JsonArray(101, 102);
        var locked = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", ++version);
        var lockedSummary = JsonNode.Parse(locked.SummaryJson.Span)!;
        check(!locked.Reused && J.Objects(lockedSummary["recommendations"]).All(row => J.Arr(row["executionPlans"]).Count == 0),
            "双关仍按原生封锁过滤可制作的配方");
    }

    /// <summary>按真实采集格式同步改变可用标志和状态枚举，构造只有调度状态不同的相邻帧。</summary>
    private static void SetAvailable(JsonObject cooker, bool available)
    {
        cooker["automationAvailable"] = available;
        cooker["automationAvailability"] = available ? "StrictIdle" : "Unavailable";
    }

    /// <summary>模拟主线程从原生资产读取的静态参数，无附加行为时按普通乘数和零增量填写。</summary>
    private static JsonObject Effect(string behavior, double time, double reorder) =>
        J.Object(("behavior", behavior), ("baseTimeMultiplier", time), ("baseReorderBonus", reorder),
            ("extraTimeMultiplier", 1), ("meatTimeMultiplier", 1), ("extraReorderBonus", 0), ("meatTagId", 0));
}
