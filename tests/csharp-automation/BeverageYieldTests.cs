using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application.Automation;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 用生产协调器验证送酒事务后的分帧：既不把送酒误认为开锅，也不凭旧输入立即续接；
/// 下一份完整采集确认送达后取消普通节流，所有推荐、库存与权限门禁继续生效。
/// </summary>
internal static class BeverageYieldTests
{
    internal static void Run(Action<bool, string> check, Func<JsonObject> normalInput, Func<JsonObject> rareInput)
    {
        foreach (var rare in new[] { false, true })
        {
            JsonObject Input()
            {
                var input = rare ? rareInput() : normalInput();
                var preferences = J.Obj(input["preferences"]);
                preferences[rare ? "autoPrepTakeBeverage" : "autoNormalTakeBeverage"] = true;
                preferences[rare ? "autoPrepCompleteOrder" : "autoNormalCompleteOrder"] = true;
                J.Obj(input["snapshot"]?[rare ? "nightBusiness" : "normalBusiness"])["ordersReadComplete"] = true;
                return input;
            }
            JsonObject Order(JsonObject input) => J.Objects(input["snapshot"]?[rare ? "nightBusiness" : "normalBusiness"]?["orders"]).Single();
            void MarkBeverage(JsonObject input)
            {
                Order(input)["hasServedBeverage"] = true;
                if (rare) J.Objects(input["recommendations"]?["recommendations"]).Single()["order"] = J.Clone(Order(input));
            }
            foreach (var mode in new[] { "normal", "inventory", "permission", "retired", "incomplete", "stale-recommendation", "facts-pending" })
            {
                var input = Input();
                var engine = new AutomationCoordinator();
                var command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
                check(J.Bool(command["payload"]?["autoTakeBeverage"]) && J.Bool(command["payload"]?["autoStartCooking"]), "让帧夹具包含完整送酒和开锅请求");
                var response = Response();
                engine.Complete((long)J.Num(command["requestId"]), response, 1510);
                // states 是以精确键索引的对象；不按客人名称找测试对象。
                var state = J.Obj(J.Obj(engine.Snapshot()["states"])[J.Str(command["stateKey"])]);
                check(J.Bool(state["beverageHandled"]) && !J.Bool(state["prepared"]) && !J.Bool(state["completed"]), "送酒回执不伪造开锅或整单完成");
                check(J.Arr(engine.Advance(input, 1511)["commands"]).Count == 0, "旧快照不能接续旧请求");
                check(J.Arr(engine.Advance(input, 1512)["commands"]).Count == 0, "重复旧快照不能形成忙循环");
                MarkBeverage(input);
                if (mode == "facts-pending") J.Obj(input["snapshot"])["orderActionFactsReady"] = false;
                if (mode == "inventory") J.Obj(input["snapshot"]?["recommendationState"])["ownedIngredientQty"] = J.Object(("1", 0), ("2", 0), ("3", 0));
                if (mode == "permission") J.Obj(input["authority"])["leaseOwned"] = false;
                if (mode == "retired") J.Obj(input["snapshot"]?[rare ? "nightBusiness" : "normalBusiness"])["orders"] = new JsonArray();
                if (mode == "incomplete") J.Obj(input["snapshot"]?[rare ? "nightBusiness" : "normalBusiness"])["ordersReadComplete"] = false;
                if (mode == "stale-recommendation" && rare) J.Obj(input["recommendations"])["isCurrent"] = false;
                var commands = J.Objects(engine.Advance(input, 1520)["commands"]).ToArray();
                if (mode == "normal" || mode == "stale-recommendation" && !rare)
                {
                    check(commands.Length == 1, "新送达事实立即允许重新规划，不再多等800/1500毫秒");
                    check(J.Num(commands[0]["requestId"]) != J.Num(command["requestId"])
                        && J.Bool(commands[0]["payload"]?["autoStartCooking"]) && !J.Bool(commands[0]["payload"]?["autoTakeBeverage"]),
                        "重新规划生成新请求且不重复送酒");
                    check(J.Arr(engine.Advance(input, 1521)["commands"]).Count == 0, "续帧仍只有一笔在途开锅请求");
                }
                else check(commands.Length == 0, "让帧不得绕过现帧门禁：" + mode);
                if (mode == "facts-pending")
                {
                    // 真实采集失败期间只阻止新命令，不撤销已确认的送酒事实或清空整个编排会话。
                    var waitingState = J.Obj(J.Obj(engine.Snapshot()["states"])[J.Str(command["stateKey"])]);
                    check(J.Bool(waitingState["beverageHandled"]) && !J.Bool(waitingState["completed"]),
                        "事实等待保留已提交动作与订单状态");
                    J.Obj(input["snapshot"])["orderActionFactsReady"] = true;
                    var resumed = J.Objects(engine.Advance(input, 1530)["commands"]).ToArray();
                    check(resumed.Length == 1 && !J.Bool(resumed[0]["payload"]?["autoTakeBeverage"])
                        && J.Bool(resumed[0]["payload"]?["autoStartCooking"]),
                        "事实真实恢复后只接续一次开锅，不重复送酒或等待稳定缓存期限");
                }
            }
            // 未确认送酒、错误回执和过期作用域不应开启快速续接。
            foreach (var invalid in new[] { "skipped", "not-served", "started", "failed", "scope" })
            {
                var input = Input(); var engine = new AutomationCoordinator();
                var command = J.Objects(engine.Advance(input, 1500)["commands"]).Single();
                var response = Response();
                if (invalid == "skipped") J.Obj(J.Arr(response["steps"])[0])["skipped"] = true;
                if (invalid == "not-served") response["servedBeverage"] = false;
                if (invalid == "started") { response["prepared"] = true; J.Obj(response["automation"])["jobId"] = "existing-job"; }
                if (invalid == "failed") { response["ok"] = false; J.Obj(response["automation"])["outcome"] = "blocked"; }
                if (invalid == "scope") { J.Obj(input["authority"])["authorityRevision"] = 2; engine.Advance(input, 1505); }
                engine.Complete((long)J.Num(command["requestId"]), response, 1510);
                // 普通响应保留原流程；这里只确保其不能冒用本功能释放800ms节流和旧锅位。
                if (!rare) check(J.Arr(engine.Advance(input, 1520)["commands"]).Count == 0, "异常回执不得获得快速重规划：" + invalid);
            }
        }
    }

    private static JsonObject Response() => J.Object(("ok", true), ("prepared", false), ("servedBeverage", true),
        ("servedFood", false), ("completedOrder", false),
        ("automation", J.Object(("outcome", "waiting"), ("stage", "cooking-start"),
            ("reasonCode", "beverage-committed-yield"), ("retryAfterMs", 0), ("jobId", ""))),
        ("steps", J.Array(new[] { J.Object(("code", "beverage-delivered"), ("ok", true), ("skipped", false), ("message", "酒水已确认送达")) })));
}
