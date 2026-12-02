using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 展示备选的整份库存检查。运行时可用编号只表示至少有一份，重复基础料或加料须合计数量；
/// 稀客、特殊普客和固定点单共享这一规则。真正扣料前仍由自动化按现场库存复核。
/// </summary>
internal static class OrderDisplayStock
{
    internal static bool HasFood(JsonObject food, JsonObject context) => HasFood(food, context, out _);

    /// <summary>返回首次不足的实际材料编号。常规候选沿用遇缺即停的路径，只有需要面向玩家解释时才汇总完整份数。</summary>
    private static bool HasFood(JsonObject food, JsonObject context, out double? missingIngredient)
    {
        missingIngredient = null;
        if (Str(food["supplySource"]) == "served") return context["nightServedFoodId"] != null
            && Num(context["nightServedFoodId"]) == Num(food["recipe"]?["id"]);
        if (Str(food["supplySource"]) == "stored")
            return Integer(context["storedDarkCuisineCount"]) && Num(context["storedDarkCuisineCount"]) > 0;
        var recipe = food["productionRecipe"] ?? food["recipe"];
        if (recipe?["ingredientIds"] is not JsonArray basis || food["extraIngredients"] is not JsonArray extras)
            return false;
        var counts = new Dictionary<double, int>();
        var free = Bool(context["nightFreeCook"]);
        var takeBase = recipe is not JsonObject r || !NightCookingRules.FreeMenuBase(r, context);
        var multiplier = Num(context["nightIngredientMultiplier"], 1);
        foreach (var node in (takeBase ? basis.AsEnumerable() : Enumerable.Empty<JsonNode?>()).Concat(extras.Select(extra => extra?["id"])))
        {
            var id = NullableNumber(node);
            if (id == null || id < 0 || id != Math.Truncate(id.Value)) return false;
            counts.TryGetValue(id.Value, out var previous);
            if (!HasQuantity(context["ownedIngredientQty"], id.Value, free ? 1 : (previous + 1) * multiplier))
            {
                missingIngredient = id.Value;
                return false;
            }
            counts[id.Value] = previous + 1;
        }
        return true;
    }

    /// <summary>固定原单及第三阶段精确订单共享库存诊断。使用资格检查查到的材料，按完整做法计算总需求，含免费菜单和倍耗。</summary>
    internal static string FoodShortage(JsonObject food, JsonObject context, JsonObject data)
    {
        if (HasFood(food, context, out var missing)) return "";
        if (missing is not double id || (food["productionRecipe"] ?? food["recipe"]) is not JsonObject recipe)
            return "成品或配方库存资料尚未完整读取。";
        var basis = NightCookingRules.FreeMenuBase(recipe, context) ? 0 : Numbers(recipe["ingredientIds"]).Count(n => n == id);
        var extras = Objects(food["extraIngredients"]).Count(extra => NullableNumber(extra["id"]) == id);
        var required = Bool(context["nightFreeCook"]) ? 1 : (basis + extras) * Num(context["nightIngredientMultiplier"], 1);
        var name = Str(Objects(data["ingredients"]).FirstOrDefault(item => Num(item["id"]) == id)?["name"], $"食材 #{Key(id)}");
        var owned = NullableNumber(context["ownedIngredientQty"]?[Key(id)]);
        var quantity = owned.HasValue ? $"现有 {Key(owned.Value)} 份" : "现有数量未读到";
        return $"{name}需要 {Key(required)} 份，{quantity}。";
    }

    internal static bool HasBeverage(JsonObject context, double id) => context["nightServedBeverageId"] is JsonNode served
        ? Num(served) == id : HasQuantity(context["ownedBeverageQty"], id,
            Bool(context["nightFreeBeverage"]) ? 1 : Math.Max(1, Num(context["nightBeverageMultiplier"], 1)));

    private static bool HasQuantity(JsonNode? stock, double id, double count)
    {
        var quantity = NullableNumber(stock?[Key(id)]);
        return quantity == -1 || quantity.HasValue && double.IsFinite(quantity.Value) && quantity >= count
            && quantity == Math.Truncate(quantity.Value);
    }
}
