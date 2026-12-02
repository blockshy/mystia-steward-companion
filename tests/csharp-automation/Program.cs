using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application.Automation;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

// 差分入口只接受离线测试数据；它不加载 Mod、Unity 或网络适配器。
if (args.Contains("--oracle", StringComparer.Ordinal))
{
    // Windows 控制台默认代码页可能不是 UTF-8，管道必须与 Node JSON 编码显式一致。
    Console.InputEncoding = System.Text.Encoding.UTF8;
    Console.OutputEncoding = new System.Text.UTF8Encoding(false);
    var results = new JsonArray();
    foreach (var item in J.Objects(JsonNode.Parse(Console.In.ReadToEnd())))
    {
        var candidate = J.Obj(J.Clone(item["state"]));
        var now = (long)J.Num(item["now"]);
        switch (J.Str(item["operation"]))
        {
            case "outcome":
                AutomationMachine.ApplyOutcome(candidate, J.Obj(item["response"]), J.Str(item["stage"]), now, J.Bool(item["stopOnError"]), (int)J.Num(item["maxRetries"]));
                break;
            case "retry": AutomationMachine.Retry(candidate, now); break;
            case "target": AutomationMachine.ReconcileTarget(candidate, J.Str(item["signature"]), (long)J.Num(item["revision"]), now); break;
            default: throw new InvalidOperationException("未定义的离线差分操作。");
        }
        results.Add(candidate);
    }
    Console.WriteLine(results.ToJsonString());
    return;
}

// 该测试入口不模拟 Unity 调用，只验证业务层对既有结构化命令结果的处理和命令生成边界。
var checks = 0;
void Check(bool condition, string label)
{
    checks++;
    if (!condition) throw new InvalidOperationException($"断言失败：{label}");
}
JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();
JsonObject Response(string outcome, string stage = "cooking-start", string reason = "", string code = "") =>
    J.Object(("ok", outcome is "progressed" or "completed"), ("automation", J.Object(("outcome", outcome), ("stage", stage), ("reasonCode", reason), ("retryAfterMs", 0), ("jobId", ""))),
        ("steps", code.Length == 0 ? new JsonArray() : J.Array(new[] { J.Object(("code", code), ("ok", true), ("skipped", false), ("message", code)) })));

// 同一阶段等待和中断不会清空历史失败；阶段变化才使用新阶段预算。
var state = AutomationMachine.Empty("normal", "N1|lifecycle:1", 100);
AutomationMachine.ApplyOutcome(state, Response("retryable-failure"), "ensure-cooking", 200, true, 3);
AutomationMachine.ApplyOutcome(state, Response("waiting"), "ensure-cooking", 300, true, 3);
Check(J.Num(state["retryCount"]) == 1, "waiting 保留失败计数");
AutomationMachine.ApplyOutcome(state, Response("interrupted"), "ensure-cooking", 400, true, 3);
Check(J.Num(state["retryCount"]) == 1, "interrupted 保留失败计数");
AutomationMachine.ApplyOutcome(state, Response("retryable-failure", "beverage"), "ensure-cooking", 500, true, 3);
Check(J.Num(state["retryCount"]) == 1 && J.Str(state["retryStage"]) == "ensure-beverage", "运行时阶段优先且分阶段预算独立");
AutomationMachine.ApplyOutcome(state, Response("retryable-failure", "beverage"), "ensure-beverage", 600, true, 2);
Check(J.Bool(state["paused"]), "达到重试上限暂停");
Check(AutomationMachine.Retry(state, 700) && !J.Bool(state["paused"]), "显式普通重试恢复");
AutomationMachine.ApplyOutcome(state, Response("blocked", "cooking-delivery", "cooking-delivery-commit-uncertain"), "ensure-cooking", 800, true, 3);
Check(J.Bool(state["manualResolutionRequired"]) && J.Bool(state["prepared"]), "不确定提交建立人工屏障并保留锅次事实");
Check(!AutomationMachine.Retry(state, 900), "普通重试不能解除人工屏障");
AutomationMachine.RetireDisabledFailure(state, false, false, false, false, new JsonObject(), 1000);
Check(J.Bool(state["manualResolutionRequired"]) && J.Bool(state["paused"]), "关闭阶段不会清除人工屏障");
state["rollbackCount"] = 3;
AutomationMachine.ReconcileTarget(state, "old", 1, 1000);
AutomationMachine.ReconcileTarget(state, "new", 2, 1100);
Check(J.Num(state["rollbackCount"]) == 0 && J.Bool(state["paused"]), "目标轮换重开预算但保留人工屏障");

// 输入夹具使用完整控制器身份和明确经营轮次，不启动真实游戏或依赖真实时间。
JsonObject Input() => Parse("""
{
 "authority":{"sessionId":"game-1","businessGeneration":1,"authorityRevision":1,"automationEpoch":1,"leaseOwned":true,"allowed":true},
 "preferences":{"automationEnabled":true,"autoNormalOrderEnabled":true,"autoRareOrderEnabled":false,"autoNormalTakeBeverage":false,"autoNormalStartCooking":true,"autoNormalDeliverFood":false,"autoNormalCompleteOrder":false,"autoNormalStopOnError":true,"autoNormalConcurrency":2,"autoRareConcurrency":2,"autoMaxStepRetries":3,"autoMaxRollbacks":2},
 "snapshot":{"runtimeLoaded":true,"nightBusinessGeneration":1,"nightBusinessAutomationAllowed":true,"automationEvents":[],"automationCookingJobs":[],"specialBusiness":null,
  "normalBusiness":{"orders":[{"traceId":"N1","orderKey":"N1","orderLifecycleSequence":1,"deskCode":0,"guestName":"普客","foodId":100,"beverageId":1,"foodName":"测试料理","beverageName":"测试酒水","hasServedFood":false,"hasServedBeverage":false,"hasEvaluated":false,"readyToEvaluate":false,"canAutomate":true}]},
  "nightBusiness":{"orders":[]},
  "recommendationState":{"availableIngredientIds":[1,2,3],"ownedIngredientQty":{"1":10,"2":10,"3":10},"placedCookerSnapshotComplete":true,"placedCookerControllerCount":2,"placedCookerEmptyControllerCount":0,"placedCookerLockedControllerCount":0,"placedCookerReadFailureCount":0,"placedCookerTypeIds":[1,2],"placedCookers":[
    {"controllerIndex":0,"controllerIdentity":"0x10","gridPosition":{"x":0,"y":0,"z":0},"typeIds":[1,2],"automationAvailable":true,"couldOpen":true,"challengeLocked":false},
    {"controllerIndex":1,"controllerIdentity":"0x20","gridPosition":{"x":1,"y":0,"z":0},"typeIds":[1],"automationAvailable":true,"couldOpen":true,"challengeLocked":false}]}},
 "data":{"recipes":[{"id":100,"recipeId":200,"name":"测试料理","cooker":"煮锅","ingredientIds":[1]},{"id":101,"recipeId":201,"name":"替换料理","cooker":"煮锅","ingredientIds":[2]}],"ingredients":[{"id":1,"name":"基础食材"},{"id":2,"name":"替换食材"},{"id":3,"name":"追加食材"}],"beverages":[{"id":1,"name":"测试酒水"}]},
 "favorites":{"recipes":[],"beverages":[]},"recommendations":{"isCurrent":true,"pending":false,"error":null,"recommendations":[]},
 "normalExecutionTargets":{"isCurrent":true,"pending":false,"error":null,"targets":[]}
}
""");
var engine = new AutomationCoordinator();
var input = Input();
var batch = engine.Advance(input, 1500);
var command = J.Objects(batch["commands"]).Single();
Check(J.Num(J.Obj(command["payload"])["cookerControllerIndex"]) == 1, "优先预约能力较少的物理控制器");
Check(J.Str(command["action"]) == "complete-normal", "普客使用规范组合动作");
var requestId = (long)J.Num(command["requestId"]);
Check(J.Arr(engine.Advance(input, 3000)["commands"]).Count == 0, "同一订单未返回期间不重复发送");
engine.Abandon(requestId);
var resubmitted = J.Objects(engine.Advance(input, 3001)["commands"]).Single();
Check(J.Num(resubmitted["requestId"]) != requestId && J.Num(J.Obj(J.Obj(engine.Snapshot()["states"])["normal:N1|lifecycle:1"])["retryCount"]) == 0,
    "未进入适配器的命令放弃后可重新准入且不消耗失败预算");
requestId = (long)J.Num(resubmitted["requestId"]);
J.Obj(input["authority"])["authorityRevision"] = 2;
engine.Advance(input, 3100);
engine.Complete(requestId, Response("progressed", "cooking-start", "", "cooking-started"), 3200);
Check(!J.Bool(J.Obj(J.Obj(engine.Snapshot()["states"])["normal:N1|lifecycle:1"])["prepared"]), "旧配置响应不得修改新作用域");

// 两个订单必须获得不同物理控制器；相同原生身份的重复行使整轮停止。
input = Input();
var order2 = J.Obj(J.Clone(J.Obj(input["snapshot"])["normalBusiness"]!["orders"]![0]));
order2["traceId"] = "N2"; order2["orderKey"] = "N2"; order2["orderLifecycleSequence"] = 2;
J.Arr(J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"]).Add(order2);
engine = new AutomationCoordinator();
batch = engine.Advance(input, 1500);
Check(J.Objects(batch["commands"]).Select(x => J.Num(J.Obj(x["payload"])["cookerControllerIndex"])).Distinct().Count() == 2, "并发订单不得复用同一物理槽位");
input = Input();
J.Arr(J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"]).Add(J.Clone(J.Arr(J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"])[0]));
engine = new AutomationCoordinator();
Check(J.Arr(engine.Advance(input, 1500)["commands"]).Count == 0, "重复精确订单身份拒绝准入");

// 在途命令与新运行时阻塞事件交错，迟到成功不能抹掉人工屏障；精确 ACK 才能解除。
input = Input(); engine = new AutomationCoordinator();
command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
var barrier = Parse("""{"sequence":7,"targetKind":"normal","traceId":"N1","orderKey":"N1","orderLifecycleSequence":1,"terminal":true,"outcome":"blocked","code":"cooking-delivery-commit-uncertain","reasonCode":"cooking-delivery-commit-uncertain","orderRuntimeKind":"Normal","orderId":"0x100","orderControllerId":"0x200","message":"待确认"}""");
J.Arr(J.Obj(input["snapshot"])["automationEvents"]).Add(barrier);
engine.Advance(input, 1600);
engine.Complete((long)J.Num(command["requestId"]), Response("progressed", "cooking-start", "", "cooking-started"), 1700);
var pendingState = J.Obj(J.Obj(engine.Snapshot()["states"])["normal:N1|lifecycle:1"]);
Check(J.Bool(pendingState["manualResolutionRequired"]) && J.Num(pendingState["lastRuntimeEventSequence"]) == 7, "迟到成功不能覆盖更高序号屏障");
var ack = engine.BeginAcknowledge(7, 1800);
Check(J.Bool(ack["ok"]), "当前屏障可以发起精确确认");
engine.CompleteAck((long)J.Num(J.Obj(ack["command"])["requestId"]), Parse("""{"ok":true,"sequence":7,"acknowledgedCount":2,"acknowledgedSequences":[7,7]}"""), 1900);
Check(J.Bool(J.Obj(J.Obj(engine.Snapshot()["states"])["normal:N1|lifecycle:1"])["manualResolutionRequired"]), "重复 ACK 序号集合被拒绝");
ack = engine.BeginAcknowledge(7, 2000);
engine.CompleteAck((long)J.Num(J.Obj(ack["command"])["requestId"]), Parse("""{"ok":true,"sequence":7,"acknowledgedCount":1,"acknowledgedSequences":[7]}"""), 2100);
Check(!J.Bool(J.Obj(J.Obj(engine.Snapshot()["states"])["normal:N1|lifecycle:1"])["manualResolutionRequired"]), "有效精确 ACK 清除人工屏障");

// 无完整厨具证据时可以显示状态，但不产生开锅请求。
input = Input(); J.Obj(J.Obj(input["snapshot"])["recommendationState"])["placedCookerSnapshotComplete"] = false;
engine = new AutomationCoordinator();
Check(J.Arr(engine.Advance(input, 1500)["commands"]).Count == 0, "不完整厨具快照不能开锅");
input = Input(); J.Obj(input["authority"])["leaseOwned"] = false;
engine = new AutomationCoordinator();
Check(J.Arr(engine.Advance(input, 1500)["commands"]).Count == 0, "断线无租约时不生成命令");
engine.Stop(); J.Obj(input["authority"])["leaseOwned"] = true;
Check(J.Arr(engine.Advance(input, 1600)["commands"]).Count == 0, "停止后的宿主不会恢复调度");

// 稀客固定使用 executionPlans[0]，不会因为界面行顺序不同而另选候选。
JsonObject RareInput()
{
    var result = Input();
    var preferences = J.Obj(result["preferences"]);
    preferences["autoNormalOrderEnabled"] = false;
    preferences["autoRareOrderEnabled"] = true;
    preferences["autoPrepStartCooking"] = true;
    preferences["autoPrepTakeBeverage"] = true;
    preferences["autoPrepCompleteOrder"] = true;
    preferences["autoPrepCollectCooking"] = true;
    var order = Parse("""{"traceId":"R1","orderLifecycleSequence":5,"deskCode":0,"guestId":10,"runtimeGuestId":12,"guestName":"稀客","foodTagId":1,"foodTag":"甜","beverageTagId":2,"beverageTag":"低酒精","automationAllowed":true,"hasServedFood":false,"hasServedBeverage":false}""");
    J.Obj(J.Obj(result["snapshot"])["nightBusiness"])["orders"] = J.Array(new[] { order });
    var item = J.Object(("order", order), ("customer", J.Object(("id", 10))),
        ("executionPlans", Parse("""{"plans":[{"food":{"recipe":{"id":100,"recipeId":200,"name":"主方案料理","cooker":"煮锅"},"extraIngredients":[{"id":3}],"activeTags":["甜"],"meetsRequiredFood":true},"beverage":{"beverage":{"id":1,"name":"主方案酒水"}}}]}""")["plans"]));
    J.Obj(result["recommendations"])["recommendations"] = J.Array(new[] { item });
    return result;
}
input = RareInput(); engine = new AutomationCoordinator();
command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
Check(J.Str(command["action"]) == "prepare-rare" && J.Num(J.Obj(command["payload"])["recipeId"]) == 200, "稀客锁定唯一主方案");
var delivered = Response("progressed", "beverage", "", "beverage-delivered");
engine.Complete((long)J.Num(command["requestId"]), delivered, 1600);
var followup = J.Objects(engine.Advance(input, 1601)["commands"]).Single();
Check(J.Str(followup["action"]) == "complete-rare" && !J.Bool(J.Obj(followup["payload"])["autoStartCooking"]), "送酒后立即完成续接不重复开锅");
engine.Complete((long)J.Num(followup["requestId"]), Response("waiting", "order"), 1650);
J.Obj(input["recommendations"])["isCurrent"] = false;
Check(J.Arr(engine.Advance(input, 3100)["commands"]).Count == 0, "过期推荐不能生成新的稀客动作");
input = RareInput(); J.Obj(input["preferences"])["autoPrepRecipeFavoritesOnly"] = true;
engine = new AutomationCoordinator();
Check(J.Arr(engine.Advance(input, 1500)["commands"]).Count == 1, "旧收藏限定不应阻止合法稀客主方案");
input = RareInput();
var strictSnapshot = J.Obj(input["snapshot"]);
strictSnapshot["specialBusiness"] = Parse("""{"active":true,"challengeTypeAvailable":true,"challengeType":"Story_WackyCookingCompetition","phase":"phase1","foodTargetTags":["甜"],"targetTagTimeProgress":0.1}""");
engine = new AutomationCoordinator();
command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
Check(!J.Bool(J.Obj(command["payload"])["autoStartCooking"]) && J.Bool(J.Obj(command["payload"])["autoTakeBeverage"]), "特殊目标倒计时阻止开锅但保留合法酒水步骤");

// 已准入锅次在推荐暂时失败时仍保持控制状态，不能清空后重开一锅。
input = Input(); engine = new AutomationCoordinator();
command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
var cookingResponse = Response("progressed", "cooking-start", "", "cooking-started");
J.Obj(cookingResponse["automation"])["jobId"] = "job-1";
engine.Complete((long)J.Num(command["requestId"]), cookingResponse, 1600);
J.Obj(input["snapshot"])["automationCookingJobs"] = Parse("""{"jobs":[{"targetKind":"normal","jobId":"job-1","traceId":"N1","orderLifecycleSequence":1,"state":"cooking","controlState":"suspended-authority","controlMessage":"租约暂停"}]}""")["jobs"] is JsonNode jobsNode ? J.Clone(jobsNode) : null;
J.Obj(input["normalExecutionTargets"])["isCurrent"] = false;
batch = engine.Advance(input, 2400);
Check(J.Arr(batch["commands"]).Count == 0 && J.Bool(J.Obj(J.Obj(batch["states"])["normal:N1|lifecycle:1"])["prepared"]), "已准入锅次保留且不重复开锅");
J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"] = new JsonArray();
J.Obj(input["preferences"])["autoNormalDeliverFood"] = true;
J.Obj(input["preferences"])["autoNormalCompleteOrder"] = true;
batch = engine.Advance(input, 4000);
Check(J.Arr(batch["commands"]).Count == 0 && J.Obj(batch["states"]).Count == 1, "消失订单的锅次仅保留诊断，不从旧订单快照继续发动作");
Check(!engine.AcknowledgeResult(999, Parse("""{"ok":true,"sequence":999,"acknowledgedCount":2,"acknowledgedSequences":[999,999]}"""), 4100),
    "没有本地订单的孤立屏障回执仍拒绝重复序号集合");

// 媒体投影必须与真实订单身份及已锁定方案同源；数字相同的普客/稀客目录不是同一命名空间。
input = Input();
var mediaOrder = J.Objects(J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"]).Single();
mediaOrder["guestId"] = 7;
mediaOrder["guestImageKind"] = "rare-guest";
mediaOrder["guestImageId"] = 27;
mediaOrder["guestName"] = "合成复制稀客";
engine = new AutomationCoordinator();
batch = engine.Advance(input, 1500);
var diagnostic = J.Objects(batch["normalDiagnostics"]).Single();
Check(J.Str(diagnostic["kind"]) == "normal" && J.Str(diagnostic["guestImageKind"]) == "rare-guest"
    && J.Num(diagnostic["guestImageId"]) == 27 && J.Num(diagnostic["guestId"]) == 7,
    "普通订单形态与复制稀客媒体身份独立，原命令身份未被替换");
Check(J.Str(diagnostic["title"]).Contains(J.Str(mediaOrder["guestName"]))
    && !J.Str(diagnostic["title"]).Contains(J.Str(mediaOrder["foodName"])),
    "复制稀客的自动化标题与客人头像一致，料理名称只在目标区域展示");
Check(J.Str(diagnostic["targetSource"]) == "ordered-recipe" && J.Num(diagnostic["foodId"]) == 100
    && J.Num(diagnostic["recipeId"]) == 200 && J.Str(diagnostic["recipeName"]) == "测试料理",
    "普通点单只能显示唯一原料理配方，不能标为已锁定特殊方案");
Check(diagnostic["extraIngredientIds"] is JsonArray { Count: 0 }
    && J.Num(diagnostic["beverageId"]) == 1 && J.Str(diagnostic["beverageName"]) == "测试酒水",
    "原料理明确无额外加料，酒水图片与名称同源");
Check(J.Num(J.Objects(J.Obj(batch["resourceOverview"])["cookers"]).Single()["cookerType"]) == 1,
    "资源行输出已验证厨具类型，不由前端文字猜图");
Check(J.Str(J.Objects(batch["commands"]).Single()["action"]) == "complete-normal",
    "媒体身份不能将普通订单改派到稀客执行通道");

// 同一个合法 JSON 整数可能来自解析器或领域的 double 值；都应得到相同 Int32 展示身份。
mediaOrder["foodId"] = 100d;
var mediaRecipe = J.Objects(J.Obj(input["data"])["recipes"]).Single(item => J.Num(item["id"]) == 100);
mediaRecipe["id"] = 100d;
mediaRecipe["recipeId"] = 200d;
engine = new AutomationCoordinator();
diagnostic = J.Objects(engine.Advance(input, 1500)["normalDiagnostics"]).Single();
Check(J.Num(diagnostic["foodId"]) == 100 && J.Num(diagnostic["recipeId"]) == 200,
    "合法整数型 double 不丢失媒体身份");
mediaOrder.Remove("guestImageKind");
mediaOrder.Remove("guestImageId");
J.Arr(J.Obj(input["data"])["recipes"]).Add(J.Clone(mediaRecipe));
engine = new AutomationCoordinator();
diagnostic = J.Objects(engine.Advance(input, 1500)["normalDiagnostics"]).Single();
Check(diagnostic["guestImageId"] == null && J.Str(diagnostic["guestImageKind"]).Length == 0,
    "旧普通订单仅有裸 guestId 时不猜客群图");
Check(diagnostic["foodId"] == null && diagnostic["recipeId"] == null && diagnostic["extraIngredientIds"] == null
    && J.Str(diagnostic["targetSource"]).Length == 0, "重复目录配方不取首项冒充唯一方案");

input = RareInput();
engine = new AutomationCoordinator();
diagnostic = J.Objects(engine.Advance(input, 1500)["rareDiagnostics"]).Single();
Check(J.Str(diagnostic["targetSource"]) == "locked" && J.Str(diagnostic["guestImageKind"]) == "rare-guest"
    && J.Num(diagnostic["guestImageId"]) == 10, "稀客诊断使用规范客人ID与真实锁定来源");
Check(J.Num(diagnostic["foodId"]) == 100 && J.Num(diagnostic["recipeId"]) == 200
    && J.Str(diagnostic["recipeName"]) == "主方案料理" && J.Str(diagnostic["cookerName"]) == "煮锅"
    && J.Numbers(diagnostic["extraIngredientIds"]).SequenceEqual(new[] { 3d }), "锁定料理/加料/厨具字段均来自同一主方案");
Check(J.Num(diagnostic["beverageId"]) == 1 && J.Str(diagnostic["beverageName"]) == "主方案酒水",
    "稀客锁定酒水ID与名称不混入原订单");
J.Arr(diagnostic["extraIngredientIds"]).Add(99);
Check(J.Numbers(J.Objects(engine.Snapshot()["rareDiagnostics"]).Single()["extraIngredientIds"]).SequenceEqual(new[] { 3d }),
    "诊断返回值的加料修改不能污染编排器锁定状态");

// 特殊经营允许替换原点料理和酒水，必须同时保留原始身份并准确注明锁定目标。
input = Input();
J.Obj(input["snapshot"])["specialBusiness"] = Parse("""{"active":true,"challengeTypeAvailable":true,"challengeType":"Story_WackyCookingCompetition","phase":"phase1","foodTargetTags":[]}""");
mediaOrder = J.Objects(J.Obj(J.Obj(input["snapshot"])["normalBusiness"])["orders"]).Single();
mediaOrder["specialBusinessRole"] = "wacky-target-order";
J.Obj(input["normalExecutionTargets"])["targets"] = Parse("""{"items":[{"orderKey":"N1|lifecycle:1","message":"","target":{"matchFoodId":100,"matchBeverageId":1,"foodId":101,"recipeId":201,"recipeName":"替换料理","cookerName":"煮锅","extraIngredientIds":[3,3],"beverageId":2,"beverageName":"替换酒水"}}]}""")["items"] is { } replacementTargets ? J.Clone(replacementTargets) : null;
engine = new AutomationCoordinator();
diagnostic = J.Objects(engine.Advance(input, 1500)["normalDiagnostics"]).Single();
Check(J.Str(diagnostic["targetSource"]) == "locked" && J.Num(diagnostic["foodId"]) == 101
    && J.Num(diagnostic["recipeId"]) == 201 && J.Str(diagnostic["recipeName"]) == "替换料理"
    && J.Numbers(diagnostic["extraIngredientIds"]).SequenceEqual(new[] { 3d, 3d }), "特殊目标显示锁定料理并保留重复加料");
Check(J.Num(diagnostic["beverageId"]) == 2 && J.Str(diagnostic["beverageName"]) == "替换酒水"
    && J.Num(diagnostic["originalFoodId"]) == 100 && J.Num(diagnostic["originalBeverageId"]) == 1
    && J.Str(diagnostic["originalBeverageName"]) == "测试酒水", "替换目标与原点单的图文身份不交叉混配");
J.Obj(input["normalExecutionTargets"])["targets"] = new JsonArray();
engine = new AutomationCoordinator();
diagnostic = J.Objects(engine.Advance(input, 1500)["normalDiagnostics"]).Single();
Check(diagnostic["foodId"] == null && diagnostic["recipeId"] == null && diagnostic["extraIngredientIds"] == null
    && J.Str(diagnostic["targetSource"]).Length == 0, "特殊目标未锁定时不回退原料理冒充执行方案");
// 同一生产编排器的公开复制入口与宿主冻结组件入口必须保持完整语义一致，并独立计量命中分配。
AutomationInputViewTests.Run(Check, Input, RareInput);
AutomationIngredientAdmissionTests.Run(Check, Input, RareInput);
// 通过正式调度入口检验同类两台实物：单功能空闲仍须满足评价许可，唯一合格锅忙时等待，
// 即使先送酒，也不能顺手改用低评价锅。许可型号、坐标及规则签名必须一起到达游戏请求。
foreach (var rare in new[] { false, true })
{
    foreach (var (idle, free, multiplier, quantity, shouldCook) in new[]
    {
        (true, false, 1, 2, true), (false, false, 1, 2, false),
        (true, false, 3, 2, false), (true, true, 3, 0, true),
    })
    {
        var fixture = rare ? RareInput() : Input();
        var runtime = J.Obj(fixture["snapshot"]!["recommendationState"]);
        runtime["nightCookingRules"] = J.Object(("status", "ready"), ("signature", "phase-test"), ("menuRecipeIds", new JsonArray(200)),
            ("freeCook", free), ("ingredientCostMultiplier", multiplier));
        runtime["ownedIngredientQty"]!["1"] = quantity;
        var physical = J.Objects(runtime["placedCookers"]).ToArray();
        physical[0]["cookerId"] = 5001; physical[0]["automationAvailable"] = idle;
        physical[1]["cookerId"] = 0;
        if (rare)
            fixture["recommendations"]!["recommendations"]![0]!["executionPlans"]![0]!["eligibleCookerIds"] = new JsonArray(5001);
        else
            fixture["normalExecutionTargets"]!["targets"] = JsonNode.Parse("""
                [{"orderKey":"N1|lifecycle:1","message":"","target":{"matchFoodId":100,"matchBeverageId":1,"foodId":100,"recipeId":200,"recipeName":"测试料理","cookerName":"煮锅","extraIngredientIds":[],"beverageId":1,"eligibleCookerIds":[5001]}}]
                """);
        var payloads = J.Objects(new AutomationCoordinator().Advance(fixture, 1500)["commands"]).Select(command => J.Obj(command["payload"]));
        var cookingPayload = payloads.SingleOrDefault(payload => J.Bool(payload["autoStartCooking"]));
        Check((cookingPayload != null) == shouldCook, $"型号及消耗门槛：稀客{rare}，空闲{idle}，免费{free}，倍率{multiplier}");
        if (cookingPayload != null)
            Check(J.Num(cookingPayload["expectedCookerId"], -1) == 5001 && J.Num(cookingPayload["cookerControllerIndex"], -1) == 0
                && J.Str(cookingPayload["expectedNightCookingRuleSignature"]) == "phase-test", "合格实物和当前规则一起绑定");
    }
}
// 原单厨房被封印时，单独的送酒资格仍按真实倍率判断。保留菜款等待，不能趁送酒开锅。
foreach (var bottles in new[] { 1, 2 })
{
    var fixture = Input();
    fixture["preferences"]!["autoNormalTakeBeverage"] = true;
    fixture["preferences"]!["autoNormalCompleteOrder"] = true;
    fixture["snapshot"]!["recommendationState"]!["nightCookingRules"] = J.Object(("status", "ready"), ("signature", "sealed"),
        ("ingredientCostMultiplier", 1), ("beverageCostMultiplier", 2));
    fixture["snapshot"]!["recommendationState"]!["ownedBeverageQty"] = J.Object(("1", bottles));
    fixture["normalExecutionTargets"]!["targets"] = J.Array(new[] { J.Object(("orderKey", "N1|lifecycle:1"), ("message", "原料被封印")) });
    var sent = J.Objects(new AutomationCoordinator().Advance(fixture, 1500)["commands"]).SingleOrDefault();
    Check(bottles == 1 ? sent == null : sent != null && J.Bool(sent["payload"]?["autoTakeBeverage"])
        && !J.Bool(sent["payload"]?["autoStartCooking"]), "封料订单按当前酒水倍耗独立送酒");
}
RareIngredientFallbackTests.Run(Check, RareInput);
// 已送酒再开锅时，本桌实物决定评价。库存为零仍可开锅，但新建议若引用另一杯就必须等。
foreach (var actualId in new int?[] { 1, 2, null })
{
    var fixture = RareInput();
    var order = fixture["snapshot"]!["nightBusiness"]!["orders"]![0]!;
    order["hasServedBeverage"] = true;
    order["servedBeverageId"] = actualId;
    var row = fixture["recommendations"]!["recommendations"]![0]!;
    row["order"] = J.Clone(order);
    row["executionPlans"]![0]!["eligibleCookerIds"] = new JsonArray(5);
    var runtime = fixture["snapshot"]!["recommendationState"]!;
    runtime["nightCookingRules"] = J.Object(("status", "ready"), ("signature", "drink-bound"), ("ingredientCostMultiplier", 1));
    runtime["ownedBeverageQty"] = J.Object(("1", 0));
    runtime["placedCookers"]![1]!["cookerId"] = 5;
    var commandForTable = J.Objects(new AutomationCoordinator().Advance(fixture, 1500)["commands"]).SingleOrDefault();
    Check(actualId == 1 ? commandForTable != null && J.Bool(commandForTable["payload"]?["autoStartCooking"])
        && !J.Bool(commandForTable["payload"]?["autoTakeBeverage"]) && J.Num(commandForTable["payload"]?["expectedServedBeverageId"]) == 1
        : commandForTable == null, "按桌上酒水而非背包剩余量签发开锅许可");
}
AutomationRecoveryBudgetTests.Run(Check, Input, RareInput);
AutomationAvailabilityMessageTests.Run(Check, Input);
AutomationResetSafetyTests.Run(Check, Input);
RareParticipationTests.Run(Check, RareInput);
RareParticipationAdmissionWaitTests.Run(Check, RareInput);
AutomationDarkCuisineTests.Run(Check, RareInput);
AutomationBlockedRecommendationTests.Run(Check, RareInput);
BeverageYieldTests.Run(Check, Input, RareInput);
CookerReservationRetryTests.Run(Check, RareInput);
Console.WriteLine($"PASS csharp-automation: {checks} assertions (pure managed; no game execution).");
