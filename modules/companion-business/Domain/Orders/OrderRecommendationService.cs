using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using MystiaStewardCompanion.Business.Domain.Support;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

/// <summary>
/// 订单推荐的纯业务入口。快照、目录、自定义配方和设置构成完整输入；输出同时包含主执行方案、
/// 展示行、阻断诊断和普通订单目标，保证展示与自动化不各自重新选优。缓存由宿主按完整输入签名维护。
/// </summary>
public static partial class OrderRecommendationService
{
    /// <summary>兼容原订单 Worker 的 payload/result 形状；结果不含游戏对象和客户端状态。</summary>
    public static JsonObject Evaluate(JsonObject payload, OrderCandidateCache? cache = null)
        => Evaluate(new OrderRecommendationInput(payload), cache);

    /// <summary>读取宿主本次同步调用借用的冻结输入；与公开JSON入口共用完整选择和独立输出。</summary>
    public static JsonObject Evaluate(OrderRecommendationInput payload, OrderCandidateCache? cache = null)
    {
        cache ??= new OrderCandidateCache();
        var result = BuildRareRecommendations(payload, cache); var normal = OrderIdentityAndSorting.SortNormal(Objects(payload["normalOrders"])).ToArray();
        var includeDetails = Bool(payload["includeNormalOrderDetails"]); var includeTargets = Bool(payload["includeNormalExecutionTargets"]);
        var details = new JsonArray(); var targets = new JsonArray();
        foreach (var order in normal)
        {
            var needsTarget = includeTargets && !Bool(order["hasEvaluated"]);
            if (!includeDetails && !needsTarget) continue;
            // 详情与自动化消费同一次纯选择，不能在缓存满载或拒绝存储大条目时各冷算一遍。
            // 已评价订单仍可生成详情，但不生成执行目标；两种输出的旧开关语义保持不变。
            var selection = NormalTargetSelector.SelectOrder(payload, order, cache, includeDetails);
            if (includeDetails) details.Add(BuildNormalDetailFromSelection(payload, order, selection));
            if (needsTarget) targets.Add(Object(("orderKey", OrderIdentityAndSorting.NormalKey(order)),
                ("target", selection["target"]), ("message", selection["message"])));
        }
        result["normalOrderDetailPlans"] = details; result["normalExecutionTargets"] = targets;
        return result;
    }

    public static JsonObject BuildRareRecommendations(JsonObject payload, OrderCandidateCache? cache = null)
        => BuildRareRecommendations(new OrderRecommendationInput(payload), cache);

    private static JsonObject BuildRareRecommendations(OrderRecommendationInput payload, OrderCandidateCache? cache)
    {
        cache ??= new OrderCandidateCache();
        var recommendations = new JsonArray(); var issues = new JsonArray(); var result = Object(("recommendations", recommendations), ("recommendationIssues", issues));
        // Object 会复制节点，因此后续直接从返回树取得要填充的数组。
        recommendations = Arr(result["recommendations"]); issues = Arr(result["recommendationIssues"]);
        var preferences = Obj(payload["preferences"]); var special = payload["specialBusiness"]; var data = Obj(payload["data"]);
        var orders = OrderIdentityAndSorting.SortRare(Objects(payload["orders"])).ToArray();
        // 没有稀客订单时结果明确为空，无需构造库存集合、复制目录或生成缓存键。
        // 普客计算仍由Evaluate在此函数返回后独立执行，不用稀客状态替普客判定可用性。
        if (orders.Length == 0) return result;
        if (payload["runtime"] is not JsonObject runtime)
        { foreach (var o in orders) issues.Add(Object(("order", o), ("message", "运行时推荐数据暂不可用。"))); return result; }
        if (!RecommendationEngine.IsPopularityContextAvailable(runtime))
        { foreach (var o in orders) issues.Add(Object(("order", o), ("message", RecommendationEngine.PopularityUnavailableMessage))); return result; }
        var sets = RuntimeRecommendationSupport.BuildRuntimeSets(runtime, data); if (sets == null) return result;
        var sharedContext = RuntimeRecommendationSupport.BuildRecommendationRuntimeContext(runtime, sets, preferences, data);
        NightCookingRules.Apply(sharedContext, runtime, data, !Bool(special?["active"]), NightRecommendationModules.Read(preferences));
        RecommendationEngine.ApplyCookerPreferences(sharedContext, preferences["recommendationSortProfile"]);
        if (Bool(sharedContext["nightRulesUnavailable"]))
        { foreach (var order in orders) issues.Add(Object(("order", order), ("message", NightCookingRules.Unavailable))); return result; }
        var rejected = Bool(Obj(special)["active"]) && Bool(Obj(special)["challengeTypeAvailable"]) && Str(Obj(special)["challengeType"]) == SpecialBusinessRules.WackyChallenge ? Strings(payload["specialBusinessRejectedRecipeKeys"]).ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
        var automation = Str(payload["usage"]) == "automation"; var rowLimit = automation ? 4 : 20; var planLimit = automation ? 32 : 80;
        var custom = Obj(payload["customRecipes"]);
        // 纯投影键只保存下方计算闭包真正读取的组件，而不是原始快照参数袋。物理厨具的忙闲、
        // 指针、网格位置以及特殊经营观察时间属于当前执行事实：它们仍使宿主帧失效并重新验证
        // 动作许可，但在候选资源集合/业务规则不变时，不能迫使每桌重新进行相同的组合搜索。
        // candidateContext 已完整投影目录可用性、库存、流行标签、排除、厨具限制和预算策略；
        // 每单的 customer/demand/rule/sort/planning 与精确预算仍在下方单独加入缓存键。
        // 无方案诊断另读取真实摆放/可用/锁定厨具名称，不能只保留 context 中的筛选名称集合。
        var signatureContext = Obj(Clone(sharedContext));
        NormalizeProjectionIngredientPressure(signatureContext);
        string sharedSignature;
        using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateKey))
            sharedSignature = OrderRecommendationInput.EncodeClonedFields(("data", data), ("candidateContext", signatureContext),
                ("customRecipes", custom), ("sortProfile", preferences["recommendationSortProfile"]),
                ("rowLimit", JsonValue.Create(rowLimit)), ("planLimit", JsonValue.Create(planLimit)),
                ("rejectedRecipeKeys", Array(rejected.OrderBy(value => value, StringComparer.Ordinal))),
                ("diagnosticCookers", Object(("placedCookerNames", sets["placedCookerNames"]),
                    ("usableCookerNames", sets["usableCookerNames"]),
                    ("runtimeUnavailableCookerNames", sets["runtimeUnavailableCookerNames"]))));
        var activeGuests = Objects(payload["activeRareGuests"]).ToArray();
        foreach (var order in orders)
        {
            using var selectionMeasurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.Selection);
            var customer = FindCustomer(order, data); var foodTag = Str(order["foodTag"]).Trim(); var beverageTag = Str(order["beverageTag"]).Trim();
            if (customer == null) { issues.Add(Object(("order", order), ("message", "无法把该稀客映射到本地稀客数据。"))); continue; }
            if (foodTag.Length == 0 || beverageTag.Length == 0) { issues.Add(Object(("order", order), ("message", "该点单缺少料理 Tag 或酒水 Tag。"))); continue; }
            // 先用当前订单验证任务身份、权限、特殊营业和预算，再缓存纯计算输入。
            // 桌号/trace/lifecycle本身不会改变料理组合，同需求新订单可复用计算；它们仍用于上方
            // 当前订单排序、下面任务身份验证、最终order投影及主线程写入门禁，绝不复用执行许可。
            var budget = BudgetContext(order, activeGuests);
            var rule = SpecialBusinessRules.BuildOrderRule(special, Str(order["specialBusinessRole"])); var target = Str(Obj(rule["foodTarget"])["enforcement"]) == "none" ? null : rule["foodTarget"];
            var candidateContext = sharedContext;
            var servedDrink = sharedContext["nightCookerModels"] != null && Bool(order["hasServedBeverage"]);
            var servedFood = sharedContext["nightCookerModels"] != null && Bool(order["hasServedFood"]);
            JsonArray foodTags = new(), drinkTags = new();
            if (servedDrink && !TryReadServedItem(order, data, false, out drinkTags)
                || servedFood && !TryReadServedItem(order, data, true, out foodTags))
            {
                recommendations.Add(PendingServedItem(order, customer, "已送菜酒的实际编号或成品标签尚未完整读取，等待确认后再推荐。"));
                continue;
            }
            if (servedFood && (Count(rule, "requiredExtraIngredientIds") > 0 || Count(rule, "forbiddenExtraIngredientIds") > 0))
            {
                recommendations.Add(PendingServedItem(order, customer, "当前挑战需要核验加料明细，无法仅凭已上桌成品的标签产生新的执行搭配。"));
                continue;
            }
            var independent = Str(rule["yuyukoProgressEvaluationMode"]) == "story-level-sum" || Bool(rule["preferKoishiDamage"]);
            var hasSparrowMark = servedFood && Numbers(order["servedFoodTagIds"]).Contains(-30)
                && !Numbers(sharedContext["nightEffectIds"]).Contains(141);
            var servedModel = NullableNumber(order["servedFoodCookerId"]);
            var possibleSong = servedModel == null || servedModel >= 0 && NightCookingRules.Profile(sharedContext, (int)servedModel.Value).Behavior is "SparrowSeries" or "unknown";
            if (hasSparrowMark && !Bool(sharedContext["nightStandardEvaluation"]) && !independent && possibleSong)
            {
                recommendations.Add(PendingServedItem(order, customer, "已上桌料理带夜雀标记，当前挑战阶段无法确认其对评价的影响。"));
                continue;
            }
            var (noReorder, overrideReorder) = sharedContext["nightReorderModifiers"] == null
                ? (false, false) : NightCookerEvaluation.ReorderGate(order);
            if (sharedContext["nightCookerModels"] != null && (independent || servedDrink || servedFood || noReorder || overrideReorder))
            {
                // 剧情幽幽子按等级和推进，恋恋破防本体按等级伤害表推进。原点单及阶段门禁仍然适用，
                // 雀之歌改变普通评价却不会改变这两条推进公式，同型号独锅应能接单。
                candidateContext = Obj(Clone(candidateContext));
                if (overrideReorder) candidateContext["nightReorderOverride"] = true;
                if (noReorder) candidateContext["nightNoReorder"] = true;
                if (noReorder && NightCookerEvaluation.ForcedNextOrder(order)) candidateContext["nightForcedNextOrder"] = true;
                if (independent) candidateContext["nightIndependentChallengeScore"] = true;
                if (servedDrink)
                {
                    candidateContext["nightServedBeverageId"] = Clone(order["servedBeverageId"]);
                    candidateContext["nightServedBeverageTags"] = drinkTags;
                }
                if (servedFood)
                {
                    if (Bool(order["servedFoodHasReorderPoison"])) candidateContext["nightServedReorderPoison"] = true;
                    candidateContext["nightServedFoodId"] = Clone(order["servedFoodId"]);
                    candidateContext["nightServedFoodTags"] = foodTags;
                    candidateContext["nightServedFoodHasSparrowMark"] = hasSparrowMark;
                    candidateContext["nightServedFoodCookerId"] = Clone(order["servedFoodCookerId"]);
                    if (Bool(candidateContext["nightStandardEvaluation"]) && hasSparrowMark && possibleSong)
                        candidateContext["nightEvaluationOrder"] = true;
                }
            }
            var demand = NormalTargetSelector.Demand(customer, foodTag, beverageTag, target);
            var sort = BuildSortContext(special, rule, order, foodTag, beverageTag, Bool(preferences["missionRecipePriorityEnabled"]));
            var planning = Bool(rule["preferKoishiDamage"])
                ? Object(("remainingBudget", Obj(budget)["remainingBudget"] ?? order["fund"]), ("remainingScore", KoishiEvaluation.RemainingScore(special)),
                    ("remainingOrderCount", order["remainingOrderCount"]), ("levelToDamage", Obj(special)["wackyKoishiLevelToDamage"]))
                : null;
            var semanticInput = Object(("customer", customer), ("demand", demand), ("rule", rule),
                ("sort", sort), ("planning", planning));
            if (overrideReorder) semanticInput["nightReorderOverride"] = true;
            if (noReorder) semanticInput["nightNoReorder"] = true;
            if (Bool(candidateContext["nightForcedNextOrder"])) semanticInput["nightForcedNextOrder"] = true;
            if (Bool(candidateContext["nightServedReorderPoison"])) semanticInput["nightServedReorderPoison"] = true;
            if (servedDrink || servedFood)
                foreach (var field in new[] { "nightServedBeverageId", "nightServedBeverageTags", "nightServedFoodId",
                    "nightServedFoodTags", "nightServedFoodHasSparrowMark", "nightServedFoodCookerId" })
                    if (candidateContext.ContainsKey(field)) semanticInput[field] = Clone(candidateContext[field]);
            var projection = cache.Recommendation(sharedSignature, semanticInput, budget, () =>
            {
            // 已确认的特殊任务目标必须保留其成品语义，不能因没有普通配方而默默改送其他料理。
            // 专项候选为空仅阻止此订单的料理方案；其他订单仍独立生成推荐。
            var darkCuisine = Str(sort["missionProductKind"]) == "dark-cuisine";
            // 标准候选命中后只解码不可变值图，内部筛选读取轻量视图；完整目录/条件仅在
            // 方案和展示行的物化边界恢复。特殊成品和自定义来源仍走原有完整JSON语义。
            var foodViews = darkCuisine || servedFood ? null : cache.FoodValues(data, demand, candidateContext,
                Object(("requiredExtraIngredientIds", rule["requiredExtraIngredientIds"]), ("forbiddenExtraIngredientIds", rule["forbiddenExtraIngredientIds"]))).CreateSearchViews();
            Func<JsonObject, JsonObject>? materializeFood = foodViews == null ? null : foodViews.Materialize;
            var generated = servedFood ? RecommendationEngine.ServedFoodCandidates(data, demand, candidateContext)
                : darkCuisine ? RecommendationEngine.BuildDarkCuisineCandidates(data, demand, candidateContext)
                : foodViews!.Rows;
            var beverages = Objects(cache.Beverage(data, NormalTargetSelector.Demand(customer, foodTag, beverageTag), candidateContext)).ToArray();
            var customs = darkCuisine || servedFood ? new JsonArray() : CustomRecipes.BuildCustomFoodCandidates(Object(("customRecipes", custom), ("data", data), ("customer", customer), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag), ("specialFoodTarget", target), ("requiredExtraIngredientIds", rule["requiredExtraIngredientIds"]), ("forbiddenExtraIngredientIds", rule["forbiddenExtraIngredientIds"]), ("context", candidateContext)));
            var merged = darkCuisine || servedFood ? Objects(generated).ToArray() : CustomRecipes.MergeCustomFoodCandidateReferences(generated, customs).ToArray();
            var foods = merged.Where(f => FoodAllowed(f, rule, rejected, foodTag) && NightCookingRules.CanServeFood(f, candidateContext)).ToArray();
            if (candidateContext["nightCookerModels"] != null)
                beverages = beverages.Where(b => OrderDisplayStock.HasBeverage(candidateContext, Num(b["beverage"]?["id"]))).ToArray();
            beverages = beverages.Where(b => Str(rule["blockingReason"]).Length == 0 && ((!Bool(rule["requiresBaseOrderMatch"]) && !Bool(rule["requiresHighEvaluation"])) || Bool(b["meetsRequiredBeverage"]))).ToArray();
            var context = Obj(Clone(candidateContext)); context["budget"] = Clone(budget);
            var planContext = Obj(Clone(context)); if (Bool(rule["preferKoishiDamage"])) planContext["budgetPolicy"] = "warn";
            var mission = MissionPair(foods, beverages, planContext["budget"], Str(planContext["budgetPolicy"]), sort);
            var executionFoods = ExecutionCandidates(foods, beverages, true, planContext["budget"], Str(planContext["budgetPolicy"]), sort, mission?.Food);
            var executionBeverages = ExecutionCandidates(beverages, foods, false, planContext["budget"], Str(planContext["budgetPolicy"]), sort, mission?.Beverage);
            var timeWeight = Num(planContext["nightCookTimeWeight"]);
            var reorderWeight = Num(planContext["nightReorderWeight"]);
            Dictionary<JsonObject, double?>? foodTimes = null, foodChances = null;
            if (timeWeight != 0 || reorderWeight != 0)
            {
                var evaluations = foods.ToDictionary(f => f, f => new NightCookerEvaluation(planContext, f, rare: true));
                var times = evaluations.Values.SelectMany(value => value.ReachableTimes()).ToArray();
                var span = times.Length > 0 ? (times.Min(), times.Max()) : (0d, 0d);
                foreach (var value in evaluations.Values) value.Rank(span);
                foodTimes = evaluations.ToDictionary(p => p.Key, p => p.Value.PreferredTime(true));
                foodChances = evaluations.ToDictionary(p => p.Key, p => p.Value.PreferredChance(true));
                if (evaluations.Values.Any(value => value.Poisoned))
                {
                    var allowedDrinks = beverages.Where(b => NormalTargetSelector.NoHardFailures(b)).ToArray();
                    var milk = allowedDrinks.Where(b => Num(b["beverage"]?["id"]) == 24).ToArray();
                    var others = allowedDrinks.Except(milk).ToArray();
                    var milkBudget = PairEligibility(milk, true, planContext["budget"], Str(planContext["budgetPolicy"]));
                    var otherBudget = PairEligibility(others, true, planContext["budget"], Str(planContext["budgetPolicy"]));
                    double Metric(double? seconds, double? chance) =>
                        (seconds.HasValue && span.Item1 != span.Item2 ? RecommendationEngine.CookTimeScore(seconds.Value,
                            span, timeWeight > 0, Math.Abs(timeWeight)) : 0) + reorderWeight * (chance ?? 0);
                    foreach (var (food, evaluation) in evaluations.Where(p => p.Value.Poisoned))
                    {
                        // 料理行和预选要使用同一可承担搭配的一口锅，不能把牛奶的续单收益
                        // 与必离桌搭配下较快的锅合算成一个实际无法取得的方案。
                        var exitTime = evaluation.PreferredTime(false);
                        var exitChance = evaluation.PreferredChance(false);
                        if (milk.Length == 0 || !milkBudget(food) || others.Length > 0 && otherBudget(food) &&
                            Metric(exitTime, exitChance) > Metric(foodTimes[food], foodChances[food]))
                        { foodTimes[food] = exitTime; foodChances[food] = exitChance; }
                    }
                    // 牛奶可能在旧的 16 杯执行窗口外，仍要经过完整配对的标签、预算与挑战检查。
                    if (reorderWeight != 0) executionBeverages = executionBeverages.Concat(milk).Distinct().ToArray();
                }
                var canPair = PairEligibility(beverages, true, planContext["budget"], Str(planContext["budgetPolicy"]));
                var eligible = foods.Where(f => NormalTargetSelector.NoHardFailures(f) && canPair(f)).ToArray();
                // 原预算与硬门禁始终优先。为厨时和续单各保留窗口代表，避免偏好生效之前就按旧分淘汰。
                foreach (var metric in new[] { (timeWeight, foodTimes), (reorderWeight, foodChances) })
                {
                    if (metric.Item1 == 0) continue;
                    var ranked = eligible.Where(f => metric.Item2[f].HasValue)
                        .OrderByDescending(f => metric.Item1 * metric.Item2[f]!.Value);
                    executionFoods = executionFoods.Concat(ranked.DistinctBy(f => Num((f["productionRecipe"] ?? f["recipe"])?["recipeId"]))
                        .Take(24)).Distinct().ToArray();
                }
            }
            if (Bool(planContext["nightEvaluationOrder"]))
            {
                // 传统 24/16 窗口偏向原点单。补入按当晚评价优势排列的少量代表，使窗口外的保底酒、保底菜
                // 和夜雀喜好组合也能进入同一配对器；不能为每种型号复制菜酒矩阵。
                executionFoods = AddNightCandidates(executionFoods, foods, demand, planContext, true);
                executionBeverages = AddNightCandidates(executionBeverages, beverages, demand, planContext, false);
            }
            // 输入候选直接借用，不再为了参数袋复制一次两侧目录。轻量搜索保留完整范围、
            // 特殊规则及任务首项查找，只给最终展示的 32/80 项建立完整 JSON。
            var planOptions = Object(("customer", customer), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag),
                ("context", planContext), ("specialFoodTarget", target), ("sortProfile", preferences["recommendationSortProfile"]), ("sortContext", sort));
            var selected = RecommendationEngine.SelectRareOrderPlanValues(planOptions, executionFoods, executionBeverages,
                planLimit, rule, true, p => SafePlanValue(p, rule), planning, materializeFood: materializeFood);
            var execution = selected.Plans.Select(p => AddReasons(p.Materialize(), rule, sort, planning)).ToArray();
            JsonObject[] raw = System.Array.Empty<JsonObject>(), safe = System.Array.Empty<JsonObject>();
            if (execution.Length == 0)
            {
                // 无方案时才恢复完整矩阵解释。诊断仍沿用全部 raw/safe 阶段，不能把剪枝后的空集
                // 误报成“没有候选”；正常经营热路径不支付这些只在阻断时展示的值树分配。
                var diagnosticOptions = Obj(Clone(planOptions)); diagnosticOptions["data"] = Clone(data);
                diagnosticOptions["foodCandidates"] = materializeFood == null ? Array(executionFoods)
                    : new JsonArray(executionFoods.Select(food => (JsonNode?)materializeFood(food)).ToArray());
                diagnosticOptions["beverageCandidates"] = Array(executionBeverages);
                raw = Objects(RecommendationEngine.BuildRareOrderPlansFromCandidates(diagnosticOptions)).Select(p => AddReasons(p, rule, sort, planning)).ToArray();
                selected.Work.Visited += selected.Work.Total;
                selected.Work.Materialized += raw.Length;
                safe = FilterPlans(raw, rule).ToArray();
                var mode = Str(rule["yuyukoProgressEvaluationMode"]);
                if (mode != "none") safe = YuyukoEvaluation.SortPlanReferences(safe, mode).ToArray();
                else if (Bool(rule["preferYuyukoPositiveSpell"])) safe = YuyukoEvaluation.SortPlanReferences(safe, "none", true).ToArray();
                else if (Bool(rule["preferKoishiDamage"])) safe = safe.OrderByDescending(p => KoishiEvaluation.PlanScore(p, planning!)).ThenBy(p => Num(p["estimatedPrice"])).ToArray();
            }
            cache.RecordPlanSearch(selected.Work.Total, selected.Work.Visited, selected.Work.Pruned, selected.Work.Materialized);
            var primary = execution.FirstOrDefault();
            var recipeRows = DeriveRows(foods, beverages, true, budget, Str(context["budgetPolicy"]), sort, preferences["recommendationSortProfile"], rowLimit, rowLimit, materializeFood, foodTimes, foodChances, retainVariantChoices: true);
            var beverageRows = DeriveRows(beverages, foods, false, budget, Str(context["budgetPolicy"]), sort, preferences["recommendationSortProfile"], rowLimit, double.PositiveInfinity);
            var diagnostic = execution.Length == 0 ? BlockedDiagnostic(data, demand, context, sets, generated, merged, foods, beverages, raw, safe, execution, rule) : null;
            var messages = execution.Length > 0 ? System.Array.Empty<string>()
                : (darkCuisine ? new[] { "黑暗料理任务等待可用基底配方、禁忌加料与匹配酒水；不会改送普通料理。" } : diagnostic == null ? System.Array.Empty<string>() : new[] { Str(diagnostic["message"]) })
                    .Concat(SpecialBlockedMessages(raw, safe, rule)).Concat(BlockedPlanMessages(safe, budget, Str(context["budgetPolicy"])));
            // 料理/酒水行与诊断均由本次调用新建且尚无父节点，可直接移交给最终投影。
            // customer、budget以及完整方案仍来自只读输入或raw树，必须显式复制，不能移动其父级。
            // 使用普通JsonObject组装独占的新节点，避免通用Object为这些新数组再深复制一遍。
            AnnotateDisplayBudget(selected.Display, planContext["budget"]?["remainingBudget"],
                Bool(planContext["budget"]?["willPayMoney"], true) && Str(planContext["budgetPolicy"]) != "ignore");
            return new JsonObject
            {
                ["customer"] = Clone(customer),
                ["executionPlans"] = new JsonArray(execution.Take(planLimit).Cast<JsonNode?>().ToArray()),
                ["displayGroups"] = selected.Display?.Groups ?? new JsonArray(),
                ["displayPlans"] = selected.Display?.Plans ?? new JsonArray(),
                ["budget"] = Clone(primary?["budget"] ?? safe.FirstOrDefault(p => p["budget"] != null)?["budget"]),
                ["blockedMessages"] = Array(Unique(messages)),
                ["blockedDiagnostic"] = diagnostic,
                ["recipes"] = new JsonArray(recipeRows.Cast<JsonNode?>().ToArray()),
                ["beverages"] = new JsonArray(beverageRows.Cast<JsonNode?>().ToArray()),
            };
            });
            // 旧版调用者仍会读取扁平榜，按其保存的同菜上限裁剪独立返回副本；分组和执行方案共享同一缓存。
            ProjectPrimary(projection, rowLimit, Num(preferences["recipeVariantLimitPerBase"]), sort);
            // 当前订单始终来自本轮输入，缓存命中不能延长输入版本或改变后续主线程许可检查。
            projection["order"] = Clone(order); recommendations.Add(projection);
        }
        return result;
    }

    /// <summary>
    /// 只为已发布的真实菜酒搭配补充超额提示。合价沿用该组合已有的估价；免费、不付款、
    /// 预算未知或忽略预算时不标超额。该展示步骤不参与执行方案的筛选、排序或预算扣减。
    /// </summary>
    private static void AnnotateDisplayBudget(OrderDisplayResult? display, JsonNode? funds, bool compare)
    {
        if (!compare || display == null || KoishiEvaluation.NonNegativeInt(funds) is not double remaining) return;
        var legacyPairs = Objects(display.Groups).SelectMany(dish => Objects(dish["variants"]))
            .SelectMany(method => Objects(method["beverages"]));
        foreach (var pair in legacyPairs.Concat(Objects(display.Plans)))
        {
            if (NullableNumber(pair["estimatedPrice"]) is double price && DisplayOverBudget(price, remaining) is double excess)
                pair["overBudget"] = excess;
        }
    }

    /// <summary>所有套餐共用同一预算边界。已知标价正好等于这桌余额时不产生超额提示。</summary>
    private static double? DisplayOverBudget(double price, double remaining) => price > remaining ? price - remaining : null;

    /// <summary>
    /// 仅在纯推荐/目标投影的私有缓存键中合并资源压力等价的数量，不修改真实输入或返回库存。
    /// </summary>
    /// <remarks>
    /// 普通加料搜索与自定义配方都仅以 quantity == -1 ? 0 : max(0, 5 - quantity)
    /// 消费食材数量；数量本身不进入该投影，实际可用性仍由完整 availableIngredientIds 等
    /// 集合决定。因此 20→19 及 -1 与 >=5 的压力相同，不应每次扣料都重做所有桌的搜索。
    /// 此处接收刚复制的私有键上下文，数量键已经经过 BuildRuntimeSets 的原有规范化；
    /// 不能修改实际 candidateContext、runtime 或求解参数。低于5、缺失、非数值原样保留，
    /// 酒水数量、可用集合、预算、厨具、规则及配置全部保留。
    /// 这不是执行缓存：最终订单、当前库存和动作许可继续由当前帧绑定并在主线程复核。
    /// </remarks>
    internal static void NormalizeProjectionIngredientPressure(JsonObject keyContext)
    {
        if (keyContext["ownedIngredientQty"] is not JsonObject quantities) return;
        // 一锅最多五格，倍耗时凑足五格的阈值随实际倍率增加；低于阈值必须保留精确数量。
        var sufficient = 5 * Math.Max(1, Num(keyContext["nightIngredientMultiplier"], 1));
        foreach (var key in quantities.Select(pair => pair.Key).ToArray())
        {
            var quantity = NullableNumber(quantities[key]);
            if (quantity == -1 || quantity >= sufficient) quantities[key] = sufficient;
        }
    }
    private static JsonObject? FindCustomer(JsonObject order, JsonObject data)
    {
        if (SpecialBusinessRules.IsSpecialRole(Str(order["specialBusinessRole"]))) return order["guestId"] == null ? null : NormalTargetSelector.ExactCustomer(data, Num(order["guestId"]));
        var customers = Objects(data["rareCustomers"]).GroupBy(x => Num(x["id"])).Select(x => x.Last()).ToArray();
        return (order["guestId"] == null ? null : customers.FirstOrDefault(c => Num(c["id"]) == Num(order["guestId"]))) ?? customers.FirstOrDefault(c => Str(c["name"]) == Str(order["guestName"]));
    }
    private static JsonObject? BudgetContext(JsonObject order, JsonObject[] guests)
    {
        if (Bool(order["isFreeOrder"])) return null;
        var guest = order["guestId"] == null ? null : guests.FirstOrDefault(g => Num(g["guestId"]) == Num(order["guestId"]));
        guest ??= guests.FirstOrDefault(g => Num(g["deskCode"]) == Num(order["deskCode"]) && Str(g["guestName"]).Trim() == Str(order["guestName"]).Trim());
        var desk = guests.Where(g => Num(g["deskCode"]) == Num(order["deskCode"])).ToArray(); if (guest == null && desk.Length == 1) guest = desk[0];
        var remaining = KoishiEvaluation.NonNegativeInt(guest?["fund"] ?? order["fund"]);
        if (remaining == null && guest?["willPayMoney"] == null && order["willPayMoney"] == null) return null;
        return Object(("remainingBudget", remaining), ("source", guest == null ? "unknown" : "runtime-active-guest"), ("willPayMoney", guest?["willPayMoney"] ?? order["willPayMoney"]));
    }
    private static JsonObject BuildSortContext(JsonNode? special, JsonObject rule, JsonObject order, string food, string beverage, bool missionEnabled)
    {
        var basis = new JsonObject();
        var s = Obj(special); var target = Obj(rule["foodTarget"]); var foodTags = Strings(target["tags"]); var beverageTags = SpecialBusinessRules.NormalizeTags(s["beverageTargetTags"]); var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (Bool(rule["koishiShieldRule"])) basis["specialKoishiShieldRule"] = true;
        if (Bool(s["active"]) && (foodTags.Length > 0 || beverageTags.Length > 0 || Bool(rule["preferHighFoodLevel"]) || Bool(rule["preferHighBeverageLevel"]) || Bool(rule["preferKoishiDamage"]) || Bool(rule["preferYuyukoPositiveSpell"]) || mode != "none"))
        {
            if (foodTags.Length > 0) basis["specialTargetFoodTags"] = Array(foodTags); if (beverageTags.Length > 0) basis["specialTargetBeverageTags"] = Array(beverageTags);
            basis["specialPreferHighFoodLevel"] = Clone(rule["preferHighFoodLevel"]); basis["specialPreferHighBeverageLevel"] = Clone(rule["preferHighBeverageLevel"]); basis["specialPreferDamageLevel"] = Clone(rule["preferKoishiDamage"]); basis["specialPreferYuyukoPositiveSpell"] = Clone(rule["preferYuyukoPositiveSpell"]);
            if (mode != "none") basis["specialYuyukoProgressEvaluationMode"] = mode;
            if (Bool(rule["preferYuyukoPositiveSpell"]) || mode == "retake-tag-order") { basis["specialYuyukoRequiredFoodTag"] = food; basis["specialYuyukoRequiredBeverageTag"] = beverage; }
            basis["specialKoishiRemainingScore"] = JsonValue.Create(Bool(rule["preferKoishiDamage"]) ? KoishiEvaluation.RemainingScore(special) : null);
            basis["specialKoishiRemainingOrderCount"] = JsonValue.Create(Bool(rule["preferKoishiDamage"]) ? KoishiEvaluation.NonNegativeInt(order["remainingOrderCount"]) : null);
            if (Bool(rule["preferKoishiDamage"])) basis["specialKoishiLevelToDamage"] = Clone(s["wackyKoishiLevelToDamage"]);
        }
        if (missionEnabled && !Bool(s["active"])) { var mission = RecommendationEngine.GetVerifiedMissionRecipeSortContext(order); if (mission != null) foreach (var pair in mission) basis[pair.Key] = Clone(pair.Value); }
        return basis;
    }
    private static int Count(JsonObject value, string field) => Arr(value[field]).Count;
    private static double Field(JsonObject value, string owner, string field) => Num(Obj(value[owner])[field]);
    private static string RecipeKey(JsonObject food) => $"{Key(Field(food, "recipe", "id"))}:{string.Join(",", Objects(food["extraIngredients"]).Select(x => Num(x["id"], -1)).Where(x => double.IsFinite(x) && x >= 0).Select(Math.Truncate).Distinct().OrderBy(x => x).Select(Key))}";
    private static IEnumerable<string> Unique(IEnumerable<string> values) => values.Select(x => x.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal);
}
