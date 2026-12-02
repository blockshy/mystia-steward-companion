using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.Support;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using System.Text.RegularExpressions;
using MystiaStewardCompanion.Contracts;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Application;

/// <summary>
/// 业务查询组合根。所有上下文来自宿主冻结值，外部页面只选择地点、客人和标签；
/// 同一订单结果同时供展示、自动化和游戏辅助消费，页面是否打开不会改变执行主方案。
/// </summary>
public static class BusinessQueries
{
    /// <summary>
    /// 将当前帧的经营代次和特殊目标修订绑定到普通订单目标。候选选择本身没有执行权，只有本方法确认
    /// 快照内存在唯一、完整且仍未结算的订单身份后，目标才可同时供详情、调度和游戏辅助使用。
    /// 返回独立副本；旧结果、重复订单或缺失身份绝不通过重新盖章取得当前目标资格。
    /// </summary>
    public static JsonObject BindCurrentNormalTargets(JsonObject result, JsonObject snapshot)
    {
        var bound = Obj(Clone(result));
        bound["normalExecutionTargets"] = BindNormalTargetRows(result["normalExecutionTargets"], snapshot);
        return bound;
    }

    /// <summary>
    /// 仅复制并重绑当前普客执行目标。宿主可同时保留冻结的推荐结果引用，无需为了这一小组目标
    /// 复制所有稀客配方与展示行；本方法不修改输入，返回的数组及其子节点由调用方独立拥有。
    /// 身份、重复目标、经营代次和特殊营业检查与完整 JSON 入口共用，不能通过复用跳过校验。
    /// </summary>
    public static JsonArray BindNormalTargetRows(JsonNode? selectionsNode, JsonObject snapshot)
    {
        var orders = Objects(Obj(snapshot["normalBusiness"])["orders"])
            .GroupBy(OrderIdentityAndSorting.NormalKey).ToDictionary(group => group.Key, group => group.ToArray());
        var selections = Objects(selectionsNode).ToArray();
        var duplicateKeys = selections.GroupBy(item => Str(item["orderKey"]))
            .Where(group => group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var targets = new JsonArray();
        foreach (var selection in selections)
        {
            var row = Obj(Clone(selection));
            if (selection["target"] is not JsonObject target) { targets.Add(row); continue; }
            var key = Str(selection["orderKey"]);
            var valid = !duplicateKeys.Contains(key) && orders.TryGetValue(key, out var matches) && matches.Length == 1;
            var order = valid ? orders[key][0] : null;
            valid = valid && order != null && !Bool(order["hasEvaluated"])
                && SafeInteger(order["orderLifecycleSequence"]) && Num(order["orderLifecycleSequence"]) > 0
                && Integer(order["deskCode"]) && Num(order["deskCode"]) >= 0
                && Regex.IsMatch(Str(order["traceId"]), @"^N-[0-9]{1,16}$")
                && Regex.IsMatch(Str(order["orderKey"]), @"^ptr:[0-9a-f]{1,16}$")
                && Regex.IsMatch(Str(order["orderKey"])[4..], "[1-9a-f]")
                && Integer(order["foodId"]) && Integer(order["beverageId"])
                && Num(target["matchFoodId"], -1) == Num(order["foodId"])
                && Num(target["matchBeverageId"], -1) == Num(order["beverageId"])
                && SafeInteger(snapshot["nightBusinessGeneration"]) && Num(snapshot["nightBusinessGeneration"]) > 0;
            if (!valid)
            {
                row["target"] = null;
                row["message"] = "普通订单身份或经营代次已变化，等待当前快照重新选择执行目标。";
            }
            else
            {
                var next = Obj(Clone(target));
                foreach (var field in SpecialBusinessRules.BuildWirePolicy(snapshot["specialBusiness"],
                    Str(order!["specialBusinessRole"]), Num(snapshot["nightBusinessGeneration"]))) next[field.Key] = Clone(field.Value);
                row["target"] = next;
            }
            targets.Add(row);
        }
        return targets;
    }

    /// <summary>
    /// 宿主已物化并冻结输入时使用的同步只读入口，避免每次经营观察都复制完整目录/运行时树。
    /// 返回视图只能在当前同步编码和求解段内使用；旧BuildOrderPayload继续返回独立可变值树。
    /// </summary>
    public static OrderRecommendationInput BuildOrderInput(JsonObject snapshot, JsonObject data, JsonObject preferences,
        JsonObject customRecipes, JsonArray rejectedRecipeKeys)
        => new(snapshot, data, preferences, customRecipes, rejectedRecipeKeys);

    public static JsonObject BuildOrderPayload(JsonObject snapshot, JsonObject data, JsonObject preferences,
        JsonObject customRecipes, JsonArray rejectedRecipeKeys)
    {
        var payload = Object(
        ("orders", Obj(snapshot["nightBusiness"])["orders"] ?? new JsonArray()),
        ("normalOrders", Obj(snapshot["normalBusiness"])["orders"] ?? new JsonArray()),
        ("activeRareGuests", Obj(snapshot["nightBusiness"])["activeRareGuests"] ?? new JsonArray()),
        ("runtime", snapshot["recommendationState"]), ("specialBusiness", snapshot["specialBusiness"]),
        ("customRecipes", customRecipes), ("preferences", preferences), ("data", data),
        ("specialBusinessRejectedRecipeKeys", rejectedRecipeKeys),
        ("includeNormalOrderDetails", true), ("includeNormalExecutionTargets", true), ("usage", "display"));
        // 等待条是不断变化的只读观察，不影响料理/酒水需求或候选资格。Object已创建独立树，
        // 在此剔除而不修改原始快照，使宿主完整payload缓存继续命中；自动恢复仍读取最新现场值。
        foreach (var field in new[] { "orders", "normalOrders" })
            foreach (var order in Objects(payload[field])) order.Remove("patienceRemainingRatio");
        return payload;
    }

    /// <summary>在服务端权威上下文中执行只读页面查询，缺失输入时返回明确空结果。</summary>
    public static JsonObject EvaluatePage(JsonObject query, JsonObject snapshot, JsonObject data, JsonObject preferences,
        JsonObject customRecipes, OrderCandidateCache? cache = null)
    {
        cache ??= new OrderCandidateCache();
        query = BusinessProtocol.ValidatePageQuery(query);
        // 页面缓存只保存纯展示结果。原生厨具的忙闲、位置、对象身份和诊断文字不参与下面的页面计算，
        // 不能把整份运行时快照作为键，否则每次观察都会新建一个最终投影并挤占经营订单的缓存。
        // 这里完整保留两类页面实际消费的派生集合/上下文；库存、锁定类型、流行标签和预算策略等仍会失效。
        // 实际求解继续接收原始输入，宿主也仍逐次验证输入版本、来源和权限，不由缓存命中取得当前资格。
        var runtime = snapshot["recommendationState"];
        var sets = Cookers.BuildRuntimeSets(runtime, data);
        if (sets == null || Str(data["source"]) != "runtime")
            return cache.Page(Object(("query", query)), () => Empty(query));
        var normal = Str(query["kind"]) == "normal";
        var context = normal ? RegionContext(Obj(runtime), sets, preferences, data)
            : RuntimeRecommendationSupport.BuildRecommendationRuntimeContext(Obj(runtime), sets, preferences, data);
        // 手动页没有正在消费的桌位和桌资。此页的库存与实际生效的资源排除仍进键，
        // 自动化步骤、并发、游戏辅助、经营权重开关等配置不能引发相同页面重新求解。
        if (!normal) context.Remove("budgetPolicy");
        var input = Object(("query", query), ("context", context), ("data", data));
        if (!normal)
        {
            input["sortProfile"] = Clone(preferences["recommendationSortProfile"]);
            input["customRecipes"] = Clone(customRecipes);
        }
        var page = cache.Page(input, () => EvaluatePageCore(query, context, data,
            preferences["recommendationSortProfile"], customRecipes, cache));
        if (!normal) OrderRecommendationService.LimitRecipeChoices(Arr(page["recipes"]), 8,
            Num(preferences["recipeVariantLimitPerBase"], double.PositiveInfinity));
        return page;
    }

    /// <summary>
    /// 地区榜按可供给的基础菜、酒水和标签覆盖生成。只纳入实际消费的资源及厨具过滤，
    /// 同一份上下文同时驱动地区计算与缓存，使排除项修改立即可见。
    /// </summary>
    private static JsonObject RegionContext(JsonObject runtime, JsonObject sets, JsonObject preferences, JsonObject data)
    {
        var filter = Bool(preferences["filterMissingCookers"]);
        var exclude = preferences["recommendationExclusions"];
        var blocked = Numbers(sets["unavailableIngredientIds"]).Concat(Numbers(exclude?["excludedIngredientIds"]));
        var drinks = Numbers(sets["beverageIds"]).Except(Numbers(exclude?["excludedBeverageIds"]));
        var context = Object(("availableRecipeIds", sets["recipeIds"]), ("availableBeverageIds", Array(drinks)),
            ("disabledIngredientIds", Array(blocked.Distinct().OrderBy(id => id))), ("popularFoodTag", runtime["popularFoodTag"]),
            ("popularHateFoodTag", runtime["popularHateFoodTag"]), ("famousShopEnabled", runtime["famousShopEnabled"]),
            ("tagPriorityRules", data["tagPriorityRules"]));
        // 已确认的经营锁定沿用推荐统一语义。途中的未知摆放不能被解释成“全部厨具缺失”。
        if (Bool(sets["hasCookerSnapshot"]) && (filter || Arr(sets["runtimeUnavailableCookerNames"]).Count != 0))
            context["regionCookerNames"] = Cookers.BuildRecommendationCookerNameSet(sets, filter);
        return RecommendationEngine.CopyPopularityContext(runtime, context);
    }

    /// <summary>生成页面纯展示投影；所有高成本配对和排序都位于完整输入缓存内。</summary>
    private static JsonObject EvaluatePageCore(JsonObject query, JsonObject candidateContext, JsonObject data,
        JsonNode? sortProfile, JsonObject customRecipes, OrderCandidateCache cache)
    {
        var kind = Str(query["kind"]);
        if (kind == "normal")
        {
            var options = Object(("data", data), ("place", query["selectedPlace"]), ("context", candidateContext));
            return Object(("kind", kind), ("recipes", Array(RecommendationEngine.BuildNormalFoodRecommendations(options).Take(8))),
                ("beverages", Array(RecommendationEngine.BuildNormalBeverageRecommendations(options).Take(8))));
        }
        var customer = Objects(data["rareCustomers"]).SingleOrDefault(item => Num(item["id"]) == Num(query["customerId"], -1));
        var foodTag = Str(query["foodTag"]); var beverageTag = Str(query["beverageTag"]);
        if (customer == null || foodTag.Length == 0 || beverageTag.Length == 0) return Empty(query);
        var demand = Object(("type", "rare-tag-order"), ("customer", customer), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag));
        var foods = cache.Food(data, demand, candidateContext);
        var custom = CustomRecipes.BuildCustomFoodCandidates(Object(("customRecipes", customRecipes), ("data", data),
            ("customer", customer), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag), ("context", candidateContext)));
        foods = CustomRecipes.MergeCustomFoodCandidates(foods, custom);
        var beverages = cache.Beverage(data, demand, candidateContext);
        var rowOptions = Object(("limit", 8), ("sortProfile", sortProfile));
        var result = Object(("kind", kind), ("recipes", OrderRecommendationService.ManualRecipeChoices(foods, beverages, sortProfile)),
            ("beverages", OrderRecommendationService.DeriveBeverageRowsFromCandidates(beverages, foods, rowOptions)));
        // 查询不指向任何现场桌位。共用同一轮生成的候选，不能从独立排行拼接、读取别桌资金或授予执行资格。
        if (Bool(query["includeDisplayPlans"]))
            result["displayPlans"] = OrderRecommendationService.BuildManualRarePlans(customer, demand, candidateContext,
                foods, beverages, sortProfile);
        return result;
    }
    /// <summary>无完整输入时也返回请求的只读结果形状，供界面区分空方案与尚未返回的结果。</summary>
    private static JsonObject Empty(JsonObject query)
    {
        var result = Object(("kind", query["kind"]), ("recipes", new JsonArray()), ("beverages", new JsonArray()));
        if (Bool(query["includeDisplayPlans"])) result["displayPlans"] = new JsonArray();
        return result;
    }
}
