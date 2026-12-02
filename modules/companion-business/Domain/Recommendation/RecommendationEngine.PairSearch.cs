using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    /// <summary>
    /// 一次配对搜索的工作量。Visited 只统计确实建立轻量摘要的组合；Pruned 表示由预算下界或
    /// 原生评价等价组证明不能执行的组合；Materialized 只统计最终构造完整 JSON 的方案。
    /// 这些计数用于离线及宿主诊断，不表示游戏主线程耗时，也不参与任何执行许可。
    /// </summary>
    internal sealed class PairSearchWork
    {
        internal long Total;
        internal long Visited;
        internal long Pruned;
        internal long Materialized;
    }

    /// <summary>
    /// 候选级只读投影。料理、酒水及标签只解析一次；所有组合借用同一托管输入，不复制目录或解释。
    /// Source 只在最终输出边界复制，禁止把它重新挂到别的 JsonNode 父节点或原地修改。
    /// </summary>
    internal sealed class PairCandidate
    {
        internal readonly JsonObject Source;
        private readonly Func<JsonObject, JsonObject>? _materialize;
        internal readonly bool IsFood;
        internal readonly int Index;
        internal readonly NativeEvaluationResult Native;
        internal readonly NightCookerEvaluation? NightCookers;
        internal readonly int TunePreference;
        internal readonly bool MediumAlcohol;
        internal readonly int BeverageFloor;
        // 仅启用强制目标窄例外时，负分料理才保存有效厌恶标签；普通/其它模式不额外建集合。
        // 在候选层计算一次，避免配对组/最终轻量筛选为每个组合重复解析顾客偏好。
        internal readonly string[] NativeNegativeTags;
        internal readonly double Id, Price, Level, BaseCost, ExtraCost, Pressure, Stock, CustomOrder;
        internal readonly int Positive, Negative, ExtraCount, Warnings, Special, MatchedSpecial;
        internal readonly bool MeetsRequired, HardFailure, HasWarning, CustomPinned, Mission;

        internal PairCandidate(JsonObject source, bool food, int index, JsonObject demand, JsonObject sort,
            Func<JsonObject, JsonObject>? materialize = null, bool captureFoodNegatives = false, JsonObject? nightContext = null)
        {
            Source = source; IsFood = food; Index = index; _materialize = materialize;
            var item = Obj(source[food ? "recipe" : "beverage"]);
            Id = Num(item["id"]); Price = Num(item["price"]); Level = Num(item["level"]);
            BaseCost = Num(source["baseCost"]); ExtraCost = Num(source["extraCost"]);
            Pressure = Num(source["resourcePressure"]); Stock = InventoryRank(Num(source["ownedQuantity"]));
            Positive = Arr(source[food ? "matchedPositiveTags" : "matchedTags"]).Count;
            Negative = food ? Arr(source["matchedNegativeTags"]).Count : 0;
            ExtraCount = Arr(source["extraIngredients"]).Count;
            MeetsRequired = Bool(source[food ? "meetsRequiredFood" : "meetsRequiredBeverage"]);
            var conditions = Objects(source["conditionResults"]).ToArray();
            HardFailure = conditions.Any(c => Str(c["status"]) == "fail" && Str(c["severity"]) == "hard");
            HasWarning = conditions.Any(c => Str(c["status"]) == "warn");
            Warnings = conditions.Count(c => Str(c["status"]) is "warn" or "fail");
            Native = NativeEvaluation.EvaluateCandidatePair(food ? source : null, food ? null : source, demand);
            if (nightContext != null)
            {
                if (food) NightCookers = new(nightContext, source, rare: true);
                TunePreference = NightCookerEvaluation.PreferenceScore(source, Obj(demand["customer"]), food);
                if (!food) BeverageFloor = NightCookerEvaluation.MatchedFloor(nightContext["nightDrinkFloors"], Strings(source["activeTags"]));
                MediumAlcohol = !food && Strings(source["activeTags"]).Contains(Str(nightContext["nightAlcoholTag"]));
            }
            NativeNegativeTags = captureFoodNegatives && food && Native.NegativeCount > 0
                ? NativeEvaluation.MatchedNegativeTags(source, demand, true) : System.Array.Empty<string>();
            CustomPinned = food && Bool(source["customRecipePinned"]);
            CustomOrder = Num(source["customRecipeSortOrder"], 9007199254740991d);
            Mission = food && IsMissionRecipeFoodCandidate(source, sort);
            Special = Strings(source["activeTags"]).Count(Strings(sort[food ? "specialTargetFoodTags" : "specialTargetBeverageTags"]).Contains);
            MatchedSpecial = Arr(source["matchedSpecialFoodTargetTags"]).Count;
        }
        /// <summary>内部轻量视图只供计算；被选择的方案在此恢复独立的完整候选正文。</summary>
        internal JsonObject MaterializeSource() => _materialize?.Invoke(Source) ?? Obj(Clone(Source));
    }

    /// <summary>
    /// 组合的轻量值。保存候选引用与数值排序键，不提前构造 demand/food/beverage 的独立 JSON 树。
    /// Ordinal 记录原笛卡尔积位置，使堆选优、分组遍历及完整排序均保留原稳定并列顺序。
    /// </summary>
    internal sealed class RarePlanValue
    {
        internal readonly PairCandidate FoodValue, BeverageValue;
        internal JsonObject Food => FoodValue.Source;
        internal JsonObject Beverage => BeverageValue.Source;
        internal readonly JsonObject Demand, Context;
        internal readonly long Ordinal;
        internal readonly double EstimatedPrice;
        internal readonly string Bucket;
        internal readonly int WarningCount, Pin, Special;
        internal readonly NativeEvaluationResult Evaluation;
        internal readonly NightPrediction? Night;
        internal readonly bool Mission;
        internal readonly PairSearchWork Work;
        internal readonly JsonObject? Existing;
        internal double Score;
        // 已生成方案经公共排序入口重排时，继续使用同一组实际可达评价厨具的时间。
        internal double? CookTime => Night?.CookTime ?? NullableNumber(Existing?["estimatedBaseCookSeconds"]);
        internal double ReorderMetric => (Night?.ReorderContribution ?? NullableNumber(Existing?["reorderChanceContribution"]) ?? 0)
            - (Night?.ReorderExitPenalty ?? Num(Existing?["reorderExitPenalty"]));
        internal double SpecialScore;
        internal bool SpecialKnown = true;
        internal bool IsBlocked => Bucket == "blocked";

        internal RarePlanValue(PairCandidate food, PairCandidate beverage, JsonObject demand, JsonObject context,
            JsonObject sort, long ordinal, PairSearchWork work, JsonObject? existing = null)
        {
            FoodValue = food; BeverageValue = beverage; Demand = demand; Context = context; Ordinal = ordinal;
            Work = work; Existing = existing;
            EstimatedPrice = existing == null ? Math.Max(0, food.Price) + Math.Max(0, beverage.Price) : Num(existing["estimatedPrice"]);
            var budget = context["budget"] as JsonObject; var policy = Str(context["budgetPolicy"], "block");
            var remaining = NullableNonNegativeInt(budget?["remainingBudget"]);
            var budgetFailure = budget != null && policy != "ignore"
                && (!Bool(budget["willPayMoney"], true) || remaining != null && EstimatedPrice > remaining);
            var hard = food.HardFailure || beverage.HardFailure || budgetFailure && policy == "block"
                || food.NightCookers is { HasModels: false };
            var warning = food.HasWarning || beverage.HasWarning || budgetFailure && policy != "block";
            Bucket = existing != null ? Str(existing["bucket"]) : hard ? "blocked"
                : food.MeetsRequired && beverage.MeetsRequired ? warning ? "tradeoff" : "complete" : "preference";
            WarningCount = existing != null ? Arr(existing["warnings"]).Count
                : food.Warnings + beverage.Warnings + (budgetFailure ? 1 : 0);
            Evaluation = NativeEvaluation.Combine(food.Native, beverage.Native);
            if (food.NightCookers != null)
            {
                Night = food.NightCookers.Predict(Evaluation.EvaluationScore,
                    Math.Clamp(food.TunePreference + beverage.TunePreference, 0, 4), beverage.MediumAlcohol, rare: true, beverage.BeverageFloor, beverage.Id);
                if (Bool(context["nightStandardEvaluation"])) Evaluation = Evaluation with { EvaluationScore = Night.Value.Score };
            }
            Mission = !IsBlocked && food.Mission && !food.HardFailure && !beverage.HardFailure && beverage.MeetsRequired
                && (existing == null || !HasHardFailures(Arr(existing["conditionResults"])));
            Special = food.Special + beverage.Special;
            if (!IsBlocked)
            {
                if (Bool(sort["specialPreferDamageLevel"])) Pin = 10000;
                if (Mission) Pin = Math.Max(Pin, 50);
                if (food.CustomPinned) Pin = Math.Max(Pin, 40);
            }
        }

        /// <summary>只有被保留的方案或确实需要的阻断解释才在此建立独立值树。</summary>
        internal JsonObject Materialize()
        {
            using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.PlanProjection);
            Work.Materialized++;
            var plan = Existing == null ? RarePlan(Demand, FoodValue.MaterializeSource(), Beverage, Context, ownedFood: true) : Obj(Clone(Existing));
            if (Night is { } night)
            {
                plan["bucket"] = Bucket;
                night.Write(plan, Context, Bool(Context["nightStandardEvaluation"]));
                if (!FoodValue.NightCookers!.HasModels)
                    Arr(plan["conditionResults"]).Add(Condition("food.night-cooker", "food", "fail", "hard", "厨具", NightCookingRules.NoCooker));
                else if (night.Reason.Length > 0) Arr(plan["reasons"]).Add(night.Reason);
            }
            return plan;
        }

        internal double Objective(int index) => index switch
        {
            0 => FoodValue.Positive, 1 => BeverageValue.Positive, 2 => FoodValue.Negative,
            3 => FoodValue.ExtraCount, 4 => FoodValue.Pressure,
            5 => FoodValue.BaseCost + FoodValue.ExtraCost,
            // 沿用原先逐项相减、最后加酒水的浮点求值顺序，不能改成售价减总成本。
            6 => FoodValue.Price - FoodValue.BaseCost - FoodValue.ExtraCost + BeverageValue.Price,
            7 => BeverageValue.Stock, 8 => CookTime ?? 0, 9 => ReorderMetric, _ => 0,
        };
    }

    /// <summary>结果包含完整可执行计数；Top-K 截断不改变“是否存在合法方案”的诊断事实。</summary>
    internal sealed record RarePlanSelection(IReadOnlyList<RarePlanValue> Plans, int ExecutableCount, PairSearchWork Work,
        OrderDisplayResult? Display = null);

    /// <summary>
    /// 在固定的完整候选矩阵上建立归一化范围，然后按等价组与预算下界排除不可能执行的组合。
    /// 范围始终包含被剪枝及预算阻断项；不能以过滤后的集合重新归一化，否则已经配置的相对权重会改变。
    /// </summary>
    internal static RarePlanSelection SelectRareOrderPlanValues(JsonObject options, JsonObject[] foods, JsonObject[] beverages,
        int limit, JsonObject? rule = null, bool promoteMission = false, Func<RarePlanValue, bool>? allowed = null,
        JsonObject? planning = null, bool prune = true, Func<JsonObject, JsonObject>? materializeFood = null)
    {
        using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.Pairing);
        var demand = Demand(options); var context = Obj(options["context"]); var sort = Obj(options["sortContext"]);
        if (!IsPopularityContextAvailable(context))
        {
            var unavailable = new PairSearchWork { Total = (long)foods.Length * beverages.Length, Pruned = (long)foods.Length * beverages.Length };
            return new(System.Array.Empty<RarePlanValue>(), 0, unavailable);
        }
        var captureFoodNegatives = rule != null && WackyEvaluation.ForcedFoodNegativeTag(rule).Length > 0;
        var night = context["nightCookerModels"] == null ? null : context;
        var fs = foods.Select((f, i) => new PairCandidate(f, true, i, demand, sort, materializeFood, captureFoodNegatives, night)).ToArray();
        var bs = beverages.Select((b, i) => new PairCandidate(b, false, i, demand, sort, nightContext: night)).ToArray();
        var work = new PairSearchWork { Total = (long)fs.Length * bs.Length };
        if (fs.Length == 0 || bs.Length == 0) return new(System.Array.Empty<RarePlanValue>(), 0, work);
        var ranges = PairObjectiveRanges(fs, bs);
        foreach (var food in fs) food.NightCookers?.Rank(ranges[8]);
        var scoring = new PairScoring(options["sortProfile"] as JsonObject, sort, ranges, rule, planning);
        var comparer = Comparer<RarePlanValue>.Create(scoring.Compare);
        // 仅经营订单消费分组结果。通用页面仍沿用原排名入口，避免额外构造展示数据。
        var display = allowed == null ? null : new OrderDisplayGroups<RarePlanValue>(comparer);
        // 精确数量只按料理做法或酒水各检查一次。候选排序与执行首选继续沿用同一次原生评分；
        // 即使蕴含同一材料的多个槽位，也不会把无法备齐的整份配方列为可选搭配。
        var stockedFoods = display == null ? System.Array.Empty<bool>() : fs.Select(f => OrderDisplayStock.HasFood(f.Source, context)).ToArray();
        var stockedDrinks = display == null ? System.Array.Empty<bool>() : bs.Select(b => OrderDisplayStock.HasBeverage(context, b.Id)).ToArray();
        // PriorityQueue 的最小项设为“最差保留项”，每个合格候选只需 O(log K) 更新。
        var heap = new PriorityQueue<RarePlanValue, RarePlanValue>(Comparer<RarePlanValue>.Create((a, b) => comparer.Compare(b, a)));
        RarePlanValue? mission = null;
        var count = 0; limit = Math.Max(0, limit);
        var budget = context["budget"] as JsonObject; var budgetPolicy = Str(context["budgetPolicy"], "block");
        var remaining = NullableNonNegativeInt(budget?["remainingBudget"]);
        // 同一组有相同的原生评价贡献与等级。组内最低售价是精确预算下界；使用原序号解除并列，
        // 因而分组遍历不会改变方案的稳定顺序。特殊策略不适用时仅跳过已证明失败的预算组合。
        var groups = bs.GroupBy(b => (b.Native.BaseDemandScore, b.Native.ExtraPreferenceScore, b.Native.NegativeCount, b.Level))
            .Select(g => (Values: g.ToArray(), Minimum: g.Min(b => Math.Max(0, b.Price)))).ToArray();
        foreach (var food in fs)
        foreach (var group in groups)
        {
            if (prune && allowed != null && (budgetPolicy == "block" && budget != null
                && (!Bool(budget["willPayMoney"], true) || remaining != null && Math.Max(0, food.Price) + group.Minimum > remaining)
                || rule != null && !CanGroupPassRule(food, group.Values[0], rule)))
            { work.Pruned += group.Values.Length; continue; }
            foreach (var drink in group.Values)
            {
                if (prune && allowed != null && budgetPolicy == "block" && remaining != null
                    && Math.Max(0, food.Price) + Math.Max(0, drink.Price) > remaining)
                { work.Pruned++; continue; }
                var value = new RarePlanValue(food, drink, demand, context, sort, (long)food.Index * bs.Length + drink.Index, work);
                work.Visited++;
                scoring.Prepare(value);
                if (allowed != null && !allowed(value)) continue;
                count++;
                if (display != null && stockedFoods[food.Index] && stockedDrinks[drink.Index]) display.Keep(food.Index, drink.Id, value);
                // 任务首选须遍历完整合格集合，以免真实目标被展示窗口截断。
                if (promoteMission && value.Mission && (mission == null || comparer.Compare(value, mission) < 0)) mission = value;
                if (limit == 0) continue;
                if (heap.Count < limit) heap.Enqueue(value, value);
                else if (comparer.Compare(value, heap.Peek()) < 0) { heap.Dequeue(); heap.Enqueue(value, value); }
            }
        }
        var selected = heap.UnorderedItems.Select(entry => entry.Element).OrderBy(value => value, comparer).ToList();
        var primary = mission;
        if (primary != null && limit > 0)
        {
            selected.Remove(primary); selected.Insert(0, primary);
            if (selected.Count > limit) selected.RemoveAt(selected.Count - 1);
        }
        var displayGroups = selected.Count == 0 || display == null || !stockedFoods[selected[0].FoodValue.Index]
            || !stockedDrinks[selected[0].BeverageValue.Index] ? null : display.Build(selected[0],
            pair => pair.Food, pair => Obj(pair.Beverage["beverage"]), pair => pair.FoodValue.MaterializeSource(),
            pair => pair.EstimatedPrice, pair => pair.Bucket,
            pair => $"料理喜好命中 {pair.FoodValue.Positive} 项，酒水喜好命中 {pair.BeverageValue.Positive} 项。",
            (pair, output) => pair.Night?.Write(output, context, Bool(context["nightStandardEvaluation"])), pair => pair.Night);
        return new(selected, count, work, displayGroups);
    }

    /// <summary>只使用组内完全相同的原生评分贡献/等级判定；没有证明的规则仍交给逐组合检查。</summary>
    private static bool CanGroupPassRule(PairCandidate food, PairCandidate drink, JsonObject rule)
    {
        var evaluation = NativeEvaluation.Combine(food.Native, drink.Native);
        if (Bool(rule["requiresBaseOrderMatch"]) && evaluation.BaseDemandScore != 2) return false;
        var mode = Str(rule["yuyukoProgressEvaluationMode"]);
        if (mode == "story-level-sum") return evaluation.BaseDemandScore == 2
            && YuyukoEvaluation.StoryScore(Math.Max(0, food.Level) + Math.Max(0, drink.Level)) is >= 3 and <= 4;
        if (mode == "retake-tag-order") return evaluation.BaseDemandScore == 2 && evaluation.NegativeCount == 0 && evaluation.EvaluationScore >= 3;
        if (Bool(rule["preferYuyukoPositiveSpell"])) return evaluation.BaseDemandScore == 2 && evaluation.NegativeCount == 0 && evaluation.EvaluationScore >= 4;
        return !Bool(rule["requiresHighEvaluation"]) || WackyEvaluation.HighEvaluationAllowed(rule,
            evaluation, food.NativeNegativeTags);
    }

    private static (double Min, double Max)[] PairObjectiveRanges(PairCandidate[] foods, PairCandidate[] drinks)
    {
        var ranges = new (double Min, double Max)[ObjectiveKeys.Length];
        static (double, double) Range(IEnumerable<double> values) { var a = values.ToArray(); return (a.Min(), a.Max()); }
        ranges[0] = Range(foods.Select(f => (double)f.Positive)); ranges[1] = Range(drinks.Select(b => (double)b.Positive));
        ranges[2] = Range(foods.Select(f => (double)f.Negative)); ranges[3] = Range(foods.Select(f => (double)f.ExtraCount));
        ranges[4] = Range(foods.Select(f => f.Pressure)); ranges[5] = Range(foods.Select(f => f.BaseCost + f.ExtraCost));
        ranges[7] = Range(drinks.Select(b => b.Stock));
        // 雀歌可能只让普通组或夜雀组达到目标评价。无需展开菜酒矩阵，以两组可达时间定界，
        // 单份组合的实际分数则只读获选组；未知时间或全体相同不给任何一项额外分数。
        var times = foods.SelectMany(f => f.NightCookers?.ReachableTimes() ?? Enumerable.Empty<double>()).ToArray();
        if (times.Length > 0) ranges[8] = (times.Min(), times.Max());
        var foodProfits = foods.Select(f => f.Price - f.BaseCost - f.ExtraCost).ToArray();
        if (foodProfits.All(double.IsFinite))
            ranges[6] = (foodProfits.Min() + drinks.Min(b => b.Price), foodProfits.Max() + drinks.Max(b => b.Price));
        else
            // 非生产极值夹具可能产生 Infinity/NaN；沿用全部矩阵的 Min/Max 语义，不对异常数值猜测单调界。
            ranges[6] = Range(foodProfits.SelectMany(f => drinks.Select(b => f + b.Price)));
        return ranges;
    }

    /// <summary>排序只比较预先计算的标量；比较器中不再生成标签、配方键、评价或预算 JSON。</summary>
    private sealed class PairScoring
    {
        private readonly (bool Enabled, double Weight, bool Descending)[] _rules;
        private readonly (double Min, double Max)[] _ranges;
        private readonly JsonObject _sort;
        private readonly JsonObject? _rule, _planning;
        private readonly bool _koishi, _highFood, _highDrink;
        private readonly string _yuyukoMode;
        private readonly bool _positiveSpell;
        private readonly bool _standardEvaluation;
        private readonly bool _explicitPlanning;
        private readonly Dictionary<(bool Known, double Value), JsonObject> _planningByBudget = new();
        private readonly Dictionary<(double FoodLevel, double BeverageLevel, double Price, double Pressure, int Extras, double? Budget), KoishiPairMetrics> _koishiMetrics = new();

        internal PairScoring(JsonObject? profile, JsonObject sort, (double Min, double Max)[] ranges,
            JsonObject? rule = null, JsonObject? planning = null)
        {
            _sort = sort; _ranges = ranges; _rule = rule;
            _explicitPlanning = planning != null;
            _planning = Object(("remainingScore", planning?["remainingScore"] ?? sort["specialKoishiRemainingScore"]),
                ("remainingBudget", planning?["remainingBudget"]),
                ("remainingOrderCount", planning?["remainingOrderCount"] ?? sort["specialKoishiRemainingOrderCount"]),
                // 订单资格和排序必须检查同一份规则映射；公共无规则入口才使用显式排序上下文。
                ("levelToDamage", rule != null ? rule["koishiLevelToDamage"] : planning?["levelToDamage"] ?? sort["specialKoishiLevelToDamage"]));
            _rules = Objects(NormalizeSortProfile(profile)["objectives"]).Select(r =>
                (Bool(r["enabled"]), Num(r["weight"]), Str(r["direction"]) == "desc")).ToArray();
            _koishi = Bool(sort["specialPreferDamageLevel"]); _highFood = Bool(sort["specialPreferHighFoodLevel"]); _highDrink = Bool(sort["specialPreferHighBeverageLevel"]);
            _yuyukoMode = Str(rule?["yuyukoProgressEvaluationMode"]); _positiveSpell = Bool(rule?["preferYuyukoPositiveSpell"]);
            _standardEvaluation = !_koishi && !Bool(rule?["koishiShieldRule"]) && !Bool(sort["specialKoishiShieldRule"])
                && _yuyukoMode != "story-level-sum" && Str(sort["specialYuyukoProgressEvaluationMode"]) != "story-level-sum";
        }

        internal void Prepare(RarePlanValue value)
        {
            double score = 0;
            for (var i = 0; i < _rules.Length; i++)
            {
                var rule = _rules[i]; var range = _ranges[i];
                if (!rule.Enabled || rule.Weight <= 0) continue;
                // 续单直接比较实际增量。一个百分点至多贡献本项权重的百分之一，
                // 同时有利于时间和续单的锅必须在同一个型号上实际可实现。
                if (i == 9) { score += value.ReorderMetric * rule.Weight * (rule.Descending ? 1 : -1); continue; }
                if (range.Min == range.Max || i == 8 && value.CookTime == null) continue;
                if (i == 8) { score += CookTimeScore(value.CookTime!.Value, range, rule.Descending, rule.Weight); continue; }
                var normalized = (value.Objective(i) - range.Min) / (range.Max - range.Min);
                score += (rule.Descending ? normalized : 1 - normalized) * rule.Weight;
            }
            value.Score = score;
            if (_koishi)
            {
                // 标量投影会把缺失/非数字等级读成 0，而原生映射只接受实际存在的非负整数。
                // 必须先检查原始节点并让未知项直接失败，不能让它与合法 0 级共享 memo 键：
                // 否则先访问哪一项会决定另一项被错误放行还是错误排除。
                var foodLevel = Obj(value.Food["recipe"])["level"];
                var beverageLevel = Obj(value.Beverage["beverage"])["level"];
                if (!Integer(foodLevel) || Num(foodLevel) < 0 || !Integer(beverageLevel) || Num(beverageLevel) < 0)
                {
                    value.SpecialKnown = false;
                    value.SpecialScore = double.NegativeInfinity;
                    return;
                }
                // 破防回调只读取等级映射；预算上下文在一次搜索中固定。相同等级、价格与资源
                // 指标的变体共享纯数值评估，不能把实际标签命中或候选身份混入原生投食分。
                var planning = _planning!;
                var budget = KoishiEvaluation.NonNegativeInt(_explicitPlanning ? planning["remainingBudget"] : Obj(value.Context["budget"])["remainingBudget"]);
                if (!_explicitPlanning)
                {
                    // 公共排序可接收预算不同的任意方案集；不能把订单专用 planning 的缺失
                    // 误当作所有预算未知。同预算上下文只复制一次，不在每次比较时建立 JSON。
                    var budgetKey = (budget.HasValue, budget ?? 0);
                    if (!_planningByBudget.TryGetValue(budgetKey, out planning!))
                    {
                        planning = Obj(Clone(_planning)); planning["remainingBudget"] = JsonValue.Create(budget);
                        _planningByBudget.Add(budgetKey, planning);
                    }
                }
                var key = (value.FoodValue.Level, value.BeverageValue.Level, value.EstimatedPrice,
                    value.FoodValue.Pressure, value.FoodValue.ExtraCount, budget);
                if (!_koishiMetrics.TryGetValue(key, out var koishi))
                {
                    koishi = KoishiEvaluation.EvaluatePair(value.Food, value.Beverage, planning, value.EstimatedPrice);
                    _koishiMetrics.Add(key, koishi);
                }
                value.SpecialScore = koishi.SortScore; value.SpecialKnown = koishi.Known;
            }
            else if (_yuyukoMode is "story-level-sum" or "retake-tag-order")
                value.SpecialScore = value.IsBlocked ? double.NegativeInfinity : YuyukoEvaluation.ProgressPairScore(_yuyukoMode, value.Food, value.Beverage, value.Evaluation);
            else if (_positiveSpell)
                value.SpecialScore = value.IsBlocked ? double.NegativeInfinity : YuyukoEvaluation.PositivePairScore(value.Food, value.Beverage, value.Evaluation);
        }

        internal int Compare(RarePlanValue left, RarePlanValue right)
        {
            int result;
            // 订单服务原先在通用排序后执行稳定的挑战排序；在同一比较器中以前缀键表达，
            // 再按通用键解除平局，与两次稳定排序具有相同顺序且只需一次 Top-K。
            if (_rule != null && (_koishi || _positiveSpell || _yuyukoMode is "story-level-sum" or "retake-tag-order"))
            {
                result = right.SpecialScore.CompareTo(left.SpecialScore); if (result != 0) return result;
                result = left.EstimatedPrice.CompareTo(right.EstimatedPrice); if (result != 0) return result;
            }
            result = right.Pin.CompareTo(left.Pin); if (result != 0) return result;
            // 同一置顶等级中先确定自定义组，再比较组内顺序。旧的“仅双方均自定义时比较”
            // 在特殊经营统一置顶等级下可能形成非传递比较关系，不适用于精确堆选优。
            // 硬阻断项没有生效的置顶资格；否则它与普通可执行项同为 Pin=0 时，
            // 会因自定义标记在 BucketRank 之前越过合法方案。仅对实际生效的组排序。
            var leftCustom = !left.IsBlocked && left.FoodValue.CustomPinned;
            var rightCustom = !right.IsBlocked && right.FoodValue.CustomPinned;
            result = rightCustom.CompareTo(leftCustom); if (result != 0) return result;
            if (leftCustom && rightCustom)
            { result = left.FoodValue.CustomOrder.CompareTo(right.FoodValue.CustomOrder); if (result != 0) return result; }
            if (Bool(left.Context["nightEvaluationOrder"]) && !left.IsBlocked && !right.IsBlocked)
            {
                // 夜雀或评价保底会使未命中点单的套餐实际升档。必须提前比较原生档位，不能先按旧点单桶淘汰它。
                result = right.Evaluation.EvaluationScore.CompareTo(left.Evaluation.EvaluationScore); if (result != 0) return result;
            }
            result = BucketRank(right.Bucket).CompareTo(BucketRank(left.Bucket)); if (result != 0) return result;
            result = left.WarningCount.CompareTo(right.WarningCount); if (result != 0) return result;
            result = right.Special.CompareTo(left.Special); if (result != 0) return result;
            if (_koishi)
            { result = right.SpecialScore.CompareTo(left.SpecialScore); if (result != 0) return result; }
            // 原生评价先确定服务质量；用户配置的权重在同一档位内排序。超过 ExGood 的
            // 原始喜好不再被误当更高评价，但仍可由用户 foodPreference/beveragePreference 权重表达。
            if (_standardEvaluation)
            { result = right.Evaluation.EvaluationScore.CompareTo(left.Evaluation.EvaluationScore); if (result != 0) return result; }
            if (_highFood) { result = right.FoodValue.Level.CompareTo(left.FoodValue.Level); if (result != 0) return result; }
            if (_highDrink) { result = right.BeverageValue.Level.CompareTo(left.BeverageValue.Level); if (result != 0) return result; }
            result = right.Score.CompareTo(left.Score); if (result != 0) return result;
            result = ComparePairCandidates(left.FoodValue, right.FoodValue); if (result != 0) return result;
            result = ComparePairCandidates(left.BeverageValue, right.BeverageValue);
            return result != 0 ? result : left.Ordinal.CompareTo(right.Ordinal);
        }
    }

    /// <summary>复用候选排序的逐项语义，但只读已投影标量，避免比较器每次分配 params 数组。</summary>
    private static int ComparePairCandidates(PairCandidate left, PairCandidate right)
    {
        int result;
        if (left.IsFood)
        {
            result = right.MatchedSpecial.CompareTo(left.MatchedSpecial); if (result != 0) return result;
            result = right.MeetsRequired.CompareTo(left.MeetsRequired); if (result != 0) return result;
            result = left.Negative.CompareTo(right.Negative); if (result != 0) return result;
            result = right.Positive.CompareTo(left.Positive); if (result != 0) return result;
            result = left.ExtraCount.CompareTo(right.ExtraCount); if (result != 0) return result;
            result = left.Pressure.CompareTo(right.Pressure); if (result != 0) return result;
            result = (left.BaseCost + left.ExtraCost).CompareTo(right.BaseCost + right.ExtraCost); if (result != 0) return result;
        }
        else
        {
            result = right.MeetsRequired.CompareTo(left.MeetsRequired); if (result != 0) return result;
            result = right.Positive.CompareTo(left.Positive); if (result != 0) return result;
            result = right.Stock.CompareTo(left.Stock); if (result != 0) return result;
            result = right.Price.CompareTo(left.Price); if (result != 0) return result;
        }
        return left.Id.CompareTo(right.Id);
    }

    private static int BucketRank(string bucket) => bucket switch { "complete" => 4, "tradeoff" => 3, "preference" => 2, "blocked" => 1, _ => 0 };
}
