using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using MystiaStewardCompanion.Business.Domain.Support;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>完整流行输入的端到端门禁；标签数学另由独立 Native oracle 验证，此处重点检查搜索池与全部执行入口。</summary>
internal static class PopularityChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool value, string message) { checks++; if (!value) throw new InvalidOperationException(message); }
        var customer = Object(("id", 1), ("name", "动态标签测试客人"), ("positiveTags", new JsonArray("点菜", "流行喜爱")),
            ("negativeTags", new JsonArray()), ("beverageTags", new JsonArray("酒", "流行喜爱")), ("places", new JsonArray("测试地点")));
        var recipe = Object(("id", 11), ("recipeId", 111), ("name", "测试料理"), ("ingredients", new JsonArray("基础材料")),
            ("ingredientIds", new JsonArray(1)), ("positiveTags", new JsonArray("点菜")), ("negativeTags", new JsonArray()), ("price", 20), ("level", 1), ("cooker", "煮锅"));
        var data = Object(("recipes", new JsonArray(recipe)), ("ingredients", new JsonArray(
                Object(("id", 1), ("name", "基础材料"), ("tags", new JsonArray()), ("price", 1)),
                Object(("id", 2), ("name", "仅能派生流行的材料"), ("tags", new JsonArray("青菜")), ("price", 1)))),
            ("beverages", new JsonArray(Object(("id", 21), ("name", "测试酒水"), ("tags", new JsonArray("酒", "肉", "素")), ("price", 10), ("level", 1)))),
            ("rareCustomers", new JsonArray(Clone(customer))), ("rareCustomerProfiles", new JsonArray(Clone(customer))),
            ("normalCustomers", new JsonArray(Clone(customer))), ("source", "runtime"), ("tagPriorityRules", new JsonArray()),
            ("specialProducts", new JsonArray(Object(("id", -1), ("name", "测试黑暗成品"), ("productKind", "dark-cuisine"),
                ("positiveTags", new JsonArray("点菜")), ("price", 1), ("level", 1)))));
        var context = Object(("availableRecipeIds", new JsonArray(11)), ("availableIngredientIds", new JsonArray(1, 2)), ("availableBeverageIds", new JsonArray(21)),
            ("ownedIngredientQty", Object(("1", 20), ("2", 20))), ("ownedBeverageQty", Object(("21", 20))),
            ("hasCookerSnapshot", false), ("filterMissingCookers", false), ("maxExtraIngredients", 1), ("storedDarkCuisineCount", 1),
            ("popularityTagsAvailable", true), ("popularFoodTags", new JsonArray("未命中", "青菜")), ("popularHateFoodTags", new JsonArray("青菜")),
            ("popularBeverageTags", new JsonArray("素")), ("popularHateBeverageTags", new JsonArray("肉")));
        var demand = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "酒"));
        var foods = RecommendationEngine.BuildRareFoodCandidates(data, demand, context);
        var drinks = RecommendationEngine.BuildRareBeverageCandidates(data, demand, context);
        Check(Objects(foods).Any(f => Objects(f["extraIngredients"]).Any(i => Num(i["id"]) == 2)
            && Strings(f["activeTags"]).Contains("流行喜爱")), "搜索池遗漏只能通过完整流行集合产生喜好的材料");
        Check(Strings(drinks[0]?["activeTags"]).Contains("肉") && Strings(drinks[0]?["activeTags"]).Contains("素")
            && Strings(drinks[0]?["activeTags"]).Contains("流行喜爱") && Strings(drinks[0]?["activeTags"]).Contains("流行厌恶"), "新酒水路径误用食品压制或漏掉流行标签");
        Check(RecommendationEngine.BuildDarkCuisineCandidates(data, demand, context).Count > 0, "现成品阻断夹具必须先有合法候选");
        var customOptions = Object(("data", data), ("customer", customer), ("requiredFoodTag", "点菜"), ("context", context),
            ("customRecipes", Object(("version", 1), ("enabled", true), ("recipes", new JsonArray(Object(("id", "test"),
                ("customerId", 1), ("foodId", 11), ("foodTag", "点菜"), ("extraIngredientIds", new JsonArray(2)), ("enabled", true)))))));
        Check(CustomRecipes.BuildCustomFoodCandidates(customOptions).Count > 0, "自定义阻断夹具必须先有合法候选");
        var normal = Object(("data", data), ("context", context), ("place", "测试地点"));
        Check(RecommendationEngine.BuildNormalFoodRecommendations(normal).Count > 0 && RecommendationEngine.BuildNormalBeverageRecommendations(normal).Count > 0,
            "常客覆盖阻断夹具必须先有可见行");
        var payload = Object(("data", data), ("runtime", context), ("preferences", new JsonObject()), ("orders", new JsonArray(Object(
            ("guestId", 1), ("guestName", "动态标签测试客人"), ("foodTag", "点菜"), ("beverageTag", "酒"), ("fund", 200)))));
        Check(Objects(OrderRecommendationService.Evaluate(payload)["recommendations"]).Any(r => Arr(r["executionPlans"]).Count > 0), "订单阻断夹具必须先有合法执行方案");

        var unavailable = Obj(Clone(context)); unavailable["popularityTagsAvailable"] = false;
        Check(RecommendationEngine.BuildRareFoodCandidates(data, demand, unavailable).Count == 0, "未知流行仍生成料理候选");
        Check(RecommendationEngine.BuildRareBeverageCandidates(data, demand, unavailable).Count == 0, "未知流行仍生成酒水候选");
        Check(RecommendationEngine.BuildDarkCuisineCandidates(data, demand, unavailable).Count == 0, "未知流行仍许可现成黑暗料理");
        customOptions["context"] = Clone(unavailable);
        Check(CustomRecipes.BuildCustomFoodCandidates(customOptions).Count == 0, "自定义料理绕过流行可读性");
        normal["context"] = Clone(unavailable);
        Check(RecommendationEngine.BuildNormalFoodRecommendations(normal).Count == 0 && RecommendationEngine.BuildNormalBeverageRecommendations(normal).Count == 0, "常客覆盖把未知流行当成空集合");
        payload["runtime"] = Clone(unavailable);
        var stopped = OrderRecommendationService.Evaluate(payload);
        Check(Arr(stopped["recommendations"]).Count == 0 && Str(stopped["recommendationIssues"]?[0]?["message"]) == RecommendationEngine.PopularityUnavailableMessage,
            "稀客订单没有明确阻断未知流行");
        var special = NormalTargetSelector.Select(Object(("runtime", unavailable), ("specialBusiness", Object(("active", true),
            ("challengeTypeAvailable", true), ("challengeType", "Story_WackyCookingCompetition")))));
        Check(special["target"] == null && Str(special["message"]) == RecommendationEngine.PopularityUnavailableMessage, "特殊普客没有明确阻断未知流行");
        var plans = RecommendationEngine.BuildRareOrderPlansFromCandidates(Object(("customer", customer), ("context", unavailable),
            ("foodCandidates", foods), ("beverageCandidates", drinks)));
        Check(plans.Count == 1 && Str(plans[0]?["bucket"]) == "blocked"
            && Str(plans[0]?["conditionResults"]?[0]?["id"]) == "plan.popularity-unavailable", "预供候选绕过动态规则硬阻断");
        return checks;
    }
}
