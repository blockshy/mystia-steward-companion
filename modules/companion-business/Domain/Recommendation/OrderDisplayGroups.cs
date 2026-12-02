using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 每个已评分的做法只保留最多八款不同酒水的轻量引用，沿用原比较器。
/// 从这批引用分别构造新版的固定方案和旧客户端的三级结果，不扩大评分窗口。
/// </summary>
internal sealed class OrderDisplayGroups<T>
{
    private const int LegacyLimit = 3;
    private const int Limit = OrderDisplayPlans.Limit;
    private readonly IComparer<T> _rank;
    private readonly Dictionary<int, List<(double Id, T Value)>> _byFood = new();

    internal OrderDisplayGroups(IComparer<T> rank) => _rank = rank;

    /// <summary>排序包含原始遍历序号，可稳定打破同分。重复酒水只占一个名额。</summary>
    internal bool CouldEnter(int food, T candidate) => !_byFood.TryGetValue(food, out var rows)
        || rows.Count < Limit || _rank.Compare(candidate, rows[^1].Value) < 0;

    internal void Keep(int food, double drink, T candidate)
    {
        if (!_byFood.TryGetValue(food, out var rows)) _byFood[food] = rows = new(Limit);
        if (rows.Count == Limit && _rank.Compare(candidate, rows[^1].Value) >= 0) return;
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Id != drink) continue;
            if (_rank.Compare(candidate, rows[i].Value) >= 0) return;
            rows.RemoveAt(i);
            break;
        }
        var index = rows.FindIndex(item => _rank.Compare(candidate, item.Value) < 0);
        if (rows.Count == Limit) rows.RemoveAt(Limit - 1);
        rows.Insert(index < 0 ? rows.Count : index, (drink, candidate));
    }

    /// <summary>
    /// 首选最先进入其料理、做法和酒水行。口味排序仍使用完整候选的原始分数，不用各组局部重新打分。
    /// 完整材料按入选做法延迟恢复，在兼容分组与固定方案之间复用；重复食材仍按投入顺序保留。
    /// </summary>
    internal OrderDisplayResult Build(T primary, Func<T, JsonObject> foodOf, Func<T, JsonObject> drinkOf,
        Func<T, JsonObject> fullFood, Func<T, double> price, Func<T, string> bucket, Func<T, string> reason,
        Action<T, JsonObject>? annotatePair = null, Func<T, NightPrediction?>? nightOf = null)
    {
        var output = new JsonArray();
        var groups = new Dictionary<double, Dictionary<string, JsonArray>>();
        var methods = new Dictionary<JsonObject, string>();
        var detailsByFood = new Dictionary<JsonObject, JsonObject>();
        string MethodKey(T row)
        {
            var food = foodOf(row);
            if (methods.TryGetValue(food, out var key)) return key;
            var production = food["productionRecipe"];
            key = $"{food["recipe"]?["recipeId"]}/{food["productKind"]}/{food["supplySource"]}/{production?["id"]}/{production?["recipeId"]}/"
                + string.Join(",", Objects(food["extraIngredients"]).Select(item => Key(Num(item["id"]))));
            methods.Add(food, key);
            return key;
        }

        JsonObject MethodDetails(T row)
        {
            var food = foodOf(row);
            if (detailsByFood.TryGetValue(food, out var prior)) return prior;
            var details = fullFood(row);
            var production = details["productionRecipe"];
            var baseRecipe = (production ?? details["recipe"]) as JsonObject;
            var method = Object(("recipeId", food["recipe"]?["recipeId"]), ("cooker", baseRecipe?["cooker"]),
                ("productKind", food["productKind"]), ("supplySource", food["supplySource"]),
                ("cookerId", baseRecipe?["cookerTypeId"]), ("productionId", production?["id"]), ("productionName", production?["name"]));
            // 特殊产物同时携带制作基底的商品编号与配方编号，厨具图标据此从对应的真实配方解析。
            if (production?["recipeId"] is JsonNode productionRecipeId) method["productionRecipeId"] = Clone(productionRecipeId);
            method["baseIngredients"] = BaseItems(baseRecipe);
            method["extraIngredients"] = new JsonArray(Objects(details["extraIngredients"])
                .Select(item => (JsonNode)Object(("id", item["id"]), ("name", item["name"]))).ToArray());
            detailsByFood.Add(food, method);
            return method;
        }

        var ranked = _byFood.Values.SelectMany(rows => rows.Select(x => x.Value)).OrderBy(x => x, _rank).Prepend(primary).ToArray();
        foreach (var row in ranked)
        {
            var food = foodOf(row);
            var recipe = Obj(food["recipe"]);
            var drink = drinkOf(row);
            if (recipe["id"] == null || drink["id"] == null) continue;
            var dishId = Num(recipe["id"]);
            if (!groups.TryGetValue(dishId, out var variants))
            {
                if (groups.Count == LegacyLimit) continue;
                groups[dishId] = variants = new();
                var group = Object(("foodId", recipe["id"]), ("recipeId", recipe["recipeId"]), ("name", recipe["name"]));
                group["variants"] = new JsonArray();
                output.Add(group);
            }
            var method = MethodKey(row);
            if (!variants.TryGetValue(method, out var drinks))
            {
                if (variants.Count == LegacyLimit) continue;
                var variant = Obj(Clone(MethodDetails(row)));
                variant["beverages"] = variants[method] = drinks = new JsonArray();
                var group = output.First(x => Num(x!["foodId"]) == dishId)!;
                group["variants"]!.AsArray().Add(variant);
            }
            if (drinks.Count == LegacyLimit || Objects(drinks).Any(item => Num(item["id"]) == Num(drink["id"]))) continue;
            var entry = Object(("id", drink["id"]), ("name", drink["name"]), ("estimatedPrice", price(row)),
                ("bucket", bucket(row)), ("reason", reason(row)), ("primary", EqualityComparer<T>.Default.Equals(row, primary)));
            annotatePair?.Invoke(row, entry);
            drinks.Add(entry);
        }
        return new(output, OrderDisplayPlans.Build(ranked, foodOf, drinkOf, MethodKey, MethodDetails, price, bucket, reason, annotatePair, nightOf));
    }

    /// <summary>保留材料槽位与重复份数；缺少已知 ID 时只传名称，缺少材料表时保留未知状态。</summary>
    private static JsonArray? BaseItems(JsonObject? recipe)
    {
        if (recipe?["ingredients"] is not JsonArray names) return null;
        var ids = recipe["ingredientIds"] as JsonArray;
        return new JsonArray(names.Select((name, i) => (JsonNode)Object(("name", name),
            ("id", ids?.Count == names.Count ? ids[i] : null))).ToArray());
    }
}
