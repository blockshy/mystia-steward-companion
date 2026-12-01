using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

public static partial class NormalTargetSelector
{
    private readonly record struct RankedPair(JsonObject Food, JsonObject Beverage, double Score, int FoodKey, double BeverageId, int Ordinal);

    /// <summary>
    /// 在原有的 48 个料理、32 个酒水窗口内，每对组合只计算一次原评分。主选照旧保留首个
    /// 最高分，由调用方执行原有最终门禁；展示请求按做法保留实际酒水，分数相同时
    /// 保留原遍历顺序。执行专用请求不建候选表、不读取展示库存，也不生成备选 JSON。
    /// </summary>
    private sealed class RankedPairs
    {
        private readonly OrderDisplayGroups<RankedPair>? _display;
        private bool _primaryAvailable;
        internal RankedPair? Best { get; private set; }

        internal RankedPairs(SelectionInput args, JsonObject context, IEnumerable<JsonObject> foods, IEnumerable<JsonObject> beverages,
            Func<JsonObject, double> foodScore, Func<JsonObject, double> beverageScore,
            Func<JsonObject, JsonObject, double> pairScore, Func<JsonObject, JsonObject, bool>? eligible = null)
        {
            var budget = args.AlternativeBudget;
            _display = args.IncludeAlternatives ? new OrderDisplayGroups<RankedPair>(Comparer<RankedPair>.Create((a, b) =>
                a.Score != b.Score ? b.Score.CompareTo(a.Score) : a.Ordinal.CompareTo(b.Ordinal))) : null;
            var sortedFoods = foods.OrderByDescending(foodScore).Take(48);
            var sortedDrinks = beverages.OrderByDescending(beverageScore).Take(32).ToArray();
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
                    var pair = new RankedPair(food, drink, score, foodKey, _display != null ? drinkIds[i] : 0, ordinal++);
                    var newBest = Best == null || score > Best.Value.Score;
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
            if (_display != null && _primaryAvailable)
            {
                var display = _display.Build(primary, pair => pair.Food, pair => Obj(pair.Beverage["beverage"]),
                    pair => pair.Food, pair => KoishiEvaluation.Price(pair.Food, pair.Beverage), _ => "complete",
                    pair => Str(createTarget(pair.Food, pair.Beverage)["target"]?["reason"]));
                selection["displayGroups"] = display.Groups;
                selection["displayPlans"] = display.Plans;
            }
            return selection;
        }
    }
}
