using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 展示备选的整份库存检查。运行时可用编号只表示至少有一份，重复基础料或加料须合计数量；
/// 稀客、特殊普客和固定点单共享这一规则。真正扣料前仍由自动化按现场库存复核。
/// </summary>
internal static class OrderDisplayStock
{
    internal static bool HasFood(JsonObject food, JsonObject context)
    {
        if (Str(food["supplySource"]) == "stored")
            return Integer(context["storedDarkCuisineCount"]) && Num(context["storedDarkCuisineCount"]) > 0;
        var recipe = food["productionRecipe"] ?? food["recipe"];
        if (recipe?["ingredientIds"] is not JsonArray basis || food["extraIngredients"] is not JsonArray extras)
            return false;
        var counts = new Dictionary<double, int>();
        foreach (var node in basis.Concat(extras.Select(extra => extra?["id"])))
        {
            var id = NullableNumber(node);
            if (id == null || id < 0 || id != Math.Truncate(id.Value)) return false;
            counts.TryGetValue(id.Value, out var previous);
            if (!HasQuantity(context["ownedIngredientQty"], id.Value, previous + 1)) return false;
            counts[id.Value] = previous + 1;
        }
        return true;
    }

    internal static bool HasBeverage(JsonObject context, double id) => HasQuantity(context["ownedBeverageQty"], id, 1);

    private static bool HasQuantity(JsonNode? stock, double id, int count)
    {
        var quantity = NullableNumber(stock?[Key(id)]);
        return quantity == -1 || quantity.HasValue && double.IsFinite(quantity.Value) && quantity >= count
            && quantity == Math.Truncate(quantity.Value);
    }
}
