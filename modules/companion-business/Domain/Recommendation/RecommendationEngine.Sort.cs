using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    private static readonly string[] ObjectiveKeys = { "foodPreference", "beveragePreference", "negativeRisk", "extraCount", "resourcePressure", "totalCost", "profit", "beverageStock", "cookTime", "reorderChance" };
    private static readonly string[] ObjectiveDirections = { "desc", "desc", "asc", "asc", "asc", "asc", "desc", "desc", "asc", "desc" };
    private static readonly Dictionary<string, int[]> PresetWeights = new()
    {
        ["balanced"] = new[] { 70, 60, 90, 45, 55, 30, 35, 35, 55, 0 },
        ["resources"] = new[] { 55, 45, 90, 65, 100, 70, 20, 80, 20, 0 },
        ["profit"] = new[] { 60, 50, 85, 25, 35, 25, 100, 25, 25, 0 },
        ["simple"] = new[] { 50, 45, 90, 100, 45, 45, 25, 40, 70, 0 }
    };

    /// <summary>按协议规定的十项目标归一化配置；旧配置的续单权重补零，保留玩家原先的取舍。</summary>
    public static JsonObject NormalizeSortProfile(JsonObject? value)
    {
        value ??= new JsonObject(); var preset = Str(value["preset"], "balanced");
        // 自定义是明确的持久模式，不是第五套权重。预设与旧配置的补值规则继续保持一致。
        if (!PresetWeights.ContainsKey(preset) && preset != "custom") preset = "balanced";
        var defaultWeights = PresetWeights[preset == "custom" ? "balanced" : preset];
        var overrides = Objects(value["objectives"]).Where(x => x["key"] is JsonValue).GroupBy(x => Str(x["key"])).ToDictionary(x => x.Key, x => x.Last());
        var rules = new List<JsonObject>();
        for (var i = 0; i < ObjectiveKeys.Length; i++)
        {
            overrides.TryGetValue(ObjectiveKeys[i], out var item); item ??= new JsonObject();
            var direction = Str(item["direction"]); if (direction is not ("asc" or "desc")) direction = ObjectiveDirections[i];
            rules.Add(Object(("key", ObjectiveKeys[i]), ("enabled", Bool(item["enabled"], true)),
                ("weight", Math.Clamp(Math.Truncate(Num(item["weight"], defaultWeights[i])), 0, 100)), ("direction", direction)));
        }
        return Object(("preset", preset), ("objectives", Array(rules)));
    }

    /// <summary>使用与历史导出名一致的完整名称，保持公共纯函数调用约定。</summary>
    public static JsonObject NormalizeRecommendationSortProfile(JsonObject? value) => NormalizeSortProfile(value);
    /// <summary>构建指定预设的独立配置对象。</summary>
    public static JsonObject BuildDefaultRecommendationSortProfile(string preset = "balanced") => NormalizeSortProfile(Object(("preset", preset)));
    /// <summary>序列化之前归一化，避免旧配置字段影响最终权重。</summary>
    public static string SerializeRecommendationSortProfile(JsonObject value) => NormalizeSortProfile(value).ToJsonString();

    /// <summary>按协议键读取两项厨具偏好，正值偏好更高、负值偏好更低。
    /// 配方预选、同评价实物排序、普客与稀客共用这份有符号权重。配置增项不会把最后一项误认成耗时。</summary>
    internal static void ApplyCookerPreferences(JsonObject context, JsonNode? profile)
    {
        if (context["nightTimeModifiers"] == null && context["nightReorderModifiers"] == null) return;
        foreach (var rule in Objects(NormalizeSortProfile(profile as JsonObject)["objectives"]))
        {
            if (!Bool(rule["enabled"]) || Num(rule["weight"]) == 0) continue;
            var target = Str(rule["key"]) switch
            {
                "cookTime" when context["nightTimeModifiers"] != null => "nightCookTimeWeight",
                "reorderChance" when context["nightReorderModifiers"] != null => "nightReorderWeight",
                _ => null,
            };
            if (target != null) context[target] = Num(rule["weight"]) * (Str(rule["direction"]) == "asc" ? -1 : 1);
        }
    }

    /// <summary>同评价内给第九目标计分。以秒为单位的极小误差不可被 min-max 放大成整项
    /// 权重；相差一秒以上时仍与其它目标同尺度，方向和上限均由用户的设置决定。</summary>
    internal static double CookTimeScore(double seconds, (double Min, double Max) range, bool descending, double weight)
    {
        var difference = descending ? seconds - range.Min : range.Max - seconds;
        return Math.Clamp(difference / Math.Max(1, range.Max - range.Min), 0, 1) * weight;
    }

    /// <summary>
    /// 对外部提供的任意方案集稳定排序。该入口不能假设输入为完整笛卡尔积，因此指标范围直接取自
    /// 全部输入方案；经营搜索则使用可分解的完整矩阵范围。两条入口共享同一标量比较器。
    /// </summary>
    public static JsonArray SortRareOrderPlans(JsonArray plans, JsonObject? profile = null, JsonObject? sortContext = null)
    {
        var values = Objects(plans).ToArray(); var sort = sortContext ?? new JsonObject(); var work = new PairSearchWork();
        var projected = values.Select((plan, index) =>
        {
            var demand = Obj(plan["demand"]); var context = Object(("budget", plan["budget"]), ("budgetPolicy", Obj(plan["budget"])["policy"]));
            return new RarePlanValue(new PairCandidate(Obj(plan["food"]), true, index, demand, sort),
                new PairCandidate(Obj(plan["beverage"]), false, index, demand, sort), demand, context, sort, index, work, plan);
        }).ToArray();
        var ranges = Enumerable.Range(0, ObjectiveKeys.Length).Select(i => projected.Length == 0 ? (Min: 0d, Max: 0d)
            : (Min: projected.Min(p => p.Objective(i)), Max: projected.Max(p => p.Objective(i)))).ToArray();
        var knownTimes = projected.Where(value => value.CookTime.HasValue).Select(value => value.CookTime!.Value).ToArray();
        ranges[8] = knownTimes.Length == 0 ? (0, 0) : (knownTimes.Min(), knownTimes.Max());
        var scoring = new PairScoring(profile, sort, ranges);
        foreach (var plan in projected) scoring.Prepare(plan);
        return new JsonArray(projected.OrderBy(p => p, Comparer<RarePlanValue>.Create(scoring.Compare))
            .Select(p => (JsonNode?)p.Materialize()).ToArray());
    }
}
