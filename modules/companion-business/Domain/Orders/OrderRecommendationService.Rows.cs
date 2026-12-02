using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Orders;

public static partial class OrderRecommendationService
{
    /// <summary>
    /// 手动选择的稀客与双点单没有现场订单身份。仅将能备齐库存、满足两项点单的候选送入经营的
    /// 同一有界选择器（标准窗口 24 种做法 × 16 款酒水）。不附加特殊挑战、任务置顶或现场预算。
    /// 求解器在一次遍历内按完整评价和用户偏好建立分组，只返回只读配对，绝不生成执行目标。
    /// </summary>
    internal static JsonArray BuildManualRarePlans(JsonObject customer, JsonObject demand, JsonObject context,
        JsonArray foods, JsonArray beverages, JsonNode? profile)
    {
        var usableFoods = Objects(foods).Where(f => Bool(f["meetsRequiredFood"]) && OrderDisplayStock.HasFood(f, context)).ToArray();
        var usableDrinks = Objects(beverages).Where(b => Bool(b["meetsRequiredBeverage"])
            && OrderDisplayStock.HasBeverage(context, Field(b, "beverage", "id"))).ToArray();
        var sort = new JsonObject();
        var rule = SpecialBusinessRules.EmptyRule();
        rule["requiresBaseOrderMatch"] = true;
        var boundedFoods = ExecutionCandidates(usableFoods, usableDrinks, true, null, "", sort, null);
        var boundedDrinks = ExecutionCandidates(usableDrinks, usableFoods, false, null, "", sort, null);
        var options = Object(("customer", customer), ("requiredFoodTag", demand["requiredFoodTag"]),
            ("requiredBeverageTag", demand["requiredBeverageTag"]), ("context", context), ("sortProfile", profile));
        var selection = RecommendationEngine.SelectRareOrderPlanValues(options, boundedFoods, boundedDrinks, 1,
            rule, allowed: plan => SafePlanValue(plan, rule));
        // 与现场订单共享发布顺序和固定菜酒分组，不为展示重新选择酒水或再枚举候选。
        return selection.Display?.Plans ?? new JsonArray();
    }

    /// <summary>供独立推荐页面复用订单料理行选择，所有预算和排序规则与订单服务一致。</summary>
    public static JsonArray DeriveRecipeRowsFromCandidates(JsonArray foods, JsonArray beverages, JsonObject options) => Array(DeriveRows(Objects(foods).ToArray(), Objects(beverages).ToArray(), true, options["budget"], Str(options["budgetPolicy"]), Obj(options["sortContext"]), options["sortProfile"], Num(options["limit"], double.PositiveInfinity), Num(options["variantLimitPerBase"], double.PositiveInfinity)));
    /// <summary>供独立推荐页面复用订单酒水行选择，不引入另一套客户端排序。</summary>
    public static JsonArray DeriveBeverageRowsFromCandidates(JsonArray beverages, JsonArray foods, JsonObject options) => Array(DeriveRows(Objects(beverages).ToArray(), Objects(foods).ToArray(), false, options["budget"], Str(options["budgetPolicy"]), Obj(options["sortContext"]), options["sortProfile"], Num(options["limit"], double.PositiveInfinity), double.PositiveInfinity));
    /// <summary>保留原展示排序的钉选、特殊经营、归一化权重和最终稳定比较顺序。</summary>
    private static JsonObject[] DeriveRows(JsonObject[] candidates, JsonObject[] others, bool food, JsonNode? budget, string policy, JsonObject context, JsonNode? profile, double limit, double variants, Func<JsonObject, JsonObject>? materializeFood = null, Dictionary<JsonObject, double?>? foodTimes = null, Dictionary<JsonObject, double?>? foodChances = null, bool retainVariantChoices = false)
    {
        limit = RowLimit(limit); variants = RowLimit(variants); if (limit <= 0 || variants <= 0) return System.Array.Empty<JsonObject>();
        var sort = context;
        var canPair = PairEligibility(others, food, budget, policy);
        var display = candidates.Where(c => NormalTargetSelector.NoHardFailures(c) && canPair(c)
            && (Bool(c[food ? "meetsRequiredFood" : "meetsRequiredBeverage"]) || Count(c, food ? "matchedPositiveTags" : "matchedTags") > 0 || food && Bool(c["customRecipe"]) || PinRank(c, sort, food) > 0)).ToArray();
        var normalized = RecommendationEngine.NormalizeSortProfile(profile as JsonObject); var objectives = Objects(normalized["objectives"]).ToArray();
        var ranges = objectives.ToDictionary(x => Str(x["key"]), x => display.Length == 0 ? (Min: 0d, Max: 0d) : (Min: display.Min(c => Objective(c, Str(x["key"]), food)), Max: display.Max(c => Objective(c, Str(x["key"]), food))));
        if (foodTimes != null)
        {
            var times = display.Select(c => foodTimes[c]).Where(t => t.HasValue).Select(t => t!.Value).ToArray();
            if (times.Length > 0) ranges["cookTime"] = (times.Min(), times.Max());
        }
        // 各排序指标先在本次可展示集合内归一化，避免价格、数量等不同量纲直接相加。
        // 全部候选取值相同的指标不提供区分能力，跳过它也避免零分母。
        double Score(JsonObject c)
        {
            double total = 0;
            foreach (var rule in objectives)
            {
                if (!Bool(rule["enabled"]) || Num(rule["weight"]) <= 0) continue;
                var key = Str(rule["key"]);
                if (key == "reorderChance")
                {
                    total += (foodChances?[c] ?? 0) * Num(rule["weight"]) * (Str(rule["direction"]) == "desc" ? 1 : -1);
                    continue;
                }
                var range = ranges[key]; if (range.Min == range.Max) continue;
                var metric = key == "cookTime" ? foodTimes?[c] : Objective(c, key, food);
                if (!metric.HasValue) continue;
                if (key == "cookTime")
                { total += RecommendationEngine.CookTimeScore(metric.Value, range, Str(rule["direction"]) == "desc", Num(rule["weight"])); continue; }
                var value = (metric.Value - range.Min) / (range.Max - range.Min);
                total += (Str(rule["direction"]) == "desc" ? value : 1 - value) * Num(rule["weight"]);
            }
            return total;
        }
        // 同一候选的钉选、特殊目标匹配及权重值不随比较对象变化；在排序前计算一次，
        // 保持原有比较优先级和稳定排序，同时减少多订单刷新时的临时数组及字符串分配。
        var metrics = new Dictionary<JsonObject, (double Pin, double Special, double Score)>();
        foreach (var candidate in display)
            metrics[candidate] = (PinRank(candidate, sort, food), SpecialRank(candidate, sort, food), Score(candidate));
        var ordered = display.OrderBy(c => c, Comparer<JsonObject>.Create((a, b) =>
        {
            var diff = metrics[b].Pin.CompareTo(metrics[a].Pin); if (diff != 0) return diff;
            diff = Bool(b[food ? "meetsRequiredFood" : "meetsRequiredBeverage"]).CompareTo(Bool(a[food ? "meetsRequiredFood" : "meetsRequiredBeverage"])); if (diff != 0) return diff;
            if (food && Bool(a["customRecipe"]) && Bool(b["customRecipe"])) { diff = Num(a["customRecipeSortOrder"], 9007199254740991d).CompareTo(Num(b["customRecipeSortOrder"], 9007199254740991d)); if (diff != 0) return diff; }
            diff = metrics[b].Special.CompareTo(metrics[a].Special); if (diff != 0) return diff;
            diff = CompareSpecialRows(a, b, sort, food); if (diff != 0) return diff;
            diff = metrics[b].Score.CompareTo(metrics[a].Score); return diff != 0 ? diff : food ? RecommendationEngine.CompareFoodCandidates(a, b) : RecommendationEngine.CompareBeverageCandidates(a, b);
        }));
        var seen = new HashSet<string>(StringComparer.Ordinal); var counts = new Dictionary<double, int>(); var rows = new List<JsonObject>();
        foreach (var candidate in ordered)
        {
            var key = food ? RecipeKey(candidate) : Key(Field(candidate, "beverage", "id")); if (!seen.Add(key)) continue;
            var id = Field(candidate, food ? "recipe" : "beverage", "id"); counts.TryGetValue(id, out var count); if (food && count >= variants) continue; counts[id] = count + 1;
            // 第 k 个同菜变体只会在上限 >= k 时出现。若把每道菜截到 k 个后，
            // 它已落在总行数以外，任何更大的同菜上限也不会把它提前，无需物化或缓存。
            if (retainVariantChoices && counts.Values.Sum(n => Math.Min(n, count + 1)) > limit) continue;
            // 全集合仍参与归一化和稳定排序，只有最终被保留的行才恢复完整目录正文。
            rows.Add(food ? materializeFood == null ? FoodRow(candidate) : FoodRowCore(materializeFood(candidate), true)
                : BeverageRow(candidate));
            // 保留所有显示上限可能用到的行，直到已有足够多种菜。普通单次查询仍直接取前 limit 行。
            if ((retainVariantChoices ? counts.Count : rows.Count) >= limit) break;
        }
        return rows.ToArray();
    }

    /// <summary>手动料理参考最多八行。缓存所有上限的有界并集，切换显示密度时复用原排序与配对。</summary>
    internal static JsonArray ManualRecipeChoices(JsonArray foods, JsonArray drinks, JsonNode? sortProfile) =>
        Array(DeriveRows(Objects(foods).ToArray(), Objects(drinks).ToArray(), true, null, "", new JsonObject(),
            sortProfile, 8, 8, retainVariantChoices: true));

    /// <summary>缓存解码后仅裁剪本次返回值。每菜上限与总行数不参与菜酒配对、执行目标和主方案的求解。</summary>
    internal static void LimitRecipeChoices(JsonArray rows, int limit, double variants)
    {
        var counts = new Dictionary<double, int>();
        var maximum = RowLimit(variants);
        for (var index = 0; index < rows.Count;)
        {
            var id = Field(Obj(rows[index]), "recipe", "id");
            counts.TryGetValue(id, out var count);
            if (index >= limit || count >= maximum) rows.RemoveAt(index);
            else { counts[id] = count + 1; index++; }
        }
    }
    private static int CompareSpecialRows(JsonObject a, JsonObject b, JsonObject sort, bool food)
    {
        int diff;
        var kind = food ? "recipe" : "beverage"; var preferences = food ? "matchedPositiveTags" : "matchedTags";
        if (Bool(sort["specialPreferDamageLevel"]))
        {
            if (food) { diff = Count(a, "matchedNegativeTags").CompareTo(Count(b, "matchedNegativeTags")); if (diff != 0) return diff; }
            diff = Field(b, kind, "level").CompareTo(Field(a, kind, "level")); if (diff != 0) return diff;
            diff = Count(b, preferences).CompareTo(Count(a, preferences)); if (diff != 0) return diff;
            diff = Field(b, kind, "price").CompareTo(Field(a, kind, "price")); if (diff != 0) return diff;
            diff = food ? Num(a["resourcePressure"]).CompareTo(Num(b["resourcePressure"])) : StockRank(b).CompareTo(StockRank(a)); if (diff != 0) return diff;
        }
        if (Bool(sort[food ? "specialPreferHighFoodLevel" : "specialPreferHighBeverageLevel"]))
        {
            if (food) { diff = Count(a, "matchedNegativeTags").CompareTo(Count(b, "matchedNegativeTags")); if (diff != 0) return diff; }
            diff = Count(b, preferences).CompareTo(Count(a, preferences)); if (diff != 0) return diff;
            diff = Field(b, kind, "level").CompareTo(Field(a, kind, "level")); if (diff != 0) return diff;
        }
        if (Bool(sort["specialPreferYuyukoPositiveSpell"])) { diff = YuyukoRank(b, sort, food, "retake-tag-order").CompareTo(YuyukoRank(a, sort, food, "retake-tag-order")); if (diff != 0) return diff; }
        return sort["specialYuyukoProgressEvaluationMode"] == null ? 0 : YuyukoRank(b, sort, food, Str(sort["specialYuyukoProgressEvaluationMode"])).CompareTo(YuyukoRank(a, sort, food, Str(sort["specialYuyukoProgressEvaluationMode"])));
    }
    private static double StockRank(JsonObject c) => Num(c["ownedQuantity"]) == -1 ? 9007199254740991d : Num(c["ownedQuantity"]);
    private static double Objective(JsonObject c, string key, bool food) => food ? key switch
    {
        "foodPreference" => Count(c, "matchedPositiveTags"), "negativeRisk" => Count(c, "matchedNegativeTags"), "extraCount" => Count(c, "extraIngredients"),
        "resourcePressure" => Num(c["resourcePressure"]), "totalCost" => Num(c["baseCost"]) + Num(c["extraCost"]), "profit" => Field(c, "recipe", "price") - Num(c["baseCost"]) - Num(c["extraCost"]), _ => 0
    } : key switch { "beveragePreference" => Count(c, "matchedTags"), "profit" => Field(c, "beverage", "price"), "beverageStock" => StockRank(c), _ => 0 };
    private static double RowLimit(double value) => double.IsFinite(value) ? Math.Max(0, Math.Truncate(value)) : double.PositiveInfinity;
    /// <summary>复制展示所需的料理与自定义配方字段，使列表行不共享候选节点的 JSON 父级所有权。</summary>
    public static JsonObject FoodRow(JsonObject food) => FoodRowCore(food, false);

    /// <summary>
    /// 只有私有物化器新建的独占候选可转移字段，避免列表投影再次复制完整配方/材料。
    /// 公共FoodRow及主方案投影仍复制输入，不能拆走原方案或调用方已有节点。
    /// </summary>
    private static JsonObject FoodRowCore(JsonObject food, bool owned)
    {
        JsonNode? Value(string key)
        {
            if (!owned) return Clone(food[key]);
            var value = food[key]; food.Remove(key); return value;
        }
        var result = new JsonObject { ["recipe"] = Value("recipe"), ["extraIngredients"] = Value("extraIngredients") };
        foreach (var key in new[] { "customRecipe", "customRecipePinned", "customRecipeSortOrder", "customRecipeScope", "customRecipeId", "extraIngredientReasonTags" }) if (food.ContainsKey(key)) result[key] = Value(key);
        result["allTags"] = Value("activeTags"); result["cancelledTags"] = Value("suppressedTags"); result["meetsRequiredFood"] = Value("meetsRequiredFood"); result["baseCost"] = Value("baseCost"); result["extraCost"] = Value("extraCost"); return result;
    }
    private static JsonObject BeverageRow(JsonObject beverage) => Object(("beverage", beverage["beverage"]), ("meetsRequiredBev", beverage["meetsRequiredBeverage"]), ("matchedTags", beverage["matchedTags"]));
    /// <summary>
    /// 将已选主方案投影到列表首位，并重新应用总数和同配方变体上限。
    /// 此处只协调展示顺序，不重新选择执行方案；被阻塞的方案不获得置顶资格。
    /// </summary>
    private static void ProjectPrimary(JsonObject projected, int limit, double variants, JsonObject sort)
    {
        var foods = Arr(projected["recipes"]);
        LimitRecipeChoices(foods, limit, variants);
        var plan = Objects(projected["executionPlans"]).FirstOrDefault();
        if (plan == null || Str(plan["bucket"]) == "blocked") return;
        if (plan["food"] is JsonObject food)
        {
            var primary = FoodRow(food); primary["missionTarget"] = RecommendationEngine.IsMissionRecipeExecutionPlan(plan, sort); var key = RecipeKey(primary);
            for (var i = foods.Count - 1; i >= 0; i--)
                if (RecipeKey(Obj(foods[i])) == key) foods.RemoveAt(i);
            foods.Insert(0, primary);
            LimitRecipeChoices(foods, limit, variants);
        }
        if (plan["beverage"] is not JsonObject beverage) return;
        var beverages = Arr(projected["beverages"]);
        for (var i = beverages.Count - 1; i >= 0; i--)
            if (Field(Obj(beverages[i]), "beverage", "id") == Field(beverage, "beverage", "id")) beverages.RemoveAt(i);
        beverages.Insert(0, BeverageRow(beverage));
        if (beverages.Count > limit) beverages.RemoveAt(limit);
    }
}
