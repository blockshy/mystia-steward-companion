using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

public static partial class NormalTargetSelector
{
    private readonly record struct RankedPair(JsonObject Food, JsonObject Beverage, double Score, double TimePriority, int FoodKey, double BeverageId, int Ordinal);

    /// <summary>挑战的推进、伤害与既有评分优先。原生阶段同分时，同一把锅上可同时实现的
    /// 耗时与续单贡献参与预选、主选及展示；固定菜酒和挑战门禁都保留。</summary>
    private static IEnumerable<JsonObject> Shortlist(IEnumerable<JsonObject> foods, JsonObject context, Func<JsonObject, double> score,
        Dictionary<JsonObject, double>? priorities = null, Dictionary<JsonObject, NightPrediction>? predictions = null,
        Dictionary<JsonObject, double>? exitPriorities = null, Dictionary<JsonObject, NightPrediction>? exitPredictions = null)
    {
        var time = Num(context["nightCookTimeWeight"]);
        var chance = Num(context["nightReorderWeight"]);
        if (time == 0 && chance == 0) return foods.OrderByDescending(score).Take(48);
        var candidates = foods.Distinct().ToArray();
        var evaluations = candidates.ToDictionary(f => f, f => new NightCookerEvaluation(context, f, false));
        var times = evaluations.Values.SelectMany(x => x.ReachableTimes()).ToArray();
        var range = times.Length == 0 ? (0d, 0d) : (times.Min(), times.Max());
        priorities ??= new();
        double Weighted(NightPrediction prediction)
        {
            var seconds = prediction.CookTime;
            var speed = seconds.HasValue && range.Item1 != range.Item2
                ? RecommendationEngine.CookTimeScore(seconds.Value, range, time > 0, Math.Abs(time)) : 0;
            return speed + chance * ((prediction.ReorderContribution ?? 0) - prediction.ReorderExitPenalty);
        }
        foreach (var (food, evaluation) in evaluations)
        {
            evaluation.Rank(range);
            var ordinary = evaluation.Predict(0, 0, false, false, beverageId: 24);
            if (predictions != null) predictions[food] = ordinary;
            priorities[food] = Weighted(ordinary);
            if (evaluation.Poisoned)
            {
                var exit = evaluation.Predict(0, 0, false, false, beverageId: 0);
                if (exitPredictions != null) exitPredictions[food] = exit;
                (exitPriorities ??= new())[food] = Weighted(exit);
            }
        }
        var ranked = candidates.OrderByDescending(score).ThenByDescending(f => priorities[f]).Take(48);
        if (exitPriorities == null || exitPriorities.Count == 0) return ranked;
        // 普客挑战先保留各阶段硬分与预算窗口；按两种真实酒水分支各保留代表，
        // 避免假定全部菜都能配牛奶而淘汰另一种组合中速度占优的做法。
        return ranked.Concat(candidates.OrderByDescending(score)
            .ThenByDescending(f => exitPriorities.GetValueOrDefault(f, priorities[f])).Take(48)).Distinct();
    }

    private static int ComparePairs(RankedPair a, RankedPair b)
    {
        var score = b.Score.CompareTo(a.Score);
        if (score != 0) return score;
        var time = b.TimePriority.CompareTo(a.TimePriority);
        return time == 0 ? a.Ordinal.CompareTo(b.Ordinal) : time;
    }

    /// <summary>
    /// 在原有的 48 个料理、32 个酒水窗口内，每对组合只计算一次原评分。主选照旧保留首个
    /// 最高分，由调用方执行原有最终门禁；展示请求按做法保留实际酒水，分数相同时
    /// 保留原遍历顺序。执行专用请求不建候选表、不读取展示库存，也不生成备选 JSON。
    /// </summary>
    private sealed class RankedPairs
    {
        private readonly OrderDisplayGroups<RankedPair>? _display;
        private readonly JsonObject? _night;
        // 每种做法缓存一次。遇到真实中毒成品时再分牛奶和其他酒水，标题与做法共用同一份预测。
        private readonly Dictionary<JsonObject, NightPrediction> _predictions = new();
        private readonly Dictionary<JsonObject, NightPrediction>? _exitPredictions;
        private NightPrediction? Prediction(RankedPair pair)
        {
            if (_night == null) return null;
            var id = Number(pair.Beverage, "beverage", "id");
            var predictions = id == 24 || _exitPredictions == null ? _predictions : _exitPredictions;
            if (!predictions.TryGetValue(pair.Food, out var prediction))
                predictions[pair.Food] = prediction = new NightCookerEvaluation(_night, pair.Food, rare: false)
                    .Predict(0, 0, false, rare: false, beverageId: id);
            return prediction;
        }
        private bool _primaryAvailable;
        internal RankedPair? Best { get; private set; }

        internal RankedPairs(SelectionInput args, JsonObject context, IEnumerable<JsonObject> foods, IEnumerable<JsonObject> beverages,
            Func<JsonObject, double> foodScore, Func<JsonObject, double> beverageScore,
            Func<JsonObject, JsonObject, double> pairScore, Func<JsonObject, JsonObject, bool>? eligible = null)
        {
            var budget = args.AlternativeBudget;
            _display = args.IncludeAlternatives ? new OrderDisplayGroups<RankedPair>(Comparer<RankedPair>.Create(ComparePairs)) : null;
            _night = context["nightCookerModels"] == null ? null : context;
            if (_night != null)
            {
                foods = foods.Where(f => NightCookingRules.CanServeFood(f, context, rare: false));
                beverages = beverages.Where(b => OrderDisplayStock.HasBeverage(context, Number(b, "beverage", "id")));
            }
            var priorities = new Dictionary<JsonObject, double>();
            // 任一来源还影响续单结果时都须区分牛奶与非牛奶；两模块均停用时无需保留专门的配对窗口。
            var poisonous = (!Bool(context["nightIgnoreBuffBenefits"]) || !Bool(context["nightIgnoreCookerBenefits"]))
                && (Bool(context["nightNormalFoodServed"]) ? Bool(context["nightServedReorderPoison"]) : Bool(context["nightAddsReorderPoison"]));
            _exitPredictions = poisonous ? new() : null;
            var exitPriorities = poisonous ? new Dictionary<JsonObject, double>() : null;
            var sortedFoods = Shortlist(foods, context, foodScore, priorities, _predictions, exitPriorities, _exitPredictions);
            var sortedDrinks = beverages.OrderByDescending(beverageScore).Take(32).ToArray();
            if (poisonous && !context.ContainsKey("nightNormalServedDrink") && Num(context["nightReorderWeight"]) != 0)
                sortedDrinks = sortedDrinks.Concat(beverages.Where(d => Number(d, "beverage", "id") == 24)).Distinct().ToArray();
            // 配方 ID 和有序加料共同决定做法；同菜不同料和同菜不同酒须保留。只在最多 48 个
            // 料理上各生成一次身份，在配对内比较整数，避免为整张候选矩阵建立字符串或 JSON。
            var foodKeys = args.IncludeAlternatives ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
            var drinkIds = _display != null ? new double[sortedDrinks.Length] : System.Array.Empty<double>();
            var drinkAvailable = _display != null ? new bool[sortedDrinks.Length] : System.Array.Empty<bool>();
            if (_display != null)
            {
                for (var i = 0; i < sortedDrinks.Length; i++)
                {
                    var id = Number(sortedDrinks[i], "beverage", "id");
                    drinkIds[i] = id;
                    drinkAvailable[i] = OrderDisplayStock.HasBeverage(context, id);
                }
            }
            var ordinal = 0;
            foreach (var food in sortedFoods)
            {
                var time = priorities.GetValueOrDefault(food);
                var foodKey = -1;
                if (foodKeys != null && OrderDisplayStock.HasFood(food, context))
                {
                    var identity = $"{Key(Number(food, "recipe", "id"))}:{Key(Number(food, "recipe", "recipeId"))}:" +
                        string.Join(",", Objects(food["extraIngredients"]).Select(extra => Key(Num(extra["id"]))));
                    if (!foodKeys.TryGetValue(identity, out foodKey))
                        foodKeys.Add(identity, foodKey = foodKeys.Count);
                }
                for (var i = 0; i < sortedDrinks.Length; i++)
                {
                    var drink = sortedDrinks[i];
                    var score = pairScore(food, drink);
                    var priority = exitPriorities != null && Number(drink, "beverage", "id") != 24
                        ? exitPriorities.GetValueOrDefault(food, time) : time;
                    var pair = new RankedPair(food, drink, score, priority, foodKey, _display != null ? drinkIds[i] : 0, ordinal++);
                    var newBest = Best == null || ComparePairs(pair, Best.Value) < 0;
                    if (newBest) { Best = pair; _primaryAvailable = false; }
                    if (_display == null || foodKey < 0 || !drinkAvailable[i] || !double.IsFinite(score)
                        || (!newBest && !_display.CouldEnter(foodKey, pair))
                        || (budget.HasValue && KoishiEvaluation.Price(food, drink) > budget.Value)
                        || (eligible != null && !eligible(food, drink))) continue;
                    if (newBest) _primaryAvailable = true;
                    _display.Keep(foodKey, drinkIds[i], pair);
                }
            }
        }

        /// <summary>
        /// 只在原主选已经通过该阶段门禁后发布备选。文案与当前阶段的主选共用同一生成函数；
        /// 备选仅存展示字段，绝不缓存原订单身份、执行许可或整份候选条件树。
        /// </summary>
        internal JsonObject Project(Func<JsonObject, JsonObject, JsonObject> createTarget)
        {
            var primary = Best!.Value;
            var selection = createTarget(primary.Food, primary.Beverage);
            void Annotate(RankedPair pair, JsonObject output)
            {
                if (_night == null) return;
                // 特殊普客继续沿用各阶段的原生评分；仅附加可保证成品的型号和显示名。
                if (Prediction(pair) is not { } prediction) return;
                prediction.Write(output, _night, publishScore: false);
                if (prediction.Served) output["eligibleCookerIds"] = new JsonArray();
            }
            Annotate(primary, Obj(selection["target"]));
            if (_display != null && _primaryAvailable)
            {
                var display = _display.Build(primary, pair => pair.Food, pair => Obj(pair.Beverage["beverage"]),
                    pair => pair.Food, pair => KoishiEvaluation.Price(pair.Food, pair.Beverage), _ => "complete",
                    pair => Str(createTarget(pair.Food, pair.Beverage)["target"]?["reason"]), Annotate, Prediction);
                selection["displayGroups"] = display.Groups;
                selection["displayPlans"] = display.Plans;
            }
            return selection;
        }
    }
}
