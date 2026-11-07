using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 显式传入冻结旧业务 DLL 时，比较完整加料候选 JSON；默认门禁不依赖本机临时归档路径。
/// 旧程序集在独立加载上下文运行，不改写文件、不替换当前生产程序集，也不调用游戏代码。
/// </summary>
internal static class BeamBaselineChecks
{
    /// <summary>
    /// 在完整真实目录 Top-K 检查中复用已生成的新候选，先逐字段核对全部旧加料候选，之后才截取
    /// 80 项进入配对测试。独立加载上下文仅用于正确性取证，其加载和反射耗时不进入性能结论。
    /// </summary>
    internal static void VerifyCompleteCatalogCandidates(string baselineAssembly, JsonObject data, JsonObject demand,
        JsonObject context, JsonArray actual)
    {
        var path = Path.GetFullPath(baselineAssembly); var directory = Path.GetDirectoryName(path)!;
        var load = new AssemblyLoadContext("recommendation-frozen-real-beam", true);
        load.Resolving += (_, name) => File.Exists(Path.Combine(directory, name.Name + ".dll"))
            ? load.LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll")) : null;
        try
        {
            var method = load.LoadFromAssemblyPath(path).GetType(typeof(RecommendationEngine).FullName!)!
                .GetMethod(nameof(RecommendationEngine.BuildRareFoodCandidates), BindingFlags.Public | BindingFlags.Static)!;
            var expected = (JsonArray)method.Invoke(null, new object[] { data, demand, context, new JsonObject() })!;
            if (expected.ToJsonString() != actual.ToJsonString())
                throw new InvalidOperationException($"真实完整目录 Beam 候选不同：customer={Num(demand["customer"]?["id"])}");
        }
        finally { load.Unload(); }
    }

    internal static int Run(string baselineAssembly)
    {
        var path = Path.GetFullPath(baselineAssembly); var directory = Path.GetDirectoryName(path)!;
        var load = new AssemblyLoadContext("recommendation-frozen-beam", true);
        load.Resolving += (_, name) => File.Exists(Path.Combine(directory, name.Name + ".dll"))
            ? load.LoadFromAssemblyPath(Path.Combine(directory, name.Name + ".dll")) : null;
        try
        {
            var assembly = load.LoadFromAssemblyPath(path);
            var method = assembly.GetType(typeof(RecommendationEngine).FullName!)!
                .GetMethod(nameof(RecommendationEngine.BuildRareFoodCandidates), BindingFlags.Public | BindingFlags.Static)!;
            var random = new Random(711064); var checks = 0;
            for (var sample = 0; sample < 36; sample++)
            {
                var ingredients = Enumerable.Range(0, 14).Select(i => Object(("id", i), ("name", $"食材{i}"),
                    // 非整数成本覆盖加料排列累计的浮点顺序；重复标签与相等成本覆盖稳定并列。
                    ("price", sample % 2 == 0 ? i % 3 : i % 3 + 0.1),
                    ("tags", Array(new[] { "喜好" + i % 4, i % 5 == 0 ? "肉" : "素", i % 3 == 0 ? "目标甲" : "目标乙" }))))
                    .ToArray();
                var recipes = Enumerable.Range(0, 3).Select(i => Object(("id", i + 100), ("recipeId", i + 1000),
                    ("name", $"配方{i}"), ("ingredients", Array(i == 0 ? new[] { "食材0" } : i == 1 ? new[] { "食材0", "食材0" } : new[] { "食材1", "食材2" })),
                    ("positiveTags", Array(i == 2 ? new[] { "素", "喜好2" } : new[] { "喜好0" })),
                    ("negativeTags", new JsonArray()), ("price", 15 + i * 30), ("level", 1), ("cooker", "煮锅"))).ToArray();
                var customer = Object(("id", 1), ("positiveTags", new JsonArray("喜好0", "喜好1", "喜好2", "喜好3")), ("negativeTags", new JsonArray("素")), ("beverageTags", new JsonArray("酒好")));
                var demand = Object(("customer", customer), ("requiredFoodTag", sample % 3 == 0 ? "大份" : "喜好1"), ("requiredBeverageTag", "酒好"),
                    ("specialFoodTarget", Object(("enforcement", sample % 2 == 0 ? "require" : "none"), ("match", "all"), ("tags", new JsonArray("目标甲", "目标乙")))));
                var quantities = new JsonObject(); foreach (var ingredient in ingredients) quantities[Key(Num(ingredient["id"]))] = random.Next(0, 9);
                var context = Object(("availableRecipeIds", Array(new double[] { 100, 101, 102 })), ("availableIngredientIds", Array(Enumerable.Range(0, 14).Select(i => (double)i))),
                    ("disabledIngredientIds", new JsonArray()), ("excludedIngredientIds", new JsonArray()), ("ownedIngredientQty", quantities),
                    ("maxExtraIngredients", 2 + sample % 3), ("hasCookerSnapshot", true), ("filterMissingCookers", true), ("placedCookerNames", new JsonArray("煮锅")),
                    ("tagPriorityRules", new JsonArray(Object(("tags", new JsonArray("肉", "素"))))),
                    ("famousShopEnabled", sample % 2 == 0), ("popularFoodTag", "喜好1"), ("popularHateFoodTag", "素"));
                var options = Object(("preserveTwoTagSpecialTargetReachability", sample % 2 == 0),
                    ("requiredExtraIngredientIds", sample % 4 == 0 ? new JsonArray(5) : new JsonArray()),
                    ("forbiddenExtraIngredientIds", sample % 5 == 0 ? new JsonArray(8) : new JsonArray()));
                var data = Object(("ingredients", Array(ingredients)), ("recipes", Array(recipes)), ("beverages", new JsonArray()));
                var before = data.ToJsonString() + demand.ToJsonString() + context.ToJsonString() + options.ToJsonString();
                var expected = (JsonArray)method.Invoke(null, new object[] { data, demand, context, options })!;
                var actual = RecommendationEngine.BuildRareFoodCandidates(data, demand, context, options);
                if (expected.ToJsonString() != actual.ToJsonString()) throw new InvalidOperationException($"Beam完整旧版候选对照失败：sample={sample}");
                if (before != data.ToJsonString() + demand.ToJsonString() + context.ToJsonString() + options.ToJsonString()) throw new InvalidOperationException("Beam对照修改了输入");
                checks += 2;
            }
            Console.WriteLine($"PASS frozen Beam complete JSON comparison: {checks} checks, 36 cases, width64/final16 unchanged.");
            return checks;
        }
        finally { load.Unload(); }
    }
}
