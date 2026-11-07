using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

/// <summary>一次配对的原生投食事实及项目预算排序值；Known=false 时不得作为可执行方案。</summary>
public readonly record struct KoishiPairMetrics(bool Known, double FeedScore, double EvaluationScore,
    double LevelSum, double Price, double SortScore);

/// <summary>古明地恋破防期的有限预算与剩余提交次数规划；不改变原订单匹配条件。</summary>
public static class KoishiEvaluation
{
    /// <summary>
    /// 怪诞第一阶段普客的独立改判：料理喜好剔除「流行喜爱」，酒水喜好正常计数，
    /// 总命中 0/1/2/至少3 分别返回 0/1/2/Good。该回调不使用原订单 ID 基础档位。
    /// </summary>
    public static int NormalPhaseOneScore(JsonObject food, JsonObject beverage)
        => Math.Min(3, Strings(food["matchedPositiveTags"]).Where(tag => tag != "流行喜爱").Distinct(StringComparer.Ordinal).Count()
            + Strings(beverage["matchedTags"]).Distinct(StringComparer.Ordinal).Count());

    /// <summary>
    /// 护盾期使用独立原生规则：料理喜好交集数减厌恶交集数至少为揭示喜好数减一，
    /// 酒水必须包含全部揭示标签。这里不是标准稀客评价，也不能只满足第一项酒水标签。
    /// </summary>
    public static bool IsShieldPair(JsonObject food, JsonObject beverage, JsonObject rule)
    {
        var likes = Strings(rule["koishiFoodPreferenceTags"]).Distinct(StringComparer.Ordinal).ToArray();
        var hates = Strings(rule["koishiFoodHateTags"]).Distinct(StringComparer.Ordinal).ToArray();
        var drinks = Strings(rule["koishiBeveragePreferenceTags"]).Distinct(StringComparer.Ordinal).ToArray();
        if (likes.Length == 0 || drinks.Length == 0) return false;
        var foodTags = Strings(food["activeTags"]).ToHashSet(StringComparer.Ordinal);
        var beverageTags = Strings(beverage["activeTags"]).ToHashSet(StringComparer.Ordinal);
        return likes.Count(foodTags.Contains) - hates.Count(foodTags.Contains) >= likes.Length - 1
            && drinks.All(beverageTags.Contains);
    }

    /// <summary>将已知数值截断为非负整数；缺失或非有限值保留为未知，不解释成预算或次数为零。</summary>
    public static double? NonNegativeInt(JsonNode? value) => NullableNumber(value) is double n ? Math.Max(0, Math.Truncate(n)) : null;
    public static double? RemainingScore(JsonNode? special)
    {
        var s = Obj(special); if (!Bool(s["active"])) return null;
        var max = NonNegativeInt(s["maxValue"]); var achieved = NonNegativeInt(s["targetValue"]) ?? NonNegativeInt(s["currentValue"]) ?? 0;
        if (max > 0) return Math.Max(0, max.Value - achieved);
        var target = NonNegativeInt(s["targetValue"]); return target > 0 ? Math.Max(0, target.Value - (NonNegativeInt(s["currentValue"]) ?? 0)) : null;
    }
    public static JsonObject PairFacts(JsonNode? food, JsonNode? beverage, double price)
    {
        var f = Obj(food); var b = Obj(beverage); var recipe = Obj(f["recipe"]); var drink = Obj(b["beverage"]);
        return Object(("meetsRequiredFood", Bool(f["meetsRequiredFood"])), ("meetsRequiredBeverage", Bool(b["meetsRequiredBeverage"])),
            ("preferenceMatches", Arr(f["matchedPositiveTags"]).Count + Arr(b["matchedTags"]).Count), ("negativeMatches", Arr(f["matchedNegativeTags"]).Count),
            ("foodLevel", recipe["level"]), ("beverageLevel", drink["level"]), ("foodPrice", recipe["price"]), ("beveragePrice", drink["price"]), ("estimatedPrice", price));
    }
    public static double Price(JsonObject food, JsonObject beverage) => Math.Max(0, Num(Obj(food["recipe"])["price"])) + Math.Max(0, Num(Obj(beverage["beverage"])["price"]));
    public static double PairScore(JsonObject food, JsonObject beverage, JsonObject context) => EvaluatePair(food, beverage, context).SortScore;
    public static double PlanScore(JsonObject plan, JsonObject context) => plan["food"] == null || plan["beverage"] == null || Str(plan["bucket"]) == "blocked" ? double.NegativeInfinity : EvaluatePair(Obj(plan["food"]), Obj(plan["beverage"]), context, Math.Max(0, Num(plan["estimatedPrice"]))).SortScore;
    public static int ComparePlans(JsonObject a, JsonObject b, JsonObject context)
    { var difference = PlanScore(b, context).CompareTo(PlanScore(a, context)); return difference != 0 ? difference : Num(a["estimatedPrice"]).CompareTo(Num(b["estimatedPrice"])); }
    /// <summary>
    /// 以预测投食分为基础，叠加预算可承受性、剩余提交次数和可持续性权重。
    /// 分数仅用于候选间排序，不是实际伤害或必然通关的证明；未知规划字段不获得相应奖励。
    /// </summary>
    public static KoishiPairMetrics EvaluatePair(JsonObject food, JsonObject beverage, JsonObject context, double? estimatedPrice = null)
    {
        var price = estimatedPrice ?? Price(food, beverage);
        var recipe = Obj(food["recipe"]); var drink = Obj(beverage["beverage"]);
        var level = Num(recipe["level"]) + Num(drink["level"]);
        if (!TryReadFeedScore(context["levelToDamage"], recipe["level"], drink["level"], out var feed))
            return new(false, 0, 0, level, price, double.NegativeInfinity);
        var evaluation = level >= 8 ? 4 : level >= 5 ? 3 : 2;
        var budget = NonNegativeInt(context["remainingBudget"]); var score = NonNegativeInt(context["remainingScore"]); var count = NonNegativeInt(context["remainingOrderCount"]);
        double? minimum = score > 0 && count != null ? Math.Max(1, Math.Ceiling(score.Value / (count.Value + 1))) : null;
        var budgetFit = budget == null ? 0 : price <= budget ? 1e9 : -Math.Max(0, price - budget.Value) * 10000;
        var attempts = minimum == null ? 0 : feed >= minimum ? 2e9 : -Math.Max(0, minimum.Value - feed) * 5e8;
        double budgetScore = 0;
        if (budget != null && score > 0 && feed > 0)
        {
            if (price > budget) budgetScore = -Math.Max(0, price - budget.Value) * 1e6;
            else
            {
                var sustainable = feed >= score || price * score <= budget * feed && !(count > 0 && budget - price < 120);
                budgetScore = (sustainable ? 3e9 : 0) + (feed >= score ? 1e9 : 0) + Round(feed * 1e6 / Math.Max(1, price));
            }
        }
        // 喜好和厌恶不影响破防后的原生分数。资源压力和加料数只作为项目资源策略的次级信号。
        var rank = budgetFit + attempts + budgetScore + feed * 1e7 - Math.Ceiling(Num(food["resourcePressure"]) * 10) - price - Arr(food["extraIngredients"]).Count;
        return new(true, feed, evaluation, level, price, rank);
    }

    /// <summary>严格读取完整 JSON 映射；不接受小数、负数、别名数字键、重复等级或非有限值。</summary>
    public static bool TryReadFeedScore(JsonNode? mapping, JsonNode? foodLevel, JsonNode? beverageLevel, out double score)
    {
        score = 0;
        if (mapping is not JsonObject table || table.Count is 0 or > 64
            || !Integer(foodLevel) || !Integer(beverageLevel) || Num(foodLevel) < 0 || Num(beverageLevel) < 0) return false;
        foreach (var item in table)
        {
            if (!int.TryParse(item.Key, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var level)
                || level < 0 || item.Key != level.ToString(System.Globalization.CultureInfo.InvariantCulture)
                || !Integer(item.Value) || Num(item.Value) < 0 || Num(item.Value) > 100000) return false;
        }
        if (!table.TryGetPropertyValue(Key(Num(foodLevel)), out var foodDamage)
            || !table.TryGetPropertyValue(Key(Num(beverageLevel)), out var beverageDamage)) return false;
        score = Num(foodDamage) + Num(beverageDamage);
        return true;
    }

    /// <summary>用于候选生成前的规则可用性检查；具体候选等级仍必须通过两次精确查表。</summary>
    public static bool HasDamageTable(JsonNode? mapping)
    {
        if (mapping is not JsonObject table || table.Count == 0) return false;
        var first = table.First().Key;
        return int.TryParse(first, out var level) && TryReadFeedScore(table, JsonValue.Create(level), JsonValue.Create(level), out _);
    }

    public static string PlanReason(JsonObject plan, JsonObject? planning = null)
    {
        var f = Obj(plan["food"]); var b = Obj(plan["beverage"]); var budget = Obj(plan["budget"]);
        var metrics = EvaluatePair(f, b, planning ?? Obj(plan["koishiPlanning"]), Num(plan["estimatedPrice"]));
        var text = plan["budget"] == null ? "预算未读取" : budget["remainingBudget"] == null ? $"预算未知，预计花费 {Key(Num(budget["estimatedPrice"]))}" : Num(budget["overBudget"]) > 0 ? $"预计花费 {Key(Num(budget["estimatedPrice"]))}，超预算 {Key(Num(budget["overBudget"]))} / 剩余 {Key(Num(budget["remainingBudget"]))}" : $"预计花费 {Key(Num(budget["estimatedPrice"]))} / 剩余预算 {Key(Num(budget["remainingBudget"]))}";
        return metrics.Known ? $"古明地恋破防：保持原订单，按当前等级映射投食 {Key(metrics.FeedScore)} 分，等级合计 {Key(metrics.LevelSum)}，评价参考 {Key(metrics.EvaluationScore)}，{text}" : "古明地恋破防：当前等级计分映射未完整读取，等待规则刷新。";
    }
    public static string BudgetReason(JsonObject food, JsonObject beverage, JsonObject context)
    {
        var price = Price(food, beverage); var metrics = EvaluatePair(food, beverage, context, price); var feed = metrics.FeedScore;
        if (!metrics.Known) return "，当前等级计分映射未完整读取，暂停自动提交";
        var budget = NonNegativeInt(context["remainingBudget"]); var score = NonNegativeInt(context["remainingScore"]);
        var planning = RecommendationEngine.BuildKoishiFeedPlanningInfo(context);
        var scoreText = $"等级合计 {Key(metrics.LevelSum)}，评价参考 {Key(metrics.EvaluationScore)}，当前等级映射投食 {Key(feed)} 分" + (score == null ? "" : $" / 还需 {Key(score.Value)}");
        var budgetText = budget == null ? $"预算未知，预计花费 {Key(price)}" : $"预计花费 {Key(price)} / 当前预算 {Key(budget.Value)}";
        var attempts = planning["attemptsRemaining"] == null || planning["requiredScoreThisOrder"] == null ? "" : $"，剩余提交 {Key(Num(planning["attemptsRemaining"]))} 次，本轮至少 {Key(Num(planning["requiredScoreThisOrder"]))} 分";
        var sustainability = Obj(Clone(context)); sustainability["estimatedPrice"] = price; sustainability["estimatedFeedScore"] = feed;
        var risk = score != null && budget != null && feed > 0 && !RecommendationEngine.IsKoishiFeedPlanSustainable(sustainability) ? "，该组合偏贵，仅在没有更省预算方案时使用" : "";
        return $"，{scoreText}，{budgetText}{attempts}{risk}";
    }
}
