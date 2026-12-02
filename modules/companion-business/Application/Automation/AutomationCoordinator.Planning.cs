using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using MystiaStewardCompanion.Business.Domain.Support;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application.Automation;

public sealed partial class AutomationCoordinator
{
    /// <summary>普客优先处理可完成订单，再按精确控制器容量准入；厨具等待不会消耗并发名额。</summary>
    private void PlanNormal(List<JsonObject> commands, long nowMs)
    {
        if (_pending.Values.Any(p => p.Action == "complete-normal")) return;
        var snapshot = _input.Snapshot;
        var preferences = _input.Preferences;
        if (!HasActions(preferences, "normal")) return;
        var pool = Cookers.BuildAutomationCookerPool(snapshot["recommendationState"]);
        var candidates = SortedOrders("normal").OrderByDescending(pair => CompletionReady(pair.Value, _states[pair.Key]));
        var count = 0;
        foreach (var (key, order) in candidates)
        {
            var state = _states[key];
            if (!CanPlan(key, state, nowMs) || J.Bool(order["hasEvaluated"]) || !J.Bool(order["canAutomate"], true)) continue;
            var special = snapshot["specialBusiness"];
            var force = IsFullFeed(special, order);
            var beverage = (J.Bool(preferences["autoNormalTakeBeverage"]) || force) && !J.Bool(order["hasServedBeverage"])
                && !J.Bool(state["beverageHandled"]) && (force || J.Num(order["beverageId"], -1) >= 0);
            var cooking = (J.Bool(preferences["autoNormalStartCooking"]) || force) && !J.Bool(order["hasServedFood"])
                && !J.Bool(state["prepared"]) && !J.Bool(state["foodDelivered"]) && (force || J.Num(order["foodId"], -1) >= 0);
            var completionReady = (J.Bool(preferences["autoNormalCompleteOrder"]) || force) && !J.Bool(state["completed"]) && CompletionReady(order, state);
            var delivery = (J.Bool(preferences["autoNormalDeliverFood"]) || force) && J.Bool(state["prepared"]) && !J.Bool(order["hasServedFood"]);
            var requiresTarget = cooking || delivery || J.Str(state["cookingJobId"]).Length > 0;
            var policy = SpecialBusinessRules.BuildWirePolicy(special, J.Str(order["specialBusinessRole"]), _businessGeneration);
            var target = ResolveNormalTarget(order, state, policy, requiresTarget, out var targetError);
            if (targetError.Length > 0)
            {
                AutomationMachine.Waiting(state, "ensure-cooking", targetError, nowMs);
                // 固定原单的制作被封印或缺料时，已确认可交付的原单酒水仍可独立推进。
                // 特殊目标可能替换菜酒，两者不能在这里拆配。
                if (force || J.Bool(special?["active"]) || !beverage || delivery || !CanServeFixedOrderBeverage(order)) continue;
                cooking = false;
            }
            if (HasExpiredHandoff(state, order)) { AutomationMachine.Detail(state, "旧目标成品等待人工处理；同一订单不会重复开锅。", nowMs); continue; }
            if (!beverage && !cooking && !completionReady && !delivery) continue;
            var cookerName = target is not null ? J.Str(target["cookerName"]) : "";
            var recipe = FindRecipe(order);
            if (cookerName.Length == 0) cookerName = J.Str(recipe?["cooker"]);
            // 缺料不是一次可提交的开锅尝试。必须在物理预约与并发计数前排除，否则队首
            // 缺料单会每轮占住同类厨具，并被 BuildNormalDemand 再次替稀客保留。
            // 酒水、已成品送达和结算仍可独立推进；这里不把缺料升级为全订单人工屏障。
            var ingredientError = cooking ? NormalIngredientDeferral(order, target) : "";
            if (ingredientError.Length > 0)
            {
                cooking = false;
                AutomationMachine.Waiting(state, "ensure-cooking", ingredientError, nowMs);
                if (!beverage && !completionReady && !delivery) continue;
            }
            JsonObject? slot = null;
            if (cooking)
            {
                slot = Reserve(pool, cookerName, EligibleModels(target));
                if (slot is null)
                {
                    cooking = false;
                    AutomationMachine.Waiting(state, "ensure-cooking", "等待能达到推荐评价的厨具空闲。", nowMs);
                    if (!beverage && !completionReady && !delivery) continue;
                }
            }
            var completion = force || J.Bool(preferences["autoNormalCompleteOrder"])
                && (completionReady || beverage || J.Bool(preferences["autoNormalDeliverFood"]));
            if ((beverage || delivery) && !completion) { AutomationMachine.Waiting(state, "match-order", "自动送达必须同时启用自动完成订单。", nowMs); continue; }
            var payload = BuildNormalPayload(order, recipe, target, policy, preferences, beverage, cooking,
                J.Bool(preferences["autoNormalDeliverFood"]) || force, completion, slot);
            if (requiresTarget && target is not null)
            {
                state["executionTarget"] = J.Clone(target);
                state["executionTargetBusinessGeneration"] = _businessGeneration;
            }
            AddCommand(commands, key, "complete-normal", payload, nowMs);
            if (++count >= Math.Clamp((int)J.Num(preferences["autoNormalConcurrency"], 2), 1, 6)) break;
        }
    }

    /// <summary>稀客只消费唯一主方案；特殊目标和物理容量均在准入前核验。</summary>
    private void PlanRare(List<JsonObject> commands, long nowMs)
    {
        if (_pending.Values.Any(p => p.Action is "prepare-rare" or "complete-rare")) return;
        var inputRecommendations = _input.Recommendations;
        if (!inputRecommendations.IsCurrent || inputRecommendations.Pending || !string.IsNullOrEmpty(inputRecommendations.Error)) return;
        var snapshot = _input.Snapshot;
        var preferences = _input.Preferences;
        if (!HasActions(preferences, "rare")) return;
        var pool = Cookers.BuildAutomationCookerPool(snapshot["recommendationState"]);
        var byKey = J.Objects(inputRecommendations.Rows).GroupBy(item => OrderKey("rare", J.Obj(item["order"])), StringComparer.Ordinal)
            .Where(group => group.Key.Length > 0 && group.Count() == 1).ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
        var normalDemand = BuildNormalDemand(pool, nowMs);
        var count = 0;
        foreach (var (key, order) in SortedOrders("rare"))
        {
            var state = _states[key];
            if (!CanPlan(key, state, nowMs) || !byKey.TryGetValue(J.Str(state["orderKey"]), out var item)) continue;
            if (!J.Bool(order["automationAllowed"], true) || J.Num(order["deskCode"], -1) < 0 || order["runtimeGuestId"] is null
                || order["foodTagId"] is null || order["beverageTagId"] is null) continue;
            var special = snapshot["specialBusiness"];
            var force = IsFullFeed(special, order);
            var targets = PickRareTargets(item, preferences);
            var needsRecipe = J.Bool(preferences["autoPrepStartCooking"]) && !J.Bool(state["prepared"]) && !J.Bool(order["hasServedFood"]);
            var needsBeverage = J.Bool(preferences["autoPrepTakeBeverage"]) && !J.Bool(state["beverageHandled"]) && !J.Bool(order["hasServedBeverage"]);
            var nightRules = snapshot["recommendationState"]?["nightCookingRules"] != null;
            var servedDrink = order["servedBeverageId"];
            if (nightRules && needsRecipe && J.Bool(order["hasServedBeverage"]))
            {
                // 最后一瓶已经离库仍属于本桌。制作依赖整单评价，须核实桌上的实际酒和本次推荐一致。
                var primary = J.Objects(item["executionPlans"]).FirstOrDefault();
                if (!TryIngredientInteger(servedDrink, 0, out var id) || J.Num(primary?["beverage"]?["beverage"]?["id"], -1) != id)
                {
                    AutomationMachine.Waiting(state, "ensure-cooking", "等待确认桌上已送酒水与当前推荐。", nowMs);
                    continue;
                }
            }
            // 已绑定的锅次可继续收菜。若库存因刚开锅变化导致临时没有配酒方案，先收成品，
            // 随后用桌上真实料理重新配酒，而不是阻塞锅次或改用别单的候选。
            var collectCommitted = nightRules && !needsRecipe && targets.Beverage == null && needsBeverage
                && !J.Bool(order["hasServedFood"]) && J.Bool(state["prepared"])
                && FindJob(state, order, J.Objects(snapshot["automationCookingJobs"])) != null;
            if (targets.Recipe is null && needsRecipe || targets.Beverage is null && needsBeverage && !collectCommitted)
            {
                AutomationMachine.Waiting(state, "match-order", RareMissingTargetReason(item), nowMs);
                continue;
            }
            state["recipeTarget"] ??= J.Clone(targets.Recipe);
            if (nightRules && J.Bool(order["hasServedBeverage"]) && TryIngredientInteger(servedDrink, 0, out var servedId))
            {
                // 收到的真实酒水只用于对账与展示，hasServedBeverage 始终阻止下一次送酒。
                var known = J.Objects(_input.Data["beverages"]).FirstOrDefault(drink => J.Num(drink["id"], -1) == servedId);
                state["beverageTarget"] = J.Object(("beverageId", servedId), ("beverageName", J.Str(known?["name"])));
            }
            else if (nightRules && needsBeverage && (J.Bool(order["hasServedFood"]) || CanRefreshUnstartedRareTarget(state, order)))
                state["beverageTarget"] = J.Clone(targets.Beverage);
            else state["beverageTarget"] ??= J.Clone(targets.Beverage);
            var policy = SpecialBusinessRules.BuildWirePolicy(special, J.Str(order["specialBusinessRole"]), _businessGeneration);
            var requiresRecipe = !J.Bool(order["hasServedFood"]) && (J.Str(state["cookingJobId"]).Length > 0
                || (J.Bool(preferences["autoPrepStartCooking"]) || force) && !J.Bool(state["prepared"])
                || (J.Bool(preferences["autoPrepCollectCooking"]) || force) && J.Bool(state["prepared"]));
            var targetError = ReconcileRareTarget(state, order, targets.Recipe, policy, requiresRecipe, nowMs);
            var activeJob = FindJob(state, order, J.Objects(snapshot["automationCookingJobs"]));
            if (activeJob is not null && !J.Bool(order["hasServedFood"])) ReconcileJob(state, activeJob, nowMs);
            AutomationMachine.EnforceRollbackLimit(state, MaximumRollbacks(preferences), nowMs);
            // 目标对账本身也可能消耗最后一次回退额度。保持后续 CanPlan 的原准入流程，
            // 仅让已暂停说明优先于普通目标错误，避免仍向用户呈现可自行恢复的等待。
            if (J.Bool(state["paused"])) RefreshPausedDetail(state, nowMs);
            if (targetError.Length > 0)
            {
                if (!J.Bool(state["paused"])) AutomationMachine.Detail(state, targetError, nowMs);
                continue;
            }
            if (!CanPlan(key, state, nowMs) || HasExpiredHandoff(state, order)) continue;
            var recipeTarget = state["recipeTarget"] as JsonObject;
            var beverageTarget = state["beverageTarget"] as JsonObject;
            var cooking = (J.Bool(preferences["autoPrepStartCooking"]) || force) && !J.Bool(state["prepared"]) && !J.Bool(order["hasServedFood"]);
            var beverage = !collectCommitted && (J.Bool(preferences["autoPrepTakeBeverage"]) || force) && !J.Bool(state["beverageHandled"]) && !J.Bool(order["hasServedBeverage"]);
            var cookingError = CookingDeferral(order, recipeTarget);
            // 稀客与普客都在物理预约之前核对基础材料及逐份加料。上一单消耗库存后，即使
            // 推荐尚未替换目标，也只能等待或独立送酒，不能占住锅位后反复提交必然缺料的开锅。
            if (cooking && cookingError.Length == 0) cookingError = RareIngredientDeferral(recipeTarget);
            if (recipeTarget is null || cookingError.Length > 0) cooking = false;
            if (beverageTarget is null) beverage = false;
            var completion = J.Bool(preferences["autoPrepCompleteOrder"]) || force;
            var collection = J.Bool(preferences["autoPrepCollectCooking"]) || force;
            if ((beverage || collection) && !completion) { AutomationMachine.Waiting(state, "match-order", "自动送达必须同时启用自动完成订单。", nowMs); continue; }
            var preflight = completion && (J.Bool(state["prepared"]) || activeJob is not null || J.Bool(order["hasServedFood"]));
            JsonObject? slot = null;
            // 保温箱供给由主线程按精确成品事务提交，不占用物理厨具；普通生产仍须预约槽位。
            if (cooking && J.Str(recipeTarget?["foodSupplySource"]) != "stored")
            {
                slot = Reserve(pool, J.Str(recipeTarget?["cookerName"]), EligibleModels(recipeTarget), normalDemand);
                if (slot is null)
                {
                    cooking = false;
                    cookingError = "等待能达到推荐评价的厨具空闲。";
                }
            }
            if (!preflight && !cooking && !beverage)
            {
                AutomationMachine.Waiting(state, slot is null && recipeTarget is not null ? "ensure-cooking" : completion ? "complete-order" : "idle",
                    cookingError.Length > 0 ? cookingError : "等待料理、订单或可用厨具状态更新。", nowMs);
                continue;
            }
            var payload = BuildRarePayload(order, recipeTarget, beverageTarget, policy, preferences, beverage, cooking, collection, completion, slot);
            if (preflight)
            {
                var prepare = cooking || beverage ? J.Obj(J.Clone(payload)) : null;
                payload["autoStartCooking"] = false;
                ClearReservation(payload);
                AddCommand(commands, key, "complete-rare", payload, nowMs, prepare, "prepare-rare");
            }
            else AddCommand(commands, key, "prepare-rare", payload, nowMs);
            if (++count >= Math.Clamp((int)J.Num(preferences["autoRareConcurrency"], 2), 1, 6)) break;
        }
    }

    /// <summary>
    /// 没有主方案时直接传递推荐端首要阻断原因，避免合法的评分/资源等待长期只显示“下一轮匹配”。
    /// 已有方案却不满足当前动作设置时仍使用原说明，不能用另一份候选或诊断绕过用户配置。
    /// 文本仅用于状态与日志，不参与准入，也不更改失败重试、目标寿命或当前身份验证。
    /// </summary>
    private static string RareMissingTargetReason(JsonObject item)
    {
        if (!J.Objects(item["executionPlans"]).Any())
        {
            var diagnostic = J.Obj(item["blockedDiagnostic"]);
            var message = J.Str(diagnostic["message"]).Trim();
            if (message.Length == 0) message = J.Strings(item["blockedMessages"]).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))?.Trim() ?? "";
            if (message.Length > 0)
            {
                var code = J.Str(diagnostic["code"]).Trim();
                if (code.Length > 0) message = $"[{code}] {message}";
                return message.Length <= 512 ? message : message[..512];
            }
        }
        return "当前唯一主方案没有满足推荐条件的完整执行目标。";
    }

    /// <summary>跨普客调度间隔预留其本轮开锅需求，稀客不会抢走同一周期的单个物理槽位。</summary>
    private HashSet<int> BuildNormalDemand(JsonObject pool, long nowMs)
    {
        var preferences = _input.Preferences;
        var reserved = new HashSet<int>();
        if (!J.Bool(preferences["autoNormalOrderEnabled"]) || !J.Bool(preferences["autoNormalStartCooking"])) return reserved;
        var remaining = Math.Clamp((int)J.Num(preferences["autoNormalConcurrency"], 2), 1, 6)
            - _pending.Values.Count(p => p.Action == "complete-normal" && J.Bool(p.Payload["autoStartCooking"]));
        if (remaining <= 0) return reserved;
        var snapshot = _input.Snapshot;
        var unavailable = ReservedCookingSlots();
        foreach (var (key, order) in SortedOrders("normal"))
        {
            var state = _states[key];
            if (!CanPlan(key, state, nowMs) || J.Bool(order["hasEvaluated"]) || J.Bool(order["hasServedFood"]) || J.Bool(state["prepared"])
                || J.Num(order["foodId"], -1) < 0 || !J.Bool(order["canAutomate"], true)) continue;
            var policy = SpecialBusinessRules.BuildWirePolicy(snapshot["specialBusiness"], J.Str(order["specialBusinessRole"]), _businessGeneration);
            var target = ResolveNormalTarget(order, state, policy, true, out var error);
            // 与真实普客准入使用同一材料判断。不能把本轮明确不会开锅的订单变成
            // 稀客的虚拟占位；库存或目标更新后下一轮自然重新评估，不保留永久黑名单。
            if (error.Length > 0 || NormalIngredientDeferral(order, target).Length > 0) continue;
            var cooker = target is null ? J.Str(FindRecipe(order)?["cooker"]) : J.Str(target["cookerName"]);
            var slot = Cookers.FindAvailableAutomationCookerSlot(pool, Cookers.NormalizeCookerName(cooker), unavailable, EligibleModels(target));
            if (slot is null) continue;
            var index = (int)J.Num(slot["controllerIndex"]);
            reserved.Add(index);
            unavailable.Add(index);
            if (reserved.Count >= remaining) break;
        }
        return reserved;
    }

    /// <summary>续接命令重新检查最新作用域、阶段、目标与厨具；不会直接重放上一次响应保存的旧请求。</summary>
    private void DrainContinuations(List<JsonObject> commands, long nowMs)
    {
        var count = _continuations.Count;
        while (count-- > 0 && _continuations.TryDequeue(out var continuation))
        {
            if (continuation.Scope != _scopeVersion || !_currentOrderKeys.Contains(continuation.StateKey) || !_states.TryGetValue(continuation.StateKey, out var state)
                || !_orders.TryGetValue(continuation.StateKey, out var order) || !CanPlan(continuation.StateKey, state, nowMs)) continue;
            // 预检回执只允许继续检查，不能把上一帧的参与许可带到当前帧。读取不完整不会
            // 改变 automationEpoch，因此续接也必须重新校验完整投影以及同一精确订单身份。
            // 暂不可参与时保留续接和既有阶段事实，不消耗失败/回退预算；while 的初始计数
            // 保证重入队只会在后续 Advance 再检查，不在当前帧忙循环或重放请求。
            if (J.Str(state["kind"]) == "rare"
                && (!Domain.Orders.RareOrderParticipationProjection.TryReadPositions(_input.Snapshot, _input.Preferences, out var positions)
                    || positions != null && (!Domain.Orders.RareOrderParticipationProjection.TryIdentityKey(order, out var identity)
                        || !positions.ContainsKey(identity))))
            {
                _continuations.Enqueue(continuation);
                AutomationMachine.Detail(state, "稀客参与状态尚未完整确认或此订单已暂停，保留当前进度等待恢复。", nowMs);
                continue;
            }
            var policy = SpecialBusinessRules.BuildWirePolicy(_input.Snapshot["specialBusiness"], J.Str(order["specialBusinessRole"]), _businessGeneration);
            var payload = J.Obj(J.Clone(continuation.Payload));
            // 预检回执不锁定下一帧的 BUFF 或合格型号。续接仍须匹配最新唯一主方案，
            // 且保持原本预约的型号、格位和料理加料身份；否则让常规规划重新预约。
            if (continuation.Action == "prepare-rare" && J.Bool(payload["autoStartCooking"])
                && _input.Snapshot["recommendationState"]?["nightCookingRules"] is JsonObject rules)
            {
                var input = _input.Recommendations;
                var rows = J.Objects(input.Rows).Where(row => OrderKey("rare", J.Obj(row["order"])) == J.Str(state["orderKey"])).Take(2).ToArray();
                if (!input.IsCurrent || input.Pending || !string.IsNullOrEmpty(input.Error) || rows.Length != 1) continue;
                var latest = PickRareTargets(rows[0], _input.Preferences);
                if (latest.Recipe == null || !SameRecipe(latest.Recipe, payload)
                    || (payload["expectedServedBeverageId"] != null && J.Num(payload["expectedServedBeverageId"], -2) !=
                        (J.Bool(order["hasServedBeverage"]) ? J.Num(order["servedBeverageId"], -2) : -1))
                    || !J.Numbers(latest.Recipe["extraIngredientIds"]).SequenceEqual(J.Numbers(payload["extraIngredientIds"]))
                    || (J.Bool(payload["autoTakeBeverage"]) && J.Num(latest.Beverage?["beverageId"], -2) != J.Num(payload["beverageId"], -1))
                    || (J.Str(payload["foodSupplySource"]) != "stored" && (J.Str(payload["expectedNightCookingRuleSignature"]) != J.Str(rules["signature"])
                        || !J.Numbers(latest.Recipe["eligibleCookerIds"]).Contains(J.Num(payload["expectedCookerId"], -1))))) continue;
            }
            if (J.Str(payload["specialTargetSignature"]) != J.Str(policy["specialTargetSignature"])
                || J.Num(payload["specialTargetRevision"]) != J.Num(policy["specialTargetRevision"])) continue;
            payload["autoTakeBeverage"] = J.Bool(payload["autoTakeBeverage"]) && !J.Bool(state["beverageHandled"]) && !J.Bool(order["hasServedBeverage"]);
            payload["autoStartCooking"] = J.Bool(payload["autoStartCooking"]) && !J.Bool(state["prepared"]) && !J.Bool(order["hasServedFood"]);
            if (J.Bool(payload["autoStartCooking"]) && J.Str(state["kind"]) == "rare")
            {
                // 预检与实际准备之间库存仍可能改变。续接只验证原精确目标，不以旧预约作为
                // 材料许可；不满足时让下一次 PlanRare 采用新主方案，不重放旧配方。
                var target = state["recipeTarget"] as JsonObject;
                var ingredientError = target is null || !SameRecipe(target, payload)
                    || !J.Numbers(target["extraIngredientIds"]).SequenceEqual(J.Numbers(payload["extraIngredientIds"]))
                    ? "料理目标已更新，等待当前主方案重新预约。" : RareIngredientDeferral(target);
                if (ingredientError.Length > 0)
                {
                    payload["autoStartCooking"] = false;
                    AutomationMachine.Waiting(state, "ensure-cooking", ingredientError, nowMs);
                }
            }
            if (J.Bool(payload["autoStartCooking"]) && J.Str(payload["foodSupplySource"]) != "stored")
            {
                var runtime = _input.Snapshot["recommendationState"];
                var pool = Cookers.BuildAutomationCookerPool(runtime);
                var oldIndex = (int)J.Num(payload["cookerControllerIndex"], -1);
                var slot = J.Objects(pool["slots"]).FirstOrDefault(x => J.Num(x["controllerIndex"]) == oldIndex
                    && (payload["expectedCookerId"] == null || J.Num(x["cookerId"], -2) == J.Num(payload["expectedCookerId"]))
                    && J.Str(x["controllerIdentity"]) == J.Str(payload["cookerControllerIdentity"])
                    && J.Num(J.Obj(x["gridPosition"])["x"]) == J.Num(payload["cookerGridX"])
                    && J.Num(J.Obj(x["gridPosition"])["y"]) == J.Num(payload["cookerGridY"])
                    && J.Num(J.Obj(x["gridPosition"])["z"]) == J.Num(payload["cookerGridZ"]));
                // 当前续接已经出队，只需排除其他命令和本周期可能实际开过锅的槽。
                if (slot is null || ReservedCookingSlots().Contains(oldIndex)) payload["autoStartCooking"] = false;
            }
            if (!J.Bool(payload["autoStartCooking"])) ClearReservation(payload);
            if (continuation.Action == "prepare-rare" && !J.Bool(payload["autoStartCooking"]) && !J.Bool(payload["autoTakeBeverage"])) continue;
            AddCommand(commands, continuation.StateKey, continuation.Action, payload, nowMs);
        }
    }

    private bool CanPlan(string key, JsonObject state, long nowMs) => !J.Bool(state["paused"]) && !J.Bool(state["manualResolutionRequired"])
        && !_awaitingBeverageSnapshot.Contains(key)
        && !J.Bool(state["completed"]) && J.Num(state["nextAttemptAtMs"]) <= nowMs && !_pending.Values.Any(x => x.StateKey == key);

    /// <summary>新快照只接受求解器签发的型号集合；缺少许可按空集合等待。</summary>
    private JsonNode? EligibleModels(JsonObject? target) => target?["eligibleCookerIds"]
        ?? (_input.Snapshot["recommendationState"] is JsonObject runtime && runtime.ContainsKey("nightCookingRules") ? new JsonArray() : null);

    private JsonObject? Reserve(JsonObject pool, string cookerName, JsonNode? eligibleModels, ISet<int>? reserved = null)
    {
        if (!J.Bool(pool["snapshotComplete"]) || cookerName.Length == 0) return null;
        var unavailable = ReservedCookingSlots();
        if (reserved is not null) unavailable.UnionWith(reserved);
        return Cookers.FindAvailableAutomationCookerSlot(pool, Cookers.NormalizeCookerName(cookerName), unavailable, eligibleModels);
    }

    private void AddCommand(List<JsonObject> commands, string key, string action, JsonObject payload, long nowMs,
        JsonObject? continuation = null, string continuationAction = "")
    {
        var state = _states[key];
        var preferences = _input.Preferences;
        var stage = AutomationMachine.RequestStage(J.Bool(payload["autoTakeBeverage"]), J.Bool(payload["autoStartCooking"]),
            J.Bool(payload["autoDeliverFood"]) && J.Bool(state["prepared"]) && !J.Bool(_orders[key]["hasServedFood"]), J.Bool(payload["autoCompleteOrder"]));
        var id = ++_nextRequestId;
        var pending = new PendingCommand(id, _scopeVersion, key, action, stage, (long)J.Num(state["lastRuntimeEventSequence"]),
            J.Obj(J.Clone(_orders[key])), J.Obj(J.Clone(payload)), J.Bool(payload["stopOnError"]), MaximumRetries(preferences), MaximumRollbacks(preferences),
            continuation is null ? null : J.Obj(J.Clone(continuation)), continuationAction);
        _pending[id] = pending;
        commands.Add(CommandNode(pending));
        AutomationMachine.SetStep(state, stage, nowMs);
    }

    private JsonObject? ResolveNormalTarget(JsonObject order, JsonObject state, JsonObject policy, bool requiresRecipe, out string error)
    {
        var special = _input.Snapshot["specialBusiness"];
        var role = J.Str(order["specialBusinessRole"]);
        var rule = SpecialBusinessRules.BuildOrderRule(special, role);
        error = J.Str(rule["blockingReason"]);
        if (error.Length > 0) return null;
        var specialTarget = SpecialBusinessRules.RequiresNormalTarget(special, role);
        var verifiedRules = _input.Snapshot["recommendationState"] is JsonObject runtime && runtime.ContainsKey("nightCookingRules");
        if (!specialTarget && (!verifiedRules || !requiresRecipe)) return null;
        if (J.Str(J.Obj(rule["foodTarget"])["enforcement"]) == "require" && J.Arr(J.Obj(rule["foodTarget"])["tags"]).Count > 0 && J.Str(policy["specialTargetSignature"]).Length == 0)
        { error = "特殊经营料理目标缺少有效经营代际或目标身份。"; return null; }
        // 一旦产生锅次，必须按锁存目标收菜；等待开锅期间随当前推荐重新取得许可。
        var committed = J.Bool(state["prepared"]) || J.Str(state["cookingJobId"]).Length > 0 || J.Bool(state["foodDelivered"]);
        if ((!verifiedRules || committed) && state["executionTarget"] is JsonObject locked && J.Num(state["executionTargetBusinessGeneration"]) == _businessGeneration
            && J.Str(locked["specialTargetSignature"]) == J.Str(policy["specialTargetSignature"])
            && J.Num(locked["specialTargetRevision"]) == J.Num(policy["specialTargetRevision"])) return J.Obj(J.Clone(locked));
        if (!requiresRecipe) { error = "特殊经营料理执行目标未在执行前锁存。"; return null; }
        var targets = _input.NormalExecutionTargets;
        if (!targets.IsCurrent || targets.Pending || !string.IsNullOrEmpty(targets.Error))
        { error = "等待当前订单与制作规则的有效执行目标。"; return null; }
        var selections = J.Objects(targets.Rows).Where(x => J.Str(x["orderKey"]) == J.Str(state["orderKey"])).Take(2).ToArray();
        if (selections.Length != 1 || selections[0]["target"] is not JsonObject target)
        { error = selections.Length == 1 ? Nonempty(J.Str(selections[0]["message"]), "当前订单没有可执行的制作目标。") : "当前订单的执行目标缺失或不唯一。"; return null; }
        error = J.Str(selections[0]["message"]);
        if (error.Length > 0) return null;
        var next = J.Obj(J.Clone(target));
        CopyPolicy(next, policy);
        return next;
    }

    private string ReconcileRareTarget(JsonObject state, JsonObject order, JsonObject? recommended, JsonObject policy, bool required, long nowMs)
    {
        var special = _input.Snapshot["specialBusiness"];
        var rule = SpecialBusinessRules.BuildOrderRule(special, J.Str(order["specialBusinessRole"]));
        if (J.Str(rule["blockingReason"]).Length > 0) return J.Str(rule["blockingReason"]);
        var targetRule = J.Obj(rule["foodTarget"]);
        var signature = J.Str(policy["specialTargetSignature"]);
        var revision = (long)J.Num(policy["specialTargetRevision"]);
        var rotated = AutomationMachine.ReconcileTarget(state, signature, revision, nowMs);
        if (J.Str(targetRule["enforcement"]) != "require" || J.Arr(targetRule["tags"]).Count == 0)
        {
            // 目标只有开锅/送达后才锁定。等待厨具时保存的普通料理也必须随当前唯一主方案
            // 更新，否则旧加料耗尽后会无限重试，而页面和高亮已经展示另一份足料方案。
            // 这不是制作失败回滚：未提交目标的替换不消耗失败或回退预算，也不重置已送酒事实。
            // 已有锅次、送达、完结或人工屏障仍保留原目标，不因推荐刷新重复制作。
            if (CanRefreshUnstartedRareTarget(state, order))
                state["recipeTarget"] = J.Clone(recommended);
            if (state["recipeTarget"] is JsonObject ordinary) CopyPolicy(ordinary, SpecialBusinessRules.EmptyWirePolicy());
            state["recipeTargetSignature"] = ""; state["recipeTargetRevision"] = 0;
            return "";
        }
        if (signature.Length == 0) return "特殊经营料理目标缺少有效经营代际或目标身份。";
        if (!required) { state["recipeTarget"] = null; state["recipeTargetSignature"] = ""; state["recipeTargetRevision"] = 0; return ""; }
        var current = state["recipeTarget"] as JsonObject;
        if (CanRefreshUnstartedRareTarget(state, order) && _input.Snapshot["recommendationState"]?["nightCookingRules"] != null)
        {
            current = J.Clone(recommended) as JsonObject;
            state["recipeTarget"] = current;
        }
        bool Valid(JsonObject? value) => value is not null && SpecialBusinessRules.MatchesFoodTarget(value["foodTags"], targetRule)
            && !IsRejected(value, targetRule["tags"]);
        if (Valid(current))
        {
            CopyPolicy(current!, policy);
            state["recipeTargetSignature"] = signature; state["recipeTargetRevision"] = revision;
            return "";
        }
        if (Valid(recommended))
        {
            var changed = current is null || !SameRecipe(current, recommended!);
            var next = J.Obj(J.Clone(recommended));
            CopyPolicy(next, policy);
            state["recipeTarget"] = next;
            state["recipeTargetSignature"] = signature; state["recipeTargetRevision"] = revision;
            state["prepared"] = false; state["cookingJobId"] = "";
            AutomationMachine.SetStep(state, "ensure-cooking", nowMs);
            state["lastProgressAtMs"] = nowMs;
            AutomationMachine.ClearRetries(state);
            state["rollbackCount"] = rotated ? 0 : J.Num(state["rollbackCount"]) + (changed ? 1 : 0);
            return "";
        }
        if (current is not null)
        {
            state["recipeTarget"] = null;
            state["prepared"] = false; state["cookingJobId"] = "";
            state["rollbackCount"] = rotated ? 0 : J.Num(state["rollbackCount"]) + 1;
            AutomationMachine.ClearRetries(state);
            AutomationMachine.SetStep(state, "ensure-cooking", nowMs);
        }
        state["recipeTargetSignature"] = signature; state["recipeTargetRevision"] = revision;
        return "当前特殊经营目标没有可执行且未被实际拒绝的料理方案。";
    }

    /// <summary>
    /// 只有明确尚未开锅才可跟随新主方案。丢失命令回执、料理任务集合未知、同一精确订单
    /// 存在任务（包括重复而无法唯一对账的任务）都不能由“未读到 jobId”反推没有副作用。
    /// 保留旧目标不改变既有原生对账/重试语义，也不自动解除任何人工确认或失败暂停。
    /// </summary>
    private bool CanRefreshUnstartedRareTarget(JsonObject state, JsonObject order)
        => !J.Bool(state["prepared"]) && !J.Bool(state["foodDelivered"]) && !J.Bool(state["completed"])
            && !J.Bool(state["manualResolutionRequired"]) && !J.Bool(order["hasServedFood"])
            && J.Str(state["cookingJobId"]).Length == 0
            && !_resetUncertainOrders.Contains(StateKey("rare", J.Str(state["orderKey"])))
            && _input.Snapshot["automationCookingJobs"] is JsonArray
            && !J.Objects(_input.Snapshot["automationCookingJobs"]).Any(job => J.Str(job["targetKind"]) == "rare"
                && J.Num(job["orderLifecycleSequence"], -1) == J.Num(order["orderLifecycleSequence"], -2)
                && J.Str(job["traceId"]) == J.Str(order["traceId"]));

    private bool IsRejected(JsonObject target, JsonNode? tags) => J.Str(J.Obj(_input.Snapshot["specialBusiness"])["challengeType"]) == SpecialBusinessRules.WackyChallenge
        && _rejectedRecipes.Contains(SpecialBusinessRules.RejectedRecipeKey(tags, J.Num(target["foodId"], -1), J.Num(target["recipeId"], -1), J.Numbers(target["extraIngredientIds"])), StringComparer.Ordinal);

    private string CookingDeferral(JsonObject order, JsonObject? target)
    {
        if (target is null) return "当前没有可执行的料理目标。";
        var special = _input.Snapshot["specialBusiness"];
        var rule = SpecialBusinessRules.BuildOrderRule(special, J.Str(order["specialBusinessRole"]));
        var foodTarget = J.Obj(rule["foodTarget"]);
        if (J.Str(J.Obj(special)["challengeType"]) != SpecialBusinessRules.WackyChallenge || J.Str(foodTarget["enforcement"]) != "require" || J.Arr(foodTarget["tags"]).Count == 0) return "";
        if (IsRejected(target, foodTarget["tags"])) return "该料理加料组合已被当前特殊目标的实际评价拒绝。";
        if (!SpecialBusinessRules.MatchesFoodTarget(target["foodTags"], foodTarget)) return "当前料理目标不满足特殊经营目标标签。";
        return SpecialBusinessRules.CountdownDeferral(special);
    }

    private (JsonObject? Recipe, JsonObject? Beverage) PickRareTargets(JsonObject item, JsonObject preferences)
    {
        var needRecipe = J.Bool(preferences["autoPrepStartCooking"]);
        var needBeverage = J.Bool(preferences["autoPrepTakeBeverage"]);
        if (!needRecipe && !needBeverage) return (null, null);
        var plan = J.Objects(item["executionPlans"]).FirstOrDefault();
        if (plan is null) return (null, null);
        var food = plan["food"] as JsonObject;
        var beverageCandidate = plan["beverage"] as JsonObject;
        var recipe = food is null ? null : J.Obj(food["recipe"]);
        if (J.Str(food?["supplySource"]) == "stored"
            && (!J.Bool(preferences["autoPrepCollectCooking"]) || !J.Bool(preferences["autoPrepCompleteOrder"])))
            return (null, null);
        var drink = beverageCandidate is null ? null : J.Obj(beverageCandidate["beverage"]);
        var extras = food is null ? Array.Empty<double>() : J.Objects(food["extraIngredients"]).Select(x => J.Num(x["id"])).ToArray();
        // 主方案缺少本轮动作所需的任一部分时停止，保留原有完整性约束。
        // 已交付的一侧可以只有原生实物事实，不强求它还能从库存重新制作或领用。
        var order = item["order"];
        if (needRecipe && recipe is null && !J.Bool(order?["hasServedFood"])
            || needBeverage && drink is null && !J.Bool(order?["hasServedBeverage"])) return (null, null);
        var target = needRecipe && recipe is not null ? J.Object(("recipeId", recipe["recipeId"]), ("foodId", recipe["id"]),
            ("recipeName", recipe["name"]), ("cookerName", recipe["cooker"]), ("extraIngredientIds", J.Array(extras)),
            ("foodTags", food!["activeTags"]), ("foodProductionKind", food["productKind"]), ("foodSupplySource", food["supplySource"]),
            ("productionFoodId", J.Obj(food["productionRecipe"])["id"]),
            ("preferenceFallback", !J.Bool(food["meetsRequiredFood"]))) : null;
        if (target is not null)
        {
            CopyPolicy(target, SpecialBusinessRules.EmptyWirePolicy());
            if (plan.ContainsKey("eligibleCookerIds")) target["eligibleCookerIds"] = J.Clone(plan["eligibleCookerIds"]);
        }
        return (target, needBeverage && drink is not null ? J.Object(("beverageId", drink["id"]), ("beverageName", drink["name"])) : null);
    }

    /// <summary>显示和自动化复用同一订单排序规则，特殊角色优先级不得由客户端再次推导。</summary>
    private IEnumerable<KeyValuePair<string, JsonObject>> SortedOrders(string kind)
    {
        var orders = _orders.Where(pair => _currentOrderKeys.Contains(pair.Key)
            && _states.TryGetValue(pair.Key, out var state) && J.Str(state["kind"]) == kind).Select(pair => pair.Value);
        var sorted = kind == "normal"
            ? Domain.Orders.OrderIdentityAndSorting.SortNormalForExecution(orders)
            : Domain.Orders.RareOrderParticipationProjection.SortForExecution(orders, _input.Snapshot, _input.Preferences);
        return sorted.Select(order => new KeyValuePair<string, JsonObject>(StateKey(kind, OrderKey(kind, order)), order));
    }

    private JsonObject? FindRecipe(JsonObject order) => J.Objects(_input.Data["recipes"]).FirstOrDefault(x => J.Num(x["id"], -2) == J.Num(order["foodId"], -1));
    private bool HasExpiredHandoff(JsonObject state, JsonObject order) => !J.Bool(order["hasServedFood"])
        && J.Str(FindJob(state, order, J.Objects(_input.Snapshot["automationCookingJobs"]))?["state"]) == "manual-handoff-expired";
    private static bool CompletionReady(JsonObject order, JsonObject state) => J.Bool(order["readyToEvaluate"])
        || (J.Bool(order["hasServedFood"]) || J.Bool(state["foodDelivered"])) && (J.Bool(order["hasServedBeverage"]) || J.Bool(state["beverageHandled"]));
    private static bool HasActions(JsonObject preferences, string kind) => kind == "normal"
        ? J.Bool(preferences["autoNormalTakeBeverage"]) || J.Bool(preferences["autoNormalStartCooking"]) || J.Bool(preferences["autoNormalDeliverFood"]) || J.Bool(preferences["autoNormalCompleteOrder"])
        : J.Bool(preferences["autoPrepTakeBeverage"]) || J.Bool(preferences["autoPrepStartCooking"]) || J.Bool(preferences["autoPrepCollectCooking"]) || J.Bool(preferences["autoPrepCompleteOrder"]);
    private static IEnumerable<double> NormalizedIds(IEnumerable<double> values) => values.Where(x => double.IsFinite(x) && x >= 0).Select(Math.Truncate).Distinct().OrderBy(x => x);
    private static bool SameRecipe(JsonObject left, JsonObject right) => J.Num(left["foodId"]) == J.Num(right["foodId"]) && J.Num(left["recipeId"]) == J.Num(right["recipeId"])
        && NormalizedIds(J.Numbers(left["extraIngredientIds"])).SequenceEqual(NormalizedIds(J.Numbers(right["extraIngredientIds"])));
    private static void CopyPolicy(JsonObject target, JsonObject policy) { foreach (var (key, value) in policy) target[key] = J.Clone(value); }
}
