using System.Text.Json.Nodes;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

/// <summary>
/// 标准 Tag 点单的原生基础评价。此结果不包含雀之歌、特殊厨具、事件 Buff、彩蛋或挑战改判；
/// 只负责已核实的 GuestGroupController.Evaluate 语义，不能作为实际结算回执。
/// </summary>
public readonly record struct NativeEvaluationResult(
    int BaseDemandScore, int ExtraPreferenceScore, int NegativeCount, int RawScore, int EvaluationScore);

/// <summary>原生评价的纯托管投影。两侧可独立求值后合并，热路径无需为每对候选构造 JSON。</summary>
public static class NativeEvaluation
{
    /// <summary>
    /// 分别删除本侧点单 Tag 后，按独特有效 Tag 计分。喜好优先于厌恶，与原生 if/else-if 顺序一致。
    /// 允许一侧为空，用于候选级预计算；最终必须通过 <see cref="Combine"/> 合并后解释评价档位。
    /// </summary>
    public static NativeEvaluationResult EvaluateCandidatePair(JsonNode? food, JsonNode? beverage, JsonNode? demand)
    {
        var d = Obj(demand); var customer = Obj(d["customer"]);
        var f = EvaluateSide(food, "meetsRequiredFood", Str(d["requiredFoodTag"]),
            customer["positiveTags"], customer["negativeTags"], "matchedPositiveTags", "matchedNegativeTags");
        var b = EvaluateSide(beverage, "meetsRequiredBeverage", Str(d["requiredBeverageTag"]),
            customer["beverageTags"], customer["beverageNegativeTags"], "matchedTags", "matchedNegativeTags");
        return Combine(f, b);
    }

    /// <summary>
    /// 合并原始贡献后应用 Evaluate 的点单保底/上限，再投影 EvaluateOrder 的 0..4 档位。
    /// 双点单命中时原函数返回 max(raw,2)，并不截断到 4；此处 RawScore 保留未保底的标签和，
    /// EvaluationScore 则对应无后置效果时 >=4 归为 ExGood 的最终档位，不能相加两侧已截断值。
    /// </summary>
    public static NativeEvaluationResult Combine(NativeEvaluationResult food, NativeEvaluationResult beverage)
    {
        var basics = food.BaseDemandScore + beverage.BaseDemandScore;
        var positive = food.ExtraPreferenceScore + beverage.ExtraPreferenceScore;
        var negative = food.NegativeCount + beverage.NegativeCount;
        var raw = food.RawScore + beverage.RawScore;
        var score = basics >= 2 ? Math.Clamp(raw, 2, 4) : Math.Clamp(raw, 0, basics == 1 ? 3 : 1);
        return new(basics, positive, negative, raw, score);
    }

    /// <summary>
    /// 标准精确 ID 订单：任一 ID 不符为极差；两项匹配为普通，存在修饰且新增有效喜好时为满意。
    /// 原配方自带标签不重复计分，多个新增喜好也不会在该基础路径中继续提高档位。
    /// </summary>
    public static int EvaluateNormalOrder(bool foodIdMatches, bool beverageIdMatches, bool hasModifier,
        IEnumerable<string> originalFoodTags, IEnumerable<string> effectiveFoodTags, IEnumerable<string> foodPreferences)
    {
        if (!foodIdMatches || !beverageIdMatches) return 0;
        if (!hasModifier) return 2;
        var basis = originalFoodTags.ToHashSet(StringComparer.Ordinal);
        var likes = foodPreferences.ToHashSet(StringComparer.Ordinal);
        return effectiveFoodTags.Any(tag => !basis.Contains(tag) && likes.Contains(tag)) ? 3 : 2;
    }

    /// <summary>
    /// 为最终少量方案生成厌恶解释。使用完整顾客偏好与有效标签，避免酒水候选未携带
    /// matchedNegativeTags 时把真实扣分误显示成无厌恶；点单排除和喜好优先与数值路径相同。
    /// </summary>
    public static string[] MatchedNegativeTags(JsonNode? candidate, JsonNode? demand, bool food)
    {
        if (candidate is not JsonObject c) return System.Array.Empty<string>();
        var d = Obj(demand); var customer = Obj(d["customer"]);
        var likes = Strings(customer[food ? "positiveTags" : "beverageTags"] ?? c[food ? "matchedPositiveTags" : "matchedTags"]).ToHashSet(StringComparer.Ordinal);
        var hates = Strings(customer[food ? "negativeTags" : "beverageNegativeTags"] ?? c["matchedNegativeTags"]).ToHashSet(StringComparer.Ordinal);
        var required = Str(d[food ? "requiredFoodTag" : "requiredBeverageTag"]);
        return Strings(c["activeTags"] ?? c["matchedNegativeTags"]).Distinct(StringComparer.Ordinal)
            .Where(tag => tag != required && !likes.Contains(tag) && hates.Contains(tag)).ToArray();
    }

    private static NativeEvaluationResult EvaluateSide(JsonNode? candidate, string requiredFlag, string required,
        JsonNode? preferences, JsonNode? hates, string matchedPreferences, string matchedHates)
    {
        if (candidate is not JsonObject c) return default;
        // 已生成候选携带命中数组；完整 demand 提供集合时以集合为准，兼容旧纯函数夹具仅有命中数组的形式。
        var likes = Strings(preferences ?? c[matchedPreferences]).ToHashSet(StringComparer.Ordinal);
        var negative = Strings(hates ?? c[matchedHates]).ToHashSet(StringComparer.Ordinal);
        var tags = c["activeTags"] != null ? Strings(c["activeTags"])
            : Strings(c[matchedPreferences]).Concat(Strings(c[matchedHates])).ToArray();
        var basic = Bool(c[requiredFlag]) ? 1 : 0;
        var positiveCount = 0; var negativeCount = 0;
        foreach (var tag in tags.Distinct(StringComparer.Ordinal))
        {
            if (tag == required) continue;
            if (likes.Contains(tag)) positiveCount++;
            else if (negative.Contains(tag)) negativeCount++;
        }
        return new(basic, positiveCount, negativeCount, basic + positiveCount - negativeCount, 0);
    }
}
