using System.Reflection;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;

/// <summary>
/// 用计数委托实际走生产的特殊普客配对循环。反射仅位于隔离测试，避免为了验证访问数在
/// 每个游戏候选上增加运行时诊断计数，或把只读选择器的内部类型公开给动作消费者。
/// </summary>
internal static class NormalPairWindowProbe
{
    internal static JsonObject Evaluate()
    {
        var scopeType = typeof(NormalTargetSelector).GetNestedType("SelectionInput", BindingFlags.NonPublic)!;
        var pairsType = typeof(NormalTargetSelector).GetNestedType("RankedPairs", BindingFlags.NonPublic)!;
        var data = new JsonObject { ["preferences"] = new JsonObject() };
        var payload = Activator.CreateInstance(typeof(OrderRecommendationInput), BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { data }, null)!;
        var foodStock = new JsonObject { ["1"] = -1 };
        var drinkStock = new JsonObject();
        var foods = new List<JsonObject>();
        var drinks = new List<JsonObject>();
        // 两侧都越过原窗口；同分时必须保持原遍历顺序。通过确定的 ID 与无限库存，
        // 让所有入围组合都可展示，避免“没有备选所以没跑展示路径”的假阳性。
        for (var i = 0; i < 51; i++)
            foods.Add(new JsonObject { ["recipe"] = new JsonObject { ["id"] = i, ["recipeId"] = 1000 + i,
                ["ingredientIds"] = new JsonArray(1) }, ["extraIngredients"] = new JsonArray() });
        for (var i = 0; i < 35; i++)
        {
            drinks.Add(new JsonObject { ["beverage"] = new JsonObject { ["id"] = 2000 + i } });
            drinkStock[(2000 + i).ToString()] = -1;
        }
        var context = new JsonObject { ["ownedIngredientQty"] = foodStock, ["ownedBeverageQty"] = drinkStock };
        var report = new JsonObject();
        foreach (var display in new[] { false, true })
        {
            var input = Activator.CreateInstance(scopeType, BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object[] { payload, new JsonObject(), display }, null)!;
            int visits = 0;
            Func<JsonObject, double> sideScore = _ => 0;
            Func<JsonObject, JsonObject, double> pairScore = (_, _) => { visits++; return 0; };
            var pairs = Activator.CreateInstance(pairsType, BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object?[] { input, context, foods, drinks, sideScore, sideScore, pairScore, null }, null)!;
            Func<JsonObject, JsonObject, JsonObject> makeTarget = (_, _) => new() { ["target"] = new JsonObject() };
            var selection = (JsonObject)pairsType.GetMethod("Project", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(pairs, new object[] { makeTarget })!;
            if (visits != 48 * 32) throw new InvalidOperationException("评分调用超出原候选窗口或发生二次遍历。");
            var groups = selection["displayGroups"] as JsonArray;
            if ((groups?.Count ?? 0) != (display ? 3 : 0)) throw new InvalidOperationException("分组数量不符合调用用途。");
            // 旧客户端的三个分组和新客户端的八个完整方案，在同一次真实评分调用中生成。
            // 同分时排在前八位的不同料理应各占一套，固定酒水仍为原排序第一款。
            var plans = selection["displayPlans"] as JsonArray;
            if ((plans?.Count ?? 0) != (display ? 8 : 0)) throw new InvalidOperationException("完整方案数不符合调用用途。");
            if (plans != null)
                for (var i = 0; i < plans.Count; i++)
                    if (plans[i]!["foodId"]!.GetValue<int>() != i || plans[i]!["beverage"]!["id"]!.GetValue<int>() != 2000)
                        throw new InvalidOperationException("第 1–8 套菜酒未保留原同分顺序。");
            if (groups != null)
                for (var i = 0; i < groups.Count; i++)
                {
                    var dish = groups[i]!;
                    var shownDrinks = dish["variants"]![0]!["beverages"]!.AsArray();
                    if (dish["foodId"]!.GetValue<int>() != i || shownDrinks.Count != 3 ||
                        !shownDrinks.Select(d => d!["id"]!.GetValue<int>()).SequenceEqual(new[] { 2000, 2001, 2002 }))
                        throw new InvalidOperationException("同分菜酒的稳定次序发生变化。");
                }
            report[display ? "displayVisits" : "executionVisits"] = visits;
        }
        return report;
    }
}
