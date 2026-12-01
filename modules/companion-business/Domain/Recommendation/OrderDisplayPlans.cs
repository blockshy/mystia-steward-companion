using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>完整方案和兼容分组是同一次求解的两种只读投影，均不能授予执行资格。</summary>
internal sealed record OrderDisplayResult(JsonArray Groups, JsonArray Plans);

internal static class OrderDisplayPlans
{
    internal const int Limit = 8;

    // 不同基底、来源或评价档位即使同名同价也不能共用配方。超额由当前桌位与合价唯一确定，
    // 在本轮订单绑定后补入，不能把上一桌的付款状态纳入可复用的候选投影。
    private readonly record struct Source(double Food, double? Recipe, string Kind, string Supply,
        double? Production, double? ProductionRecipe, string ProductionName, string Cooker, double? CookerId);
    private readonly record struct Header(Source Source, double Drink, double Price, string Bucket);

    /// <summary>
    /// 输入按现有执行排序排列且第一项是真实执行首项。先为不同料理各留一个位置，再用同菜的
    /// 不同固定搭配填满八套。只在已通过库存和规则的配对上索引，无须再次遍历菜酒笛卡尔积。
    /// 每个标题仅为同一酒水、同一制作来源的前八份不同做法生成详细材料与解释。
    /// </summary>
    internal static JsonArray Build<T>(IReadOnlyList<T> ranked, Func<T, JsonObject> foodOf,
        Func<T, JsonObject> drinkOf, Func<T, string> methodKey, Func<T, JsonObject> methodDetails,
        Func<T, double> price, Func<T, string> bucket, Func<T, string> reason)
    {
        var sources = new Dictionary<JsonObject, Source>();
        var matches = new List<(Header Header, T Row)>(ranked.Count);
        var firstPerDish = new List<Header>(Limit);
        var dishes = new HashSet<double>();
        foreach (var row in ranked)
        {
            var food = foodOf(row);
            var recipe = food["recipe"];
            var id = NullableNumber(recipe?["id"]);
            var drink = NullableNumber(drinkOf(row)["id"]);
            if (id == null || drink == null) continue;
            if (!sources.TryGetValue(food, out var source))
            {
                var production = food["productionRecipe"];
                var baseRecipe = production ?? recipe;
                source = new(id.Value, NullableNumber(recipe?["recipeId"]), Str(food["productKind"]),
                    Str(food["supplySource"]), NullableNumber(production?["id"]), NullableNumber(production?["recipeId"]),
                    Str(production?["name"]), Str(baseRecipe?["cooker"]), NullableNumber(baseRecipe?["cookerTypeId"]));
                sources.Add(food, source);
            }
            var header = new Header(source, drink.Value, price(row), bucket(row));
            matches.Add((header, row));
            if (firstPerDish.Count < Limit && dishes.Add(id.Value)) firstPerDish.Add(header);
        }

        var selected = new HashSet<Header>(firstPerDish);
        foreach (var match in matches)
        {
            if (firstPerDish.Count == Limit) break;
            if (selected.Add(match.Header)) firstPerDish.Add(match.Header);
        }

        var output = new JsonArray();
        foreach (var header in firstPerDish)
        {
            JsonObject? plan = null;
            var variants = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var match in matches)
            {
                if (match.Header != header || !seen.Add(methodKey(match.Row))) continue;
                if (plan == null)
                {
                    var recipe = foodOf(match.Row)["recipe"]!;
                    var drink = drinkOf(match.Row);
                    plan = Object(("foodId", recipe["id"]), ("name", recipe["name"]), ("bucket", header.Bucket));
                    plan["beverage"] = Object(("id", drink["id"]), ("name", drink["name"]));
                    if (double.IsFinite(header.Price) && header.Price >= 0) plan["estimatedPrice"] = header.Price;
                    plan["variants"] = variants;
                    output.Add(plan);
                }
                // 同一做法可以出现在不同方案下；复制后附上本配对自身的理由，保留 JSON 节点的独立所有权。
                var detail = Obj(Clone(methodDetails(match.Row)));
                detail["reason"] = reason(match.Row);
                variants.Add(detail);
                if (variants.Count == Limit) break;
            }
        }
        return output;
    }
}
