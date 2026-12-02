using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

public static partial class OrderRecommendationService
{
    private static bool BaseMatch(JsonObject f, JsonObject rule) => !Bool(rule["requiresBaseOrderMatch"]) || Bool(f["meetsRequiredFood"]);
    private static bool NegativeSafe(JsonObject f, JsonObject rule, string required)
    {
        var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (Bool(rule["preferYuyukoPositiveSpell"]) || mode == "retake-tag-order") return YuyukoEvaluation.NegativeTags(f, required).Length == 0;
        if (mode == "story-level-sum") return true;
        // 恋破防的原生加分只读取料理/酒水等级映射；标签厌恶不参与该回调，不能继续据此排除方案。
        if (!Bool(rule["requiresHighEvaluation"])) return true;
        var positive = Strings(f["matchedPositiveTags"]).ToHashSet(StringComparer.Ordinal);
        var forced = WackyEvaluation.ForcedFoodNegativeTag(rule);
        return !Strings(f["matchedNegativeTags"]).Any(tag => tag != required && !positive.Contains(tag)
            && (forced.Length == 0 || tag != forced));
    }
    /// <summary>强制和禁止加料均按精确材料编号验证；损坏或重复的规则编号不能被当作空规则放行。</summary>
    private static bool ExtrasAllowed(JsonObject f, JsonObject rule)
    {
        var required = Arr(rule["requiredExtraIngredientIds"]); var forbidden = Arr(rule["forbiddenExtraIngredientIds"]); var ids = Objects(f["extraIngredients"]).Select(x => Num(x["id"])).ToArray();
        if (required.Concat(forbidden).Any(x => !Integer(x) || Num(x) < 0) || Numbers(required).Distinct().Count() != required.Count || Numbers(forbidden).Distinct().Count() != forbidden.Count) return false;
        return Numbers(required).All(x => ids.Count(y => y == x) == 1) && Numbers(forbidden).All(x => !ids.Contains(x));
    }
    private static bool FoodAllowed(JsonObject f, JsonObject rule, HashSet<string> rejected, string required)
    {
        if (!BaseMatch(f, rule) || !NegativeSafe(f, rule, required) || !ExtrasAllowed(f, rule) || Str(rule["blockingReason"]).Length > 0) return false;
        var target = Obj(rule["foodTarget"]); if (Str(target["enforcement"]) != "require") return true;
        if (!SpecialBusinessRules.MatchesFoodTarget(f["activeTags"], target)) return false;
        var key = SpecialBusinessRules.RejectedRecipeKey(target["tags"], Field(f, "recipe", "id"), Field(f, "recipe", "recipeId"), Objects(f["extraIngredients"]).Select(x => Num(x["id"]))); return key.Length == 0 || !rejected.Contains(key);
    }
    private static IEnumerable<JsonObject> FilterPlans(JsonObject[] plans, JsonObject rule)
    {
        if (Str(rule["blockingReason"]).Length > 0) return Enumerable.Empty<JsonObject>();
        if (Str(Obj(rule["foodTarget"])["enforcement"]) != "require" && Count(rule, "requiredExtraIngredientIds") == 0 && Count(rule, "forbiddenExtraIngredientIds") == 0 && !Bool(rule["requiresBaseOrderMatch"]) && !Bool(rule["requiresHighEvaluation"]) && !Bool(rule["koishiShieldRule"])) return plans;
        return plans.Where(p => SafePlan(p, rule));
    }
    /// <summary>
    /// 在已生成方案上复核特殊经营的组合约束，包括原订单、加料及预测评价。
    /// 这里只判定方案与规则是否相容；实时库存、对象身份和副作用准入仍由执行侧复核。
    /// </summary>
    public static bool SafePlan(JsonObject p, JsonObject rule)
    {
        if (p["food"] is not JsonObject f || p["beverage"] is not JsonObject b || Str(p["bucket"]) == "blocked" || Str(rule["blockingReason"]).Length > 0) return false;
        var target = Obj(rule["foodTarget"]);
        if (Str(target["enforcement"]) == "require" && !SpecialBusinessRules.MatchesFoodTarget(f["activeTags"], target) || !ExtrasAllowed(f, rule)) return false;
        if (Bool(rule["requiresBaseOrderMatch"]) && (!Bool(f["meetsRequiredFood"]) || !Bool(b["meetsRequiredBeverage"]))) return false;
        if (Bool(rule["koishiShieldRule"]) && !KoishiEvaluation.IsShieldPair(f, b, rule)) return false;
        if (Bool(rule["preferKoishiDamage"]) && !KoishiEvaluation.TryReadFeedScore(rule["koishiLevelToDamage"],
            Obj(f["recipe"])["level"], Obj(b["beverage"])["level"], out _)) return false;
        var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (mode != "none") return YuyukoEvaluation.IsProgressPlan(p, mode);
        if (Bool(rule["preferYuyukoPositiveSpell"])) return YuyukoEvaluation.IsPositiveSpellPlan(p);
        if (!Bool(rule["requiresHighEvaluation"])) return true;
        var evaluation = NativeEvaluation.EvaluateCandidatePair(f, b, p["demand"]);
        return WackyEvaluation.HighEvaluationAllowed(rule, evaluation,
            evaluation.NegativeCount > 0 && WackyEvaluation.ForcedFoodNegativeTag(rule).Length > 0
                ? NativeEvaluation.MatchedNegativeTags(f, p["demand"], true) : System.Array.Empty<string>());
    }

    /// <summary>轻量执行资格与公共 JSON 入口共用同样规则；不为筛选临时建立完整方案值树。</summary>
    private static bool SafePlanValue(RecommendationEngine.RarePlanValue p, JsonObject rule)
    {
        if (p.IsBlocked || Str(rule["blockingReason"]).Length > 0 || Bool(rule["preferKoishiDamage"]) && !p.SpecialKnown) return false;
        var f = p.Food; var b = p.Beverage; var target = Obj(rule["foodTarget"]);
        if (Str(target["enforcement"]) == "require" && !SpecialBusinessRules.MatchesFoodTarget(f["activeTags"], target) || !ExtrasAllowed(f, rule)) return false;
        if (Bool(rule["requiresBaseOrderMatch"]) && p.Evaluation.BaseDemandScore != 2) return false;
        if (Bool(rule["koishiShieldRule"]) && !KoishiEvaluation.IsShieldPair(f, b, rule)) return false;
        var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (mode == "story-level-sum") return p.Evaluation.BaseDemandScore == 2 && YuyukoEvaluation.StoryScore(YuyukoEvaluation.LevelSum(f, b)) is >= 3 and <= 4;
        if (mode == "retake-tag-order") return p.Evaluation.BaseDemandScore == 2 && p.Evaluation.NegativeCount == 0 && p.Evaluation.EvaluationScore >= 3;
        if (Bool(rule["preferYuyukoPositiveSpell"])) return p.Evaluation.BaseDemandScore == 2 && p.Evaluation.NegativeCount == 0 && p.Evaluation.EvaluationScore >= 4;
        return !Bool(rule["requiresHighEvaluation"]) || WackyEvaluation.HighEvaluationAllowed(rule,
            p.Evaluation, p.FoodValue.NativeNegativeTags);
    }
    private static string IngredientLabel(double id) => id == 5002 ? "噗噗呦果" : id == 5005 ? "辣椒水" : $"#{Key(id)}";

    /// <summary>保留每侧最高喜恶贡献及能触发事件保底的候选，满足原有硬约束后再进入精确配对。</summary>
    private static JsonObject[] AddNightCandidates(JsonObject[] baseline, JsonObject[] candidates, JsonObject demand,
        JsonObject context, bool food)
    {
        var customer = Obj(demand["customer"]);
        var active = Numbers(context["nightEffectIds"]).ToHashSet();
        var tag = Str(context[food ? "nightCultureTag" : "nightAlcoholTag"]);
        var floor = active.Contains(food ? 24 : 62);
        var nativeFloors = context[food ? "nightFoodFloors" : "nightDrinkFloors"];
        var eligible = candidates.Where(c => NormalTargetSelector.NoHardFailures(c))
            .Select(c => (Candidate: c, Floor: Math.Max(floor && Strings(c["activeTags"]).Contains(tag) ? 4 : 0,
                    NightCookerEvaluation.MatchedFloor(nativeFloors, Strings(c["activeTags"]))),
                Tune: NightCookerEvaluation.PreferenceScore(c, customer, food))).ToArray();
        return baseline.Concat(eligible.Where(x => x.Floor > 0).OrderByDescending(x => x.Floor).ThenBy(x => Num(x.Candidate[food ? "recipe" : "beverage"]?["price"]))
            .Take(12).Select(x => x.Candidate)).Concat(eligible.OrderByDescending(x => x.Tune)
            .ThenBy(x => Num(x.Candidate[food ? "recipe" : "beverage"]?["price"])).Take(16).Select(x => x.Candidate)).Distinct().ToArray();
    }
    private static JsonObject AddReasons(JsonObject plan, JsonObject rule, JsonObject sort, JsonObject? planning = null)
    {
        // 私有调用方传入本轮刚生成的独立方案，可直接补充解释；不是外部输入或候选缓存值。
        // 避免为一两条解释再次复制料理、酒水、材料和所有条件。
        var p = plan; var reason = ""; var target = Obj(rule["foodTarget"]); var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (p["food"] != null && p["beverage"] != null && Str(p["bucket"]) != "blocked")
        {
            if (Count(rule, "requiredExtraIngredientIds") > 0) reason = $"特殊经营强制加料：{string.Join("、", Numbers(rule["requiredExtraIngredientIds"]).Select(IngredientLabel))}";
            else if (Count(rule, "forbiddenExtraIngredientIds") > 0) reason = $"特殊经营禁止额外加料：{string.Join("、", Numbers(rule["forbiddenExtraIngredientIds"]).Select(IngredientLabel))}";
            else if (Str(target["enforcement"]) != "none") reason = Str(target["match"]) == "all" ? $"特殊经营目标：同时满足 {string.Join("、", Strings(target["tags"]))}" : $"特殊经营目标：满足 {string.Join("、", Strings(target["tags"]))} 中至少一个";
            else if (mode != "none") reason = YuyukoEvaluation.ProgressReason(p, mode);
            else if (Bool(rule["preferYuyukoPositiveSpell"])) reason = YuyukoEvaluation.PositiveReason(p);
            else if (Bool(rule["preferKoishiDamage"])) reason = KoishiEvaluation.PlanReason(p, planning);
            if (reason.Length > 0) p["reasons"] = Array(new[] { reason }.Concat(Strings(p["reasons"]).Where(x => x != reason)));
        }
        if (RecommendationEngine.IsMissionRecipeExecutionPlan(p, sort)) p["reasons"] = Array(new[] { "任务料理置顶" }.Concat(Strings(p["reasons"]).Where(x => x != "任务料理置顶")));
        return p;
    }
    private static IEnumerable<string> SpecialBlockedMessages(JsonObject[] raw, JsonObject[] safe, JsonObject rule)
    {
        if (Str(rule["blockingReason"]).Length > 0) return new[] { Str(rule["blockingReason"]) };
        var target = Obj(rule["foodTarget"]); var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (safe.Any(p => Str(p["bucket"]) != "blocked") || raw.Length == 0 || Str(target["enforcement"]) != "require" && Count(rule, "requiredExtraIngredientIds") == 0 && Count(rule, "forbiddenExtraIngredientIds") == 0 && !Bool(rule["requiresBaseOrderMatch"]) && !Bool(rule["requiresHighEvaluation"]) && !Bool(rule["preferYuyukoPositiveSpell"]) && mode == "none") return System.Array.Empty<string>();
        if (mode != "none") return YuyukoEvaluation.BlockedMessages(raw, mode);
        if (Bool(rule["preferYuyukoPositiveSpell"])) return YuyukoEvaluation.BlockedMessages(raw, "none", true);
        var messages = new List<string>();
        if (Str(target["enforcement"]) == "require") messages.Add(Str(target["match"]) == "all" ? $"特殊经营要求料理同时满足目标 Tag：{string.Join("、", Strings(target["tags"]))}。" : $"特殊经营要求料理满足以下任一目标 Tag：{string.Join("、", Strings(target["tags"]))}。");
        if (Count(rule, "requiredExtraIngredientIds") > 0) messages.Add($"特殊经营要求料理额外加入材料：{string.Join("、", Numbers(rule["requiredExtraIngredientIds"]).Select(IngredientLabel))}。");
        if (Count(rule, "forbiddenExtraIngredientIds") > 0) messages.Add($"特殊经营禁止把以下材料作为额外加料：{string.Join("、", Numbers(rule["forbiddenExtraIngredientIds"]).Select(IngredientLabel))}。");
        if (Bool(rule["requiresBaseOrderMatch"])) messages.Add("特殊经营要求先满足原订单料理和酒水。");
        if (Bool(rule["requiresHighEvaluation"])) messages.Add(WackyEvaluation.ForcedFoodNegativeTag(rule) is { Length: > 0 } forced
            ? $"特殊经营要求最高评价，至少需要 {Key(Num(rule["highEvaluationMinPreferenceMatches"]))} 个喜好命中；仅允许强制料理目标「{forced}」的厌恶扣分，扣分后仍须达到完美（ExGood）。"
            : $"特殊经营要求最高评价，当前组合至少需要 {Key(Num(rule["highEvaluationMinPreferenceMatches"]))} 个喜好命中且不能包含厌恶 Tag。");
        return messages;
    }
    private static bool BudgetBlocks(JsonNode? budget, string policy) => policy == "block" && budget != null && Bool(Obj(budget)["willPayMoney"], true) && NullableNumber(Obj(budget)["remainingBudget"]) != null;
    private static bool CanPair(JsonObject candidate, IEnumerable<JsonObject> other, bool food, JsonNode? budget, string policy)
    {
        if (policy == "block" && !Bool(Obj(budget)["willPayMoney"], true)) return false;
        if (!BudgetBlocks(budget, policy)) return true;
        var available = Math.Max(0, Math.Truncate(Num(Obj(budget)["remainingBudget"])));
        return other.Any(x => NormalTargetSelector.NoHardFailures(x) && Math.Max(0, Field(candidate, food ? "recipe" : "beverage", "price") + Field(x, food ? "beverage" : "recipe", "price")) <= available);
    }
    /// <summary>
    /// 批量筛选共享另一侧的可配对价格下界，避免每个候选重新扫描所有方案和条件。
    /// 仅在已知预算的阻止策略下使用下界；未知预算、忽略/警告策略及不付款行为保持原规则。
    /// 价格必须先相加再截零，不能分别截零，否则负价边界会改变原业务语义。
    /// </summary>
    private static Func<JsonObject, bool> PairEligibility(JsonObject[] other, bool food, JsonNode? budget, string policy)
    {
        if (policy == "block" && !Bool(Obj(budget)["willPayMoney"], true)) return _ => false;
        if (!BudgetBlocks(budget, policy)) return _ => true;
        var prices = other.Where(candidate => NormalTargetSelector.NoHardFailures(candidate))
            .Select(x => Field(x, food ? "beverage" : "recipe", "price")).ToArray();
        if (prices.Length == 0) return _ => false;
        var minimum = prices.Min(); var available = Math.Max(0, Math.Truncate(Num(Obj(budget)["remainingBudget"])));
        return candidate => Math.Max(0, Field(candidate, food ? "recipe" : "beverage", "price") + minimum) <= available;
    }
    private static IEnumerable<string> BlockedPlanMessages(JsonObject[] plans, JsonNode? budget, string policy)
    {
        if (plans.Any(p => Str(p["bucket"]) != "blocked")) return System.Array.Empty<string>();
        if (plans.Length > 0) return plans.SelectMany(p => Objects(p["conditionResults"])).Where(r => Str(r["status"]) == "fail" && Str(r["severity"]) == "hard").Select(r => Str(r["detail"])).Distinct(StringComparer.Ordinal).Take(3);
        if (policy == "block" && !Bool(Obj(budget)["willPayMoney"], true)) return new[] { "稀客当前不会付款。" };
        return BudgetBlocks(budget, policy) ? new[] { "没有可搭配且不超预算的料理/酒水组合。" } : System.Array.Empty<string>();
    }
    private static (JsonObject Food, JsonObject Beverage)? MissionPair(JsonObject[] foods, JsonObject[] beverages, JsonNode? budget, string policy, JsonObject sort)
    {
        foreach (var f in foods)
        {
            if (!RecommendationEngine.IsMissionRecipeFoodCandidate(f, sort) || !NormalTargetSelector.NoHardFailures(f)) continue;
            foreach (var b in beverages)
                if (NormalTargetSelector.NoHardFailures(b) && Bool(b["meetsRequiredBeverage"]) && CanPair(f, new[] { b }, true, budget, policy)) return (f, b);
        }
        return null;
    }
    /// <summary>
    /// 在配对资格过滤后构造有界执行候选集；特殊评价扩大搜索窗口，钉选在截断前提升。
    /// 任务候选仅在本身合格时补入首位，避免普通截断丢失任务目标，也不绕过资源约束。
    /// </summary>
    private static JsonObject[] ExecutionCandidates(JsonObject[] candidates, JsonObject[] other, bool food, JsonNode? budget, string policy, JsonObject sort, JsonObject? mission)
    {
        var canPair = PairEligibility(other, food, budget, policy);
        var eligible = candidates.Where(x => NormalTargetSelector.NoHardFailures(x) && canPair(x)).ToArray();
        var expanded = Bool(sort["specialPreferDamageLevel"]) || Bool(sort["specialPreferYuyukoPositiveSpell"]) || sort["specialYuyukoProgressEvaluationMode"] != null;
        var limit = expanded ? food ? 96 : 48 : food ? 24 : 16;
        var ranked = eligible.Select((x, i) => (Candidate: x, Index: i, Rank: PinRank(x, sort, food))).Where(x => x.Rank > 0).OrderByDescending(x => x.Rank).ThenBy(x => x.Index).Select(x => x.Candidate);
        var selected = ranked.Concat(eligible).Distinct().Take(limit).ToArray();
        return mission != null && eligible.Contains(mission) && !selected.Contains(mission) ? new[] { mission }.Concat(selected).Take(limit).ToArray() : selected;
    }
    private static double PinRank(JsonObject c, JsonObject sort, bool food)
    {
        double rank = 0; var kind = food ? "recipe" : "beverage"; var matches = Count(c, food ? "matchedPositiveTags" : "matchedTags"); var stock = Num(c["ownedQuantity"]) == -1 ? 99 : Math.Min(Num(c["ownedQuantity"]), 99);
        if (Bool(sort["specialPreferDamageLevel"]))
        {
            // 破防后的候选预选也必须使用真实等级映射，否则喜好很多但投食分低的变体
            // 会在 96/48 截断前挤走高分候选。重复查同级得到两倍贡献，只用于单侧预选；
            // 最终配对仍以料理、酒水各自等级精确查表并执行完整预算规划。
            var level = Obj(c[kind])["level"];
            if (KoishiEvaluation.TryReadFeedScore(sort["specialKoishiLevelToDamage"], level, level, out var doubled))
                rank = Math.Max(rank, 10000 + doubled * 50000 + Field(c, kind, "level") * 100
                    - Math.Min(Field(c, kind, "price"), 999) + (food ? -Math.Ceiling(Num(c["resourcePressure"]) * 10) - Count(c, "extraIngredients") : stock));
        }
        if (Bool(sort["specialPreferYuyukoPositiveSpell"])) rank = Math.Max(rank, YuyukoRank(c, sort, food, "retake-tag-order"));
        if (sort["specialYuyukoProgressEvaluationMode"] != null) rank = Math.Max(rank, YuyukoRank(c, sort, food, Str(sort["specialYuyukoProgressEvaluationMode"])));
        if (food && Bool(c["customRecipePinned"])) rank = Math.Max(rank, 40);
        var special = SpecialRank(c, sort, food); if (special > 0) rank = Math.Max(rank, (food ? 30 : 20) + special);
        return rank;
    }
    private static double YuyukoRank(JsonObject c, JsonObject sort, bool food, string mode)
    {
        if (mode == "retake-tag-order") return food ? YuyukoEvaluation.PositiveFoodRank(c, Str(sort["specialYuyukoRequiredFoodTag"])) : YuyukoEvaluation.PositiveBeverageRank(c, Str(sort["specialYuyukoRequiredBeverageTag"]));
        if (!Bool(c[food ? "meetsRequiredFood" : "meetsRequiredBeverage"])) return 0;
        var kind = food ? "recipe" : "beverage";
        return 10000 + Field(c, kind, "level") * 1000 + Math.Min(Field(c, kind, "price"), 999) + (food ? -Math.Ceiling(Num(c["resourcePressure"]) * 10) - Count(c, "extraIngredients") : Num(c["ownedQuantity"]) == -1 ? 99 : Math.Min(Num(c["ownedQuantity"]), 99));
    }
    private static int SpecialRank(JsonObject c, JsonObject sort, bool food) => Strings(c["activeTags"]).Count(Strings(sort[food ? "specialTargetFoodTags" : "specialTargetBeverageTags"]).Contains);
}
