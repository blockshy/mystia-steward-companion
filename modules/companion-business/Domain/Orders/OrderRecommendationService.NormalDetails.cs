using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

public static partial class OrderRecommendationService
{
    /// <summary>将原订单和选择结果分别投影为详情，不用展示字段反向驱动执行。</summary>
    public static JsonObject BuildNormalDetail(JsonObject payload, JsonObject order, OrderCandidateCache? cache = null) =>
        BuildNormalDetail(new OrderRecommendationInput(payload), order, cache);

    private static JsonObject BuildNormalDetail(OrderRecommendationInput payload, JsonObject order, OrderCandidateCache? cache) =>
        BuildNormalDetailFromSelection(payload, order, NormalTargetSelector.SelectOrder(payload, order, cache, includeAlternatives: true));

    /// <summary>
    /// 将本轮已求得的选择投影到详情；批量入口与执行目标共用该选择，独立详情入口仍自行求解。
    /// 所有返回节点按原契约复制，详情编辑不能污染同轮执行目标或缓存中的纯选择。
    /// </summary>
    private static JsonObject BuildNormalDetailFromSelection(OrderRecommendationInput payload, JsonObject order, JsonObject selection)
    {
        var data = Obj(payload["data"]); var runtime = Obj(payload["runtime"]); var originalRecipe = ResolveRecipe(data, Num(order["foodId"]), null);
        var originalBeverage = Objects(data["beverages"]).LastOrDefault(x => Num(x["id"]) == Num(order["beverageId"]));
        var originalFood = FoodDetail(data, runtime, originalRecipe, Num(order["foodId"]), originalRecipe?["recipeId"], SpecialBusinessRules.TextOr(Str(order["foodName"]), SpecialBusinessRules.TextOr(Str(originalRecipe?["name"]), $"料理 #{Key(Num(order["foodId"]))}")), new JsonArray(), originalRecipe?["positiveTags"], new JsonArray());
        var originalDrink = BeverageDetail(data, runtime, originalBeverage, Num(order["beverageId"]), SpecialBusinessRules.TextOr(Str(order["beverageName"]), SpecialBusinessRules.TextOr(Str(originalBeverage?["name"]), $"酒水 #{Key(Num(order["beverageId"]))}")), originalBeverage?["tags"]);
        var target = selection["target"] as JsonObject;
        var executionFood = originalFood; var executionBeverage = originalDrink;
        if (target != null)
        {
            var recipe = ResolveRecipe(data, Num(target["foodId"]), NullableNumber(target["recipeId"])); var beverage = Objects(data["beverages"]).LastOrDefault(x => Num(x["id"]) == Num(target["beverageId"]));
            executionFood = FoodDetail(data, runtime, recipe, Num(target["foodId"]), target["recipeId"], SpecialBusinessRules.TextOr(Str(target["recipeName"]), SpecialBusinessRules.TextOr(Str(recipe?["name"]), $"料理 #{Key(Num(target["foodId"]))}")), Arr(target["extraIngredientIds"]), target["foodTags"], target["specialTargetFoodTags"]);
            executionBeverage = BeverageDetail(data, runtime, beverage, Num(target["beverageId"]), SpecialBusinessRules.TextOr(Str(target["beverageName"]), SpecialBusinessRules.TextOr(Str(beverage?["name"]), $"酒水 #{Key(Num(target["beverageId"]))}")), target["beverageTags"]);
            if (target["eligibleCookerIds"] != null && target["foodTags"] != null) executionFood["activeTags"] = Clone(target["foodTags"]);
            // 无分组的历史显示入口也消费本次执行目标的首选型号，不能从配方通用类型倒推实物。
            if (target["cookerModelId"] is JsonNode modelId) executionFood["cookerModelId"] = Clone(modelId);
            if (target["cookerDisplayName"] is JsonNode modelName) executionFood["cookerDisplayName"] = Clone(modelName);
            if (target["reorderChanceContribution"] is JsonNode chance) executionFood["reorderChanceContribution"] = Clone(chance);
            if (target["estimatedBaseCookSeconds"] is JsonNode seconds) executionFood["estimatedBaseCookSeconds"] = Clone(seconds);
        }
        var specialTarget = Bool(payload["specialBusiness"]?["active"]) && (target?["eligibleCookerIds"] == null
            || SpecialBusinessRules.RequiresNormalTarget(payload["specialBusiness"], Str(order["specialBusinessRole"])));
        var detail = Object(("order", order), ("originalFood", originalFood), ("originalBeverage", originalDrink), ("executionFood", executionFood), ("executionBeverage", executionBeverage), ("executionReason", Str(target?["reason"])), ("selectionMessage", selection["message"]), ("usesSpecialExecution", target != null && specialTarget), ("hasExecutionOverride", target != null && (Num(executionFood["foodId"]) != Num(order["foodId"]) || Num(executionBeverage["beverageId"]) != Num(order["beverageId"]) || Count(target, "extraIngredientIds") > 0)));
        if (target == null && Str(selection["message"]) is { Length: > 0 } reason)
        {
            // 仍保留顾客点的菜酒和标价，供手动核对。显式空数组是本次求解的结论，
            // 可与老版本缺少展示方案字段区分；专注面板不得把原点单回退为可开锅套餐。
            detail["displayPlans"] = new JsonArray();
            detail["blockedMessages"] = new JsonArray(reason);
            if (selection["blockReason"] is JsonValue category)
                detail["blockReason"] = Clone(category);
            return detail;
        }
        // 特殊经营只发布已在同一次评分中核验的组合；固定点单直接使用原菜酒。
        // 目录残缺、等待阶段线索或阻断时维持已有提示，不依据菜名伪造另一份套餐。
        OrderDisplayResult? display = null;
        if (selection["displayGroups"] is JsonArray groups && selection["displayPlans"] is JsonArray plans)
        {
            selection.Remove("displayGroups");
            selection.Remove("displayPlans");
            display = new(groups, plans);
        }
        else if ((!Bool(payload["specialBusiness"]?["active"]) || target?["eligibleCookerIds"] != null && !specialTarget) && Str(selection["message"]).Length == 0
            && originalRecipe != null && originalBeverage != null && (target?["eligibleCookerIds"] is JsonArray ||
                target == null && OrderDisplayStock.HasFood(originalFood, runtime) && OrderDisplayStock.HasBeverage(runtime, Num(originalBeverage["id"]))))
        {
            var fixedOrder = new OrderDisplayGroups<int>(Comparer<int>.Default);
            display = fixedOrder.Build(0, _ => originalFood, _ => originalBeverage, _ => originalFood,
                _ => Num(originalRecipe["price"]) + Num(originalBeverage["price"]), _ => "complete", _ => "按原订单提供料理与酒水。",
                (_, method) =>
                {
                    if (target == null) return;
                    foreach (var field in new[] { "eligibleCookerIds", "predictedEvaluation", "cookerModelId", "cookerDisplayName", "estimatedBaseCookSeconds", "reorderChanceContribution", "cookerEvaluationReason" })
                        if (target.ContainsKey(field)) method[field] = Clone(target[field]);
                });
        }
        // 特殊经营的候选可在相同规则下复用。用当前这桌的付款事实标注其展示副本，
        // 避免上一桌或上轮候选的额度进入本单；固定点单同样显示合价，保留原指定菜酒。
        if (display != null)
        {
            AnnotateDisplayBudget(display, order["fund"], !Bool(order["isFreeOrder"]) && Bool(order["willPayMoney"], true)
                && Str(payload["preferences"]?["recommendationBudgetPolicy"], "block") != "ignore");
            detail["displayGroups"] = display.Groups;
            detail["displayPlans"] = display.Plans;
        }
        else if (Str(selection["message"]).Length == 0 && Str(payload["preferences"]?["recommendationBudgetPolicy"], "block") is "warn" or "block"
            && Bool(order["willPayMoney"]) && !Bool(order["isFreeOrder"], true) && NullableNumber(order["fund"]) is >= 0 and double fund)
        {
            // 幽幽子前两阶段沿用当前点单，不生成分组候选。只有本桌明确会付款、不是免单且有余额时，
            // 才对显示中的执行菜酒做预算标注。等待阶段信息或选择受阻时，原单占位不能被标作已确认的套餐。
            // 此处只写展示字段，不改变选择结果、库存资格、评分、扣费或自动化执行路径。
            var foodPrice = ExecutionPrice(executionFood, "foodId", "recipe");
            var drinkPrice = ExecutionPrice(executionBeverage, "beverageId", "beverage");
            if (foodPrice + drinkPrice is double total && double.IsFinite(total) && DisplayOverBudget(total, fund) is double excess)
            {
                detail["estimatedPrice"] = total;
                detail["overBudget"] = excess;
            }
        }
        return detail;
    }

    /// <summary>仅从执行目标绑定的确切商品读取标价，缺失、负价及料理/配方身份不符均保留未知。</summary>
    private static double? ExecutionPrice(JsonObject target, string idKey, string entityKey)
    {
        var entity = target[entityKey];
        if (NullableNumber(target[idKey]) is not (>= 0 and double id) || NullableNumber(entity?["id"]) != id) return null;
        if (idKey == "foodId" && target["recipeId"] != null
            && (NullableNumber(target["recipeId"]) is not (>= 0 and double recipeId) || NullableNumber(entity?["recipeId"]) != recipeId)) return null;
        return NullableNumber(entity?["price"]) is >= 0 and double price ? price : null;
    }
    private static JsonObject? ResolveRecipe(JsonObject data, double foodId, double? recipeId) => Objects(data["recipes"]).LastOrDefault(x => Num(x["id"]) == foodId) ?? (recipeId == null ? null : Objects(data["recipes"]).FirstOrDefault(x => Num(x["recipeId"]) == recipeId));
    /// <summary>
    /// 使用当前配方、加料和流行规则重算详情标签；目录缺少配方时仅保留已有展示标签。
    /// 后备标签不补造配方或库存，因此详情可读不代表该料理已具备执行条件。
    /// </summary>
    private static JsonObject FoodDetail(JsonObject data, JsonObject runtime, JsonObject? recipe, double id, JsonNode? recipeId, string name, JsonArray extraIds, JsonNode? fallback, JsonNode? target)
    {
        var byId = Objects(data["ingredients"]).GroupBy(x => Num(x["id"])).ToDictionary(x => x.Key, x => x.Last()); var extras = Array(Numbers(extraIds).Where(byId.ContainsKey).Select(x => byId[x]));
        var resolved = recipe == null ? Object(("activeTags", Array(Unique(Strings(fallback)))), ("suppressedTags", new JsonArray())) : RecommendationEngine.ResolveFoodTags(RecommendationEngine.CopyPopularityContext(runtime, Object(("recipe", recipe), ("extraIngredients", extras), ("popularFoodTag", runtime["popularFoodTag"]), ("popularHateFoodTag", runtime["popularHateFoodTag"]), ("famousShopEnabled", Bool(runtime["famousShopEnabled"])), ("tagPriorityRules", data["tagPriorityRules"]))));
        return Object(("recipe", recipe), ("foodId", id), ("recipeId", recipeId), ("name", name), ("cookerName", Str(recipe?["cooker"])), ("baseIngredientNames", recipe?["ingredients"] ?? new JsonArray()), ("extraIngredients", extras), ("extraIngredientIds", extraIds), ("activeTags", resolved["activeTags"]), ("suppressedTags", resolved["suppressedTags"]), ("targetTags", Array(Unique(Strings(target)))));
    }
    private static JsonObject BeverageDetail(JsonObject data, JsonObject runtime, JsonObject? beverage, double id, string name, JsonNode? fallback)
    { var resolved = RecommendationEngine.ResolveBeverageTags(RecommendationEngine.CopyPopularityContext(runtime, Object(("beverage", beverage ?? Object(("tags", fallback))), ("tagPriorityRules", data["tagPriorityRules"])))); return Object(("beverage", beverage), ("beverageId", id), ("name", name), ("activeTags", resolved["activeTags"]), ("suppressedTags", resolved["suppressedTags"])); }
}
