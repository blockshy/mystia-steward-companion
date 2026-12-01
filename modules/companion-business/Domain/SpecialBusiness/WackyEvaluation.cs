using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

/// <summary>
/// 怪诞料理二阶段强制目标与顾客厌恶冲突的窄范围资格判定。
/// 原生 GroupOverrideEvaluationCallback_71（RVA 0x75CA10）要求前置评价为 ExGood、
/// 料理含当前目标，并没有额外的零厌恶门槛。这里保留项目其它无厌恶保护，只有不可避免的
/// 单个强制料理目标可进入原生完整评分；不修改分数，不绕过库存、预算、排除或实时目标门禁。
/// </summary>
internal static class WackyEvaluation
{
    /// <summary>仅返回已由二阶段规则构造器确认的单个强制目标；损坏或不适用的规则返回空。</summary>
    internal static string ForcedFoodNegativeTag(JsonObject rule)
    {
        // 普通经营及其它特殊规则不解析目标数组；新增窄例外不能给所有候选引入集合分配。
        if (!Bool(rule["allowWackyForcedFoodNegativeTag"]) || !Bool(rule["requiresHighEvaluation"])) return "";
        var target = Obj(rule["foodTarget"]);
        var tags = SpecialBusinessRules.NormalizeTags(target["tags"]);
        return Str(target["enforcement"]) == "require" && Str(target["match"]) == "any" && tags.Length == 1
            ? tags[0] : "";
    }

    /// <summary>非目标厌恶仍一律拒绝；此处的标签须已按原生规则排除点单并应用喜好优先。</summary>
    internal static bool FoodNegativesAllowed(JsonObject rule, IReadOnlyCollection<string> negatives)
    {
        if (negatives.Count == 0) return true;
        var forced = ForcedFoodNegativeTag(rule);
        return forced.Length > 0 && negatives.All(tag => tag == forced);
    }

    /// <summary>
    /// JSON 方案、轻量方案及配对组预筛共用完整条件。负分总数必须完全来自已允许的料理目标，
    /// 因而不能顺带放行酒水厌恶；所有扣分仍保留在 NativeEvaluation 的最终档位中。
    /// </summary>
    internal static bool HighEvaluationAllowed(JsonObject rule, NativeEvaluationResult evaluation,
        IReadOnlyCollection<string> foodNegatives) => evaluation.BaseDemandScore == 2 && evaluation.EvaluationScore >= 4
        && evaluation.ExtraPreferenceScore >= Num(rule["highEvaluationMinPreferenceMatches"])
        && evaluation.NegativeCount == foodNegatives.Count && FoodNegativesAllowed(rule, foodNegatives);
}
