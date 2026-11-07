using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    /// <summary>
    /// 恋本体破防后的原生评价仅按两侧等级和分档；入口名保留纯函数协议兼容性。
    /// 喜好、厌恶和价格均不参与该阶段评价；实际对象及阶段仍由运行时身份门禁确认。
    /// </summary>
    public static double EstimateKoishiBrokenShieldEvaluationScore(JsonObject input)
    {
        var level = EstimateKoishiBrokenShieldDamageLevel(input);
        return level >= 8 ? 4 : level >= 5 ? 3 : 2;
    }
    /// <summary>返回等级合计供解释使用；此值不是投食分，投食分必须查当前经营的真实等级映射。</summary>
    public static double EstimateKoishiBrokenShieldDamageLevel(JsonObject input) =>
        NonNegativeInt(input["foodLevel"]) + NonNegativeInt(input["beverageLevel"]);
    /// <summary>
    /// 按闭包 levelToDamageDic 的两次查表结果求和。缺失、损坏或未覆盖的等级返回零，
    /// 上层必须另外检查映射可读性并阻断执行，不能把零分或价格兜底当成已知规则。
    /// </summary>
    public static double EstimateKoishiBrokenShieldFeedScore(JsonObject input)
    {
        return MystiaStewardCompanion.Business.Domain.SpecialBusiness.KoishiEvaluation.TryReadFeedScore(
            input["levelToDamage"], input["foodLevel"], input["beverageLevel"], out var score) ? score : 0;
    }
    /// <summary>
    /// 将输入的后续订单次数加上当前订单，得到可尝试次数及本次平均最低分要求。
    /// 未知次数或未知正数目标保持未知，不按零次或已达成目标处理。
    /// </summary>
    public static JsonObject BuildKoishiFeedPlanningInfo(JsonObject input)
    {
        var score = PositiveInt(input["remainingScore"]);
        var count = NullableNonNegativeInt(input["remainingOrderCount"]);
        double? attempts = score is null || count is null ? null : count + 1;
        return Object(("attemptsRemaining", attempts), ("requiredScoreThisOrder", attempts is null ? null : Math.Max(1, Math.Ceiling(score!.Value / Math.Max(1, attempts.Value)))));
    }
    /// <summary>验证单次投食及后续预算的可持续性；不确定预算/目标分数时拒绝认定可持续。</summary>
    public static bool IsKoishiFeedPlanSustainable(JsonObject input)
    {
        var budget = NullableNonNegativeInt(input["remainingBudget"]);
        var score = PositiveInt(input["remainingScore"]);
        var feed = Num(input["estimatedFeedScore"]);
        var price = Num(input["estimatedPrice"]);
        if (budget is null || score is null || feed <= 0 || price > budget) return false;
        if (feed >= score) return true;
        if (price * score > budget * feed) return false;
        var count = NullableNonNegativeInt(input["remainingOrderCount"]);
        return !(count is > 0 && budget - price < Num(input["minFollowUpBudget"], 120));
    }
    private static double NonNegativeInt(JsonNode? value) => Math.Max(0, Math.Truncate(Num(value)));
    private static double? NullableNonNegativeInt(JsonNode? value) => NullableNumber(value) is double d ? Math.Max(0, Math.Truncate(d)) : null;
    private static double? PositiveInt(JsonNode? value) => NullableNumber(value) is double d && Math.Truncate(d) > 0 ? Math.Truncate(d) : null;
}
