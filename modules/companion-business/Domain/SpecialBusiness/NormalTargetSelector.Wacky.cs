using MystiaStewardCompanion.Business.Domain.Orders;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

public static partial class NormalTargetSelector
{
    /// <summary>怪诞经营按普通替代、精确原订单、本体未破防、本体破防四条独立路径选择。</summary>
    private static JsonObject SelectWacky(SelectionInput args, OrderCandidateCache cache)
    {
        var s = Obj(args["specialBusiness"]); var o = Obj(args["order"]); var data = Obj(args["data"]);
        if (args["runtime"] == null || Str(data["source"]) != "runtime") return Empty("特殊经营自动化等待运行时推荐数据后再选择普客执行目标。");
        var context = Context(args); if (context == null) return Empty();
        if (SpecialBusinessRules.PhaseThree(Str(s["phase"])) && Str(o["specialBusinessRole"]).Trim() == SpecialBusinessRules.KoishiRole)
        {
            var rule = SpecialBusinessRules.BuildOrderRule(s, SpecialBusinessRules.KoishiRole);
            if (Str(rule["blockingReason"]).Length > 0) return Empty(Str(rule["blockingReason"]));
            return Bool(s["wackyKoishiShieldBroken"])
                ? WackyBroken(args, o, s, context, data, rule, cache) : WackyBody(args, o, s, context, data, rule, cache);
        }
        var tags = Array(SpecialBusinessRules.NormalizeTags(s["foodTargetTags"]));
        var countdown = tags.Count > 0 ? SpecialBusinessRules.CountdownDeferral(s) : ""; if (countdown.Length > 0) return Empty(countdown);
        // 阶段二缺少可证明升档的后置效果，原规则始终拒绝普客提交。直接返回既有原因，
        // 不为不断变化的观察时间/倒计时创建无实际求解价值的完整参数缓存条目。
        // 上方实时倒计时检查仍优先，保持原阻断原因及返回顺序。
        if (SpecialBusinessRules.PhaseTwo(Str(s["phase"])))
            return Empty("怪诞第二阶段普客要求最高评价；普通精确订单基础最高为满意，当前未采集足以确认升档的后置效果，暂停自动提交。");
        if (SpecialBusinessRules.PhaseThree(Str(s["phase"])))
            return WackyExact(args, o, s, context, data, Strings(args["rejectedRecipeKeys"]), cache);
        var customer = SyntheticCustomer(o, data, false, null);
        var demand = Demand(customer, SpecialBusinessRules.TextOr(First(Strings(customer["positiveTags"])), First(Strings(tags))), First(Strings(customer["beverageTags"])), Object(("enforcement", tags.Count > 0 ? "require" : "none"), ("match", "any"), ("tags", tags)));
        // 第一阶段在上面的能力/阶段/倒计时门禁通过后，仅依赖目录、已解析需求、候选上下文、
        // 目标标签和拒绝配方。进度、观察时间、物理锅状态及订单身份不参与下方评分，不能令
        // 每批订单重新搜索全目录。原始点单ID只由CachedSelection在返回时重新绑定。
        // 私有键仅合并食材>=5/-1的零压力区间；酒水库存参与排序，必须保持精确数量。
        var input = Object(("kind", "wacky-preference-selection"), ("data", data), ("demand", demand),
            ("context", context), ("tags", tags), ("rejectedRecipeKeys", args["rejectedRecipeKeys"]));
        OrderRecommendationService.NormalizeProjectionIngredientPressure(Obj(input["context"]));
        return CachedSelection(cache, input, args, () => WackyPreferenceTarget(args, o, data, demand, context, tags,
            Strings(args["rejectedRecipeKeys"]), input, cache));
    }

    /// <summary>
    /// 第一阶段原有完整候选与评分路径。缓存只避开重复求解，不改变候选上限、稳定排序、
    /// 拒绝配方过滤或至少3个有效喜好命中的原生推进条件。
    /// </summary>
    private static JsonObject WackyPreferenceTarget(SelectionInput args, JsonObject o, JsonObject data, JsonObject demand,
        JsonObject context, JsonArray tags, string[] rejected, JsonObject selectionInput, OrderCandidateCache cache)
    {
        // 酒水数量只在酒水候选及配对排序中读取，料理的搜索、条件和稳定排序均不读取它。
        // 因此送一杯酒仍须重新计算最终配对，却可复用完全相同的料理短名单。这里只改私有
        // 键，实际搜索继续使用完整context；不改酒水排序，也不将酒水数量近似成库存区间。
        var foodInput = Obj(Clone(selectionInput)); Obj(foodInput["context"]).Remove("ownedBeverageQty");
        var foods = Objects(cache.NormalFoodSelection(foodInput, () =>
        {
            var eligible = Objects(cache.Food(data, demand, context)).Where(x => NoHardFailures(x) && NightCookingRules.CanServeFood(x, context, rare: false));
            if (tags.Count > 0) eligible = eligible.Where(x => WackyCandidateAllowed(x, tags, rejected));
            // 与配对阶段的料理侧使用相同的稳定排序和48项窗口，保留同分遍历先后顺序。
            // 缓存这些最终参与配对的值树，不为全部中间候选扩大内存或改变64/16的Beam边界。
            return Array(Shortlist(eligible, context, f => WackyFoodScore(f, tags)));
        }));
        var beverages = Objects(cache.Beverage(data, demand, context)).Where(x => NoHardFailures(x));
        var pairs = new RankedPairs(args, context, foods, beverages, f => WackyFoodScore(f, tags), PreferenceBeverageScore,
            (f, b) => KoishiEvaluation.NormalPhaseOneScore(f, b) * 1e6 + (SpecialBusinessRules.MatchesTags(f["activeTags"], tags, "any") ? 20000 : 0) + WackyFoodScore(f, tags) + PreferenceBeverageScore(b),
            (f, b) => KoishiEvaluation.NormalPhaseOneScore(f, b) >= 3);
        var best = pairs.Best;
        var text = string.Join("、", Strings(tags));
        if (best == null) return Empty(tags.Count > 0 ? $"当前怪诞料理目标 Tag 为 {text}，没有可制作且未被实机判定失败的普客替代料理。" : "当前没有可用于怪诞料理大赛高评价的普客替代料理/酒水组合。");
        if (KoishiEvaluation.NormalPhaseOneScore(best.Value.Food, best.Value.Beverage) < 3) return Empty("怪诞料理大赛第一阶段需要至少 3 个有效喜好 Tag 命中（料理不计流行喜爱），当前普客没有稳定推进组合。");
        return pairs.Project((food, drink) =>
        {
            var matches = Count(food, "matchedPositiveTags") + Count(drink, "matchedTags");
            return Target(o, food, drink, tags.Count > 0 ? $"怪诞目标 Tag：{text}，高评价命中 {matches} 个喜好 Tag" : $"怪诞高评价命中 {matches} 个喜好 Tag", Object(("specialTargetFoodTags", tags)));
        });
    }
    /// <summary>
    /// 未破防本体只使用场上已揭示的偏好；缺少料理或酒水正面标签时停止选择。
    /// 忽略单个必需标签条件后，使用原生料理净喜好阈值和全部酒水标签要求。
    /// </summary>
    private static JsonObject WackyBody(SelectionInput args, JsonObject o, JsonObject s, JsonObject context, JsonObject data, JsonObject rule, OrderCandidateCache cache)
    {
        var foodsTags = SpecialBusinessRules.NormalizeTags(s["wackyKoishiFoodPreferenceTags"]); var hates = SpecialBusinessRules.NormalizeTags(s["wackyKoishiFoodHateTags"]); var beverageTags = SpecialBusinessRules.NormalizeTags(s["wackyKoishiBeveragePreferenceTags"]);
        if (foodsTags.Length == 0 || beverageTags.Length == 0) return Empty($"怪诞料理三阶段古明地恋本体需要先读取场上揭示的正面料理 Tag 和酒水 Tag，暂不自动提交，避免继续触发差评。\n已读取：正面料理 {(foodsTags.Length > 0 ? string.Join("、", foodsTags) : "无")}；厌恶料理 {(hates.Length > 0 ? string.Join("、", hates) : "无")}；酒水 {(beverageTags.Length > 0 ? string.Join("、", beverageTags) : "无")}。");
        var customer = Customer(Num(o["guestId"], -1), SpecialBusinessRules.TextOr(Str(o["guestName"]), "怪诞料理大赛 · 古明地恋本体"), foodsTags, hates, beverageTags); var demand = Demand(customer, First(foodsTags), First(beverageTags));
        // 当前能力和线索完整性已在外层检查。只有完整规则、解析后的需求和候选资源影响
        // 破盾选择；HUD计时/观察版本不参与评分，不能让同一本体每次采样都重搜全目录。
        var input = Object(("kind", "wacky-shield-selection"), ("data", data), ("context", context),
            ("demand", demand), ("rule", rule));
        OrderRecommendationService.NormalizeProjectionIngredientPressure(Obj(input["context"]));
        return CachedSelection(cache, input, args, () =>
        {
        double FoodScore(JsonObject f) => Count(f, "matchedPositiveTags") * 4000 - Count(f, "matchedNegativeTags") * 20000 + Number(f, "recipe", "level") * 120 + Number(f, "recipe", "price") + Count(f, "extraIngredients") * 40 - Num(f["resourcePressure"]);
        double BeverageScore(JsonObject b) => Count(b, "matchedTags") * 3500 + Number(b, "beverage", "level") * 100 + Number(b, "beverage", "price") + Stock(b, 20);
        // 与第一阶段相同：精确酒水数量变化只重算酒水与配对。保留原筛选和稳定48项窗口，
        // 料理侧不读取酒水数量；其余目录、上下文和揭示规则全部保留在短名单键中。
        var foodInput = Obj(Clone(input)); Obj(foodInput["context"]).Remove("ownedBeverageQty");
        var foods = Objects(cache.NormalFoodSelection(foodInput, () => Array(Shortlist(Objects(cache.Food(data, demand, context))
            .Where(x => NoHardFailures(x, "food.required-tag") && NightCookingRules.CanServeFood(x, context, rare: false)
                && Count(x, "matchedPositiveTags") - Count(x, "matchedNegativeTags") >= foodsTags.Length - 1), context, FoodScore))));
        var beverages = Objects(cache.Beverage(data, demand, context)).Where(x => NoHardFailures(x, "beverage.required-tag") && beverageTags.All(Strings(x["activeTags"]).Contains));
        var pairs = new RankedPairs(args, context, foods, beverages, FoodScore, BeverageScore,
            (f, b) => Count(f, "matchedPositiveTags") * 6000 + Count(b, "matchedTags") * 5000 + FoodScore(f) + BeverageScore(b),
            (f, b) => KoishiEvaluation.IsShieldPair(f, b, rule));
        var best = pairs.Best;
        if (best == null || !KoishiEvaluation.IsShieldPair(best.Value.Food, best.Value.Beverage, rule)) return Empty($"古明地恋本体当前没有满足料理净喜好及全部酒水线索的合法破盾组合。");
        return pairs.Project((food, drink) => Target(o, food, drink, $"古明地恋本体：料理净喜好达到揭示阈值，酒水完整覆盖 {string.Join("、", beverageTags)}。"));
        });
    }
    /// <summary>破防后固定原料理与酒水，只在可用加料组合间按剩余预算、目标分数和提交次数排序。</summary>
    private static JsonObject WackyBroken(SelectionInput args, JsonObject o, JsonObject s, JsonObject context, JsonObject data, JsonObject rule, OrderCandidateCache cache)
    {
        var recipe = Recipe(o, data); if (recipe == null) return Empty($"怪诞料理三阶段古明地恋本体已破防，但无法找到原订单料理 {FoodLabel(o)} 的配方数据。");
        var drink = Beverage(o, data); if (drink == null) return Empty($"怪诞料理三阶段古明地恋本体已破防，但无法找到原订单酒水 {BeverageLabel(o)} 的数据。");
        var customer = SyntheticCustomer(o, data, true, recipe["positiveTags"]);
        var demand = Demand(customer, SpecialBusinessRules.TextOr(First(Strings(customer["positiveTags"])), First(Strings(recipe["positiveTags"]))), SpecialBusinessRules.TextOr(First(Strings(customer["beverageTags"])), First(Strings(drink["tags"]))));
        var planning = Object(("remainingBudget", KoishiEvaluation.NonNegativeInt(o["fund"])), ("remainingScore", KoishiEvaluation.RemainingScore(s)), ("remainingOrderCount", KoishiEvaluation.NonNegativeInt(o["remainingOrderCount"])), ("levelToDamage", s["wackyKoishiLevelToDamage"]));
        // 破防规划必须保留预算、剩余分数/次数及原生映射。仅去掉不参与计算的观察身份；
        // Recipe的Last、Beverage的First解析及错误文案仍在本轮先执行，不能被缓存遮蔽。
        var input = Object(("kind", "wacky-broken-selection"), ("data", data), ("context", context),
            ("demand", demand), ("rule", rule), ("planning", planning),
            ("foodId", recipe["id"]), ("beverageId", drink["id"]));
        OrderRecommendationService.NormalizeProjectionIngredientPressure(Obj(input["context"]));
        return CachedSelection(cache, input, args, () =>
        {
        var exact = MatchingOrderData(data, Num(recipe["id"]), Num(drink["id"]));
        var foods = Objects(cache.Food(exact, demand, context)).Where(x => NoHardFailures(x, "food.required-tag") && Number(x, "recipe", "id") == Num(recipe["id"]));
        var beverages = Objects(cache.Beverage(exact, demand, context)).Where(x => NoHardFailures(x, "beverage.required-tag") && Number(x, "beverage", "id") == Num(drink["id"]));
        // 未知等级映射的 PairScore 为负无穷；展示堆统一排除这种无资格值，原主选仍走下方原生校验。
        var pairs = new RankedPairs(args, context, foods, beverages, f => Count(f, "matchedPositiveTags") * 10000 + Number(f, "recipe", "level") * 500 - Num(f["resourcePressure"]), b => Count(b, "matchedTags") * 10000 + Number(b, "beverage", "level") * 500 - Number(b, "beverage", "price") + Stock(b, 20), (f, b) => KoishiEvaluation.PairScore(f, b, planning));
        var best = pairs.Best;
        if (best == null || !KoishiEvaluation.EvaluatePair(best.Value.Food, best.Value.Beverage, planning).Known) return Empty($"古明地恋本体已破防，但当前映射未覆盖原订单等级或没有合法制作方案。");
        return pairs.Project((food, beverage) => Target(o, food, beverage, $"古明地恋破防：保持原订单 {Str(recipe["name"])} / {Str(drink["name"])}，按预算内总分规划，料理 Lv.{Key(Number(food, "recipe", "level"))} / 酒水 Lv.{Key(Number(beverage, "beverage", "level"))}{KoishiEvaluation.BudgetReason(food, beverage, planning)}"));
        });
    }
    private static JsonObject WackyExact(SelectionInput args, JsonObject o, JsonObject s, JsonObject context, JsonObject data, string[] rejected, OrderCandidateCache cache)
    {
        var tags = Array(SpecialBusinessRules.NormalizeTags(s["foodTargetTags"])); var recipe = Recipe(o, data); if (recipe == null) return Empty($"怪诞料理大赛无法找到原订单料理 {FoodLabel(o)} 的配方数据。");
        var drink = Beverage(o, data); if (drink == null) return Empty($"怪诞料理大赛无法找到原订单酒水 {BeverageLabel(o)} 的数据。");
        var customer = SyntheticCustomer(o, data, true, recipe["positiveTags"]);
        var demand = Demand(customer, SpecialBusinessRules.TextOr(First(Strings(customer["positiveTags"])), SpecialBusinessRules.TextOr(First(Strings(recipe["positiveTags"])), First(Strings(tags)))), SpecialBusinessRules.TextOr(First(Strings(customer["beverageTags"])), First(Strings(drink["tags"]))), Object(("enforcement", tags.Count > 0 ? "require" : "none"), ("match", "any"), ("tags", tags)));
        var input = Object(("kind", "wacky-exact-selection"), ("data", data), ("context", context),
            ("demand", demand), ("originalRecipe", recipe), ("originalBeverage", drink),
            ("tags", tags), ("rejectedRecipeKeys", Array(rejected)));
        OrderRecommendationService.NormalizeProjectionIngredientPressure(Obj(input["context"]));
        return CachedSelection(cache, input, args, () =>
        {
        // 原逻辑在生成全目录后才按ID过滤。每个配方的Beam独立、最终全局排序无截断，
        // 因而可在搜索前剔除必定被过滤的其他ID，同时完整保留重复ID配方/酒水的原顺序。
        var exact = MatchingOrderData(data, Num(recipe["id"]), Num(drink["id"]));
        // 阶段三随从回调允许 Normal/Good/ExGood，并在目标 Tag 命中后改判 ExGood。
        // 两项原 ID 保证基础 Normal；额外喜好最多提高到 Good，无厌恶仍是项目保守策略。
        var foods = Objects(cache.Food(exact, demand, context)).Where(x => NoHardFailures(x, "food.required-tag") && Number(x, "recipe", "id") == Num(recipe["id"]) && Count(x, "matchedNegativeTags") == 0 && WackyCandidateAllowed(x, tags, rejected));
        var beverages = Objects(cache.Beverage(exact, demand, context)).Where(x => NoHardFailures(x, "beverage.required-tag") && Number(x, "beverage", "id") == Num(drink["id"]));
        double Evaluation(JsonObject f, JsonObject? b) => NativeEvaluation.EvaluateNormalOrder(true, true, true,
            Strings(recipe["positiveTags"]), Strings(f["activeTags"]), Strings(customer["positiveTags"]));
        double FoodScore(JsonObject f, bool target) => (target && SpecialBusinessRules.MatchesTags(f["activeTags"], tags, "any") ? 10000 : 0) + Evaluation(f, null) * 1000 + Number(f, "recipe", "level") * 40 + Number(f, "recipe", "price") - Num(f["resourcePressure"]);
        var pairs = new RankedPairs(args, context, foods, beverages, f => FoodScore(f, true), PreferenceBeverageScore, (f, b) => Evaluation(f, b) * 2000 + FoodScore(f, false) + PreferenceBeverageScore(b));
        var text = string.Join("、", Strings(tags));
        if (pairs.Best == null) return Empty($"怪诞料理大赛需要按原订单制作 {Str(recipe["name"])} / {Str(drink["name"])}{(tags.Count > 0 ? $"并满足当前怪诞 Tag {text}" : "")}，当前没有安全的高评价加料方案。");
        if (tags.Count == 0) return Empty("怪诞第三阶段随从目标 Tag 尚未完整读取，暂停自动提交。");
        return pairs.Project((food, beverage) => Target(o, food, beverage, $"怪诞第三阶段随从：保持原订单，基础评价至少普通，满足目标 Tag {text} 后由挑战回调改判最高评价。", Object(("specialTargetFoodTags", tags))));
        });
    }

    /// <summary>
    /// 将必定按原始成品ID筛掉的目录项提前剔除；所有同ID项和原枚举顺序均保留。
    /// 这与ExactData的单一已解析配方语义不同：目录可有重复ID，原算法仍会搜索全部同ID
    /// 配方并参与稳定排序，不能只保留Recipe的Last或Beverage的First而改变最终选择。
    /// 材料、标签优先级、画像及其他目录字段完整复制，实际context也保持原始值。
    /// </summary>
    private static JsonObject MatchingOrderData(JsonObject data, double foodId, double beverageId)
    {
        var exact = Obj(Clone(data));
        exact["recipes"] = Array(Objects(data["recipes"]).Where(x => Num(x["id"]) == foodId));
        exact["beverages"] = Array(Objects(data["beverages"]).Where(x => Num(x["id"]) == beverageId));
        return exact;
    }
    /// <summary>将运行时已拒绝的配方组合按目标标签和加料身份排除，避免同一条件下重复推荐已失败组合。</summary>
    private static bool WackyCandidateAllowed(JsonObject f, JsonArray tags, string[] rejected)
    {
        if (tags.Count > 0 && !SpecialBusinessRules.MatchesTags(f["activeTags"], tags, "any")) return false;
        var key = SpecialBusinessRules.RejectedRecipeKey(tags, Number(f, "recipe", "id"), Number(f, "recipe", "recipeId"), Objects(f["extraIngredients"]).Select(x => Num(x["id"]))); return key.Length == 0 || !rejected.Contains(key);
    }
    private static double WackyFoodScore(JsonObject f, JsonArray tags) => (SpecialBusinessRules.MatchesTags(f["activeTags"], tags, "any") ? 10000 : 0) + Count(f, "matchedPositiveTags") * 600 - Count(f, "matchedNegativeTags") * 5000 + Number(f, "recipe", "level") * 40 + Number(f, "recipe", "price") - Num(f["resourcePressure"]);
    private static double PreferenceBeverageScore(JsonObject b) => Count(b, "matchedTags") * 300 + Number(b, "beverage", "level") * 20 + Number(b, "beverage", "price") + Stock(b, 20);
}
