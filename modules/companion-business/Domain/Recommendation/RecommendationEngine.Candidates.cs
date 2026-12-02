using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

public static partial class RecommendationEngine
{
    /// <summary>
    /// 生成稀客料理候选。严格保留 main 基线的材料资格语义：资格由 available/disabled/excluded 集合决定；
    /// ownedIngredientQty 仅在当前算法中参与压力排序，不在移植时擅自增加与旧版不同的数量门槛。
    /// </summary>
    public static JsonArray BuildRareFoodCandidates(JsonObject data, JsonObject demand, JsonObject context, JsonObject? options = null)
        => BuildRareFoodCandidatesCore(data, demand, context, options, null, true);

    /// <summary>
    /// 内部缓存入口与公开JSON入口共享唯一搜索循环。料理/材料完整目录直接进入不可变值图，
    /// 冷路径不先为每个变体复制目录再重新解析；64/16宽度、全候选排序和规则完全共用。
    /// </summary>
    internal static FrozenFoodCandidateBatch BuildRareFoodCandidateValues(JsonObject data, JsonObject demand, JsonObject context, JsonObject? options = null)
    {
        var builder = new FrozenFoodCandidateBatch.Builder();
        var ordered = BuildRareFoodCandidatesCore(data, demand, context, options, builder, false);
        return builder.Complete(ordered);
    }

    /// <summary>
    /// 公开完整候选缓存的冷入口：同一次搜索直接生成原完整JSON，并同时收集供缓存保存的
    /// 值图。本次调用返回这些独占候选，不再把摘要构成值图后整批重新物化；缓存仍只保留
    /// 编码字节，不持有输出树。内部稀客筛选入口继续只生成摘要，避免无用的目录副本。
    /// </summary>
    internal static FrozenFoodCandidateBatch BuildRareFoodCandidateValuesWithCandidates(JsonObject data, JsonObject demand,
        JsonObject context, JsonObject? options, out JsonArray ordered)
    {
        var builder = new FrozenFoodCandidateBatch.Builder();
        ordered = BuildRareFoodCandidatesCore(data, demand, context, options, builder, true);
        return builder.Complete(ordered);
    }

    private static JsonArray BuildRareFoodCandidatesCore(JsonObject data, JsonObject demand, JsonObject context,
        JsonObject? options, FrozenFoodCandidateBatch.Builder? builder, bool includeCatalog)
    {
        using var projectionMeasurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateProjection);
        if (!IsPopularityContextAvailable(context)) return new JsonArray();
        options ??= new JsonObject();
        var ingredients = Objects(data["ingredients"]).ToArray();
        var byName = ingredients.GroupBy(x => Str(x["name"])).ToDictionary(x => x.Key, x => x.Last());
        var byId = ingredients.GroupBy(x => Num(x["id"])).ToDictionary(x => x.Key, x => x.Last());
        var forbiddenIds = ValidConstraintIds(Arr(options["forbiddenExtraIngredientIds"]));
        var requiredIds = ValidConstraintIds(Arr(options["requiredExtraIngredientIds"]));
        if (forbiddenIds is null || requiredIds is null) return new JsonArray();
        if (requiredIds.Any(id => !byId.ContainsKey(id) || !Has(context, "availableIngredientIds", id) || IngredientExcluded(id, context) || forbiddenIds.Contains(id))) return new JsonArray();
        var required = requiredIds.Select(id => byId[id]).ToArray();
        var usable = Numbers(context["availableIngredientIds"]).Where(id => !IngredientExcluded(id, context) && !forbiddenIds.Contains(id) && byId.ContainsKey(id)).Select(id => byId[id]).ToArray();
        var searchDemand = new SearchDemand(demand, context);
        var quantities = Obj(context["ownedIngredientQty"]);
        var projectedIngredients = byId.ToDictionary(x => x.Key, x => new SearchIngredient(x.Value, quantities));
        var requiredSearch = required.Select(x => projectedIngredients[Num(x["id"])]).ToArray();
        var candidates = new List<JsonObject>();
        foreach (var recipe in Objects(data["recipes"]))
        {
            if (!Has(context, "availableRecipeIds", Num(recipe["id"])) || !NightCookingRules.AllowsRecipe(recipe, context) || !BaseIngredientsAvailable(recipe, byName, context)
                || Bool(context["filterMissingCookers"]) && !CookerAvailable(recipe, context)) continue;
            var slots = ExtraSlots(recipe, context);
            var baseIds = Strings(recipe["ingredients"]).Where(byName.ContainsKey).Select(x => Num(byName[x]["id"])).Where(x => x >= 0).ToHashSet();
            if (required.Length > slots || required.Any(x => baseIds.Contains(Num(x["id"])) || NightCookingRules.ForbidsExtra(x, recipe, context))) continue;
            var searchRecipe = new SearchRecipe(recipe, searchDemand);
            var initial = new IngredientSearchState(searchRecipe, requiredSearch, searchDemand);
            var reserved = baseIds.Union(required.Select(x => Num(x["id"]))).ToHashSet();
            var customer = Obj(demand["customer"]);
            var useful = new[] { Str(demand["requiredFoodTag"]) }.Concat(Strings(customer["positiveTags"]))
                .Concat(Strings(SpecialFoodTarget(demand)["tags"]))
                .Concat(Strings(FindTagsThatCanSuppress(Array(initial.Active), Arr(customer["negativeTags"]), Arr(context["tagPriorityRules"])))).ToHashSet();
            if (searchDemand.CultureFloor) useful.Add(searchDemand.CultureTag);
            if (searchDemand.FoodFloors != null) useful.UnionWith(searchDemand.FoodFloors.Select(rule => rule.Key));
            foreach (var (tag, weight) in searchRecipe.ReorderTags)
            {
                if (weight > 0) useful.Add(tag);
                if (weight < 0 && initial.Active.Contains(tag))
                    useful.UnionWith(Strings(FindTagsThatCanSuppress(Array(initial.Active), Array(new[] { tag }), Arr(context["tagPriorityRules"]))));
            }
            if (HasFullPopularity(context))
            {
                // 流行标记由底层标签派生，材料本身不携带该标记。完整模式必须把可产生喜好
                // 的底层标签加入搜索池，并允许通过压制底层标签避开流行厌恶；Beam 宽度不变。
                var positive = Strings(customer["positiveTags"]); var negative = Strings(customer["negativeTags"]);
                foreach (var (marker, field) in new[] { ("流行喜爱", "popularFoodTags"), ("流行厌恶", "popularHateFoodTags") })
                {
                    var sources = Strings(context[field]);
                    if (positive.Contains(marker) || useful.Contains(marker)) useful.UnionWith(sources);
                    if (negative.Contains(marker) && !positive.Contains(marker))
                        useful.UnionWith(Strings(FindTagsThatCanSuppress(Array(initial.Active), Array(sources), Arr(context["tagPriorityRules"]))));
                }
            }
            var permitted = usable.Where(x => !reserved.Contains(Num(x["id"])) && !NightCookingRules.ForbidsExtra(x, recipe, context));
            var relevant = permitted.Where(x => Strings(x["tags"]).Any(useful.Contains));
            if (searchRecipe.ExtraReorder > 0 && initial.Ingredients.Length == 0 && slots > 0)
            {
                // 风神蒸锅“任意加料”只需一份。额外考察每种可行首料的实际喜恶/库存/成本，
                // 保留最佳代表即可，不为后续每一层束搜索引入整份无关材料目录。
                var representative = permitted.Where(x => !Strings(x["tags"]).Any(useful.Contains))
                    .Select(x => new IngredientSearchState(searchRecipe, new[] { projectedIngredients[Num(x["id"])] }, searchDemand))
                    .OrderBy(state => state, SearchStateComparer).FirstOrDefault();
                if (representative != null) relevant = relevant.Append(representative.Ingredients[0].Source);
            }
            var pool = relevant.OrderBy(x => Num(x["id"])).Select(x => projectedIngredients[Num(x["id"])]).ToArray();
            var preserve = Bool(options["preserveTwoTagSpecialTargetReachability"]) && Arr(SpecialFoodTarget(demand)["tags"]).Count == 2;
            var states = new Dictionary<string, IngredientSearchState> { [initial.Key] = initial };
            var frontier = new[] { initial };
            using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.BeamSearch))
            for (var depth = 1; depth <= slots - required.Length; depth++)
            {
                // 同一组材料的排列只在去重后计算一次。保存最后排列且保留首插位置，与旧版先评估再 Map.set 完全同义。
                var expanded = new Dictionary<string, SearchIngredient[]>();
                foreach (var state in frontier)
                {
                    foreach (var ingredient in pool)
                    {
                        // 加料最多五项，直接扫描只读值数组即可确认占用，避免每个父状态
                        // 分配 HashSet、LINQ 迭代器和捕获闭包。相同 ID 的材料仍不得重复加入；
                        // pool 原顺序和重复项不变，字典仍保存首插入位置及最后一次排列值。
                        var used = false;
                        foreach (var existing in state.Ingredients)
                            if (existing.Id.Equals(ingredient.Id)) { used = true; break; }
                        if (used) continue;
                        var extras = new SearchIngredient[state.Ingredients.Length + 1];
                        System.Array.Copy(state.Ingredients, extras, state.Ingredients.Length);
                        extras[^1] = ingredient;
                        expanded[SearchStateKey(extras)] = extras;
                    }
                }
                if (expanded.Count == 0) break;
                // expanded已经按同一个状态Key去重。按字典原枚举顺序构造只读状态，
                // 直接进入稳定排序，避免在每一层搜索中再复制一份相同去重字典。
                frontier = BestUniqueSearchStates(expanded.Select(x => new IngredientSearchState(searchRecipe, x.Value, searchDemand, x.Key)), 64, preserve, searchDemand);
                foreach (var state in frontier) states[state.Key] = state;
            }
            // 汇总字典同样保证Key唯一；保留16项与上层64项beam限制，不改变搜索覆盖。
            var selectedStates = BestUniqueSearchStates(states.Values, 16, preserve, searchDemand);
            using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.FoodMaterialization))
                foreach (var state in selectedStates)
                {
                    var candidate = FoodCandidate(recipe, state.ToJson(includeCatalog), demand, context, byName, includeCatalog);
                    // 摘要与完整候选共用条件解释及比较器；完整目录由构建器按原引用独立冻结。
                    // 所有最终字段仍进入值图。只有includeCatalog=true的独占完整树可公开返回。
                    builder?.Add(candidate, recipe, state.Ingredients.Select(ingredient => ingredient.Source));
                    candidates.Add(candidate);
                }
        }
        // 本列表的每个根节点均由 FoodCandidate 新建，配方/材料等外部节点已在其内部复制，
        // 尚未归属任何父节点。因此只在这个明确的新节点产地转移所有权，避免通用 Sorted
        // 为整批最终候选再深复制一次。保留相同的稳定 OrderBy 与比较器；不能据此修改公共
        // Array/Sorted 的复制契约，也不能让输入目录节点直接进入返回树。
        return new JsonArray(candidates.OrderBy(value => value, Comparer<JsonObject>.Create(CompareFoodCandidates))
            .Select(value => (JsonNode?)value).ToArray());
    }

    /// <summary>计算稀客酒水候选，库存 -1 按无限库存排序，不更改原始快照值。</summary>
    public static JsonArray BuildRareBeverageCandidates(JsonObject data, JsonObject demand, JsonObject context)
    {
        if (!IsPopularityContextAvailable(context)) return new JsonArray();
        var rows = new List<JsonObject>();
        foreach (var beverage in Objects(data["beverages"]))
        {
            var id = Num(beverage["id"]);
            // 已上桌的精确酒水属于订单事实，不受库存扣减或后来排除影响；整桌只允许该实际酒参与评价。
            if (context["nightServedBeverageId"] is JsonNode served
                ? Num(served) != id : !Has(context, "availableBeverageIds", id) || Has(context, "excludedBeverageIds", id)) continue;
            var tags = ResolveBeverageTags(CopyPopularityContext(context, Object(("beverage", beverage), ("tagPriorityRules", context["tagPriorityRules"]))));
            var active = Strings(context["nightServedBeverageTags"] ?? tags["activeTags"]);
            var matched = active.Where(Strings(Obj(demand["customer"])["beverageTags"]).Contains).ToArray();
            var meets = active.Contains(Str(demand["requiredBeverageTag"]));
            var conditions = new JsonArray(Condition("beverage.required-tag", "beverage", meets ? "pass" : "warn", meets ? "hard" : "soft", "酒水点单", $"{(meets ? "满足" : "未满足")}点单酒水 {Str(demand["requiredBeverageTag"])}"));
            if (matched.Length > 0) conditions.Add(Condition("beverage.preference", "beverage", "boost", "soft", "酒水偏好", $"命中 {string.Join("、", matched)}"));
            rows.Add(Object(("beverage", beverage), ("activeTags", Array(active)), ("matchedTags", Array(matched)),
                ("meetsRequiredBeverage", meets), ("ownedQuantity", Num(Obj(context["ownedBeverageQty"])[Key(id)])), ("conditionResults", conditions)));
        }
        return Sorted(rows, CompareBeverageCandidates);
    }

    /// <summary>轻量诊断只统计资格，不为诊断重新执行组合搜索。</summary>
    public static JsonObject DiagnoseRareFoodCandidateSearch(JsonObject data, JsonObject demand, JsonObject context, JsonArray generatedCandidates)
    {
        var ingredients = Objects(data["ingredients"]).ToArray();
        var byName = ingredients.GroupBy(x => Str(x["name"])).ToDictionary(x => x.Key, x => x.Last());
        var missingIngredients = new HashSet<string>(); var missingCookers = new HashSet<string>();
        var reachable = 0; var unlocked = 0; var baseReady = 0; var cookerReady = 0;
        foreach (var recipe in Objects(data["recipes"]))
        {
            if (!CanReachRequiredTag(recipe, ingredients, byName, demand, context)) continue;
            reachable++;
            if (!Has(context, "availableRecipeIds", Num(recipe["id"])) || !NightCookingRules.AllowsRecipe(recipe, context)) continue;
            unlocked++;
            if (!BaseIngredientsAvailable(recipe, byName, context))
            {
                foreach (var name in Strings(recipe["ingredients"]).Where(x => !byName.TryGetValue(x, out var item) || !Has(context, "availableIngredientIds", Num(item["id"])) || IngredientExcluded(Num(item["id"]), context))) missingIngredients.Add(name);
                continue;
            }
            baseReady++;
            if (!CookerAvailable(recipe, context)) { if (Str(recipe["cooker"]).Trim().Length > 0) missingCookers.Add(Str(recipe["cooker"]).Trim()); continue; }
            cookerReady++;
        }
        return Object(("catalogRecipeCount", Arr(data["recipes"]).Count), ("requiredTagReachableRecipeCount", reachable), ("requiredTagReachableUnlockedRecipeCount", unlocked),
            ("requiredTagReachableBaseIngredientsReadyRecipeCount", baseReady), ("requiredTagReachableCookerReadyRecipeCount", cookerReady), ("generatedCandidateCount", generatedCandidates.Count),
            ("generatedRequiredTagMatchedCandidateCount", Objects(generatedCandidates).Count(x => Bool(x["meetsRequiredFood"]))),
            ("missingIngredientNames", Array(missingIngredients.OrderBy(x => x, StringComparer.Ordinal))), ("missingCookerNames", Array(missingCookers.OrderBy(x => x, StringComparer.Ordinal))));
    }

    /// <summary>酒水诊断与正式候选使用相同可用、排除及点单标签规则。</summary>
    public static JsonObject DiagnoseRareBeverageCandidateSearch(JsonObject data, JsonObject demand, JsonObject context)
    {
        var available = 0; var allowed = 0; var matched = 0;
        foreach (var beverage in Objects(data["beverages"]))
        {
            if (!Has(context, "availableBeverageIds", Num(beverage["id"]))) continue;
            available++;
            if (Has(context, "excludedBeverageIds", Num(beverage["id"]))) continue;
            allowed++;
            if (Strings(ResolveTagPriority(Arr(beverage["tags"]), Arr(context["tagPriorityRules"]))["activeTags"]).Contains(Str(demand["requiredBeverageTag"]))) matched++;
        }
        return Object(("catalogBeverageCount", Arr(data["beverages"]).Count), ("availableBeverageCount", available), ("allowedBeverageCount", allowed), ("requiredTagBeverageCount", matched));
    }

    private static bool CanReachRequiredTag(JsonObject recipe, JsonObject[] ingredients, Dictionary<string, JsonObject> byName, JsonObject demand, JsonObject context)
    {
        if (Bool(EvaluateIngredientState(recipe, System.Array.Empty<JsonObject>(), demand, context)["meetsRequiredFood"])) return true;
        var slots = ExtraSlots(recipe, context); if (slots <= 0) return false;
        var baseIds = Strings(recipe["ingredients"]).Where(byName.ContainsKey).Select(x => Num(byName[x]["id"])).Where(x => x >= 0).ToHashSet();
        var allowed = ingredients.Where(x => !baseIds.Contains(Num(x["id"])) && !NightCookingRules.ForbidsExtra(x, recipe, context)).ToArray();
        if (allowed.Any(x => Bool(EvaluateIngredientState(recipe, new[] { x }, demand, context)["meetsRequiredFood"]))) return true;
        var count = 5 - Arr(recipe["ingredients"]).Count;
        return Str(demand["requiredFoodTag"]) == "大份" && count > 1 && count <= slots && allowed.Length >= count
            && Bool(EvaluateIngredientState(recipe, allowed.Take(count), demand, context)["meetsRequiredFood"]);
    }
    private static HashSet<double>? ValidConstraintIds(JsonArray ids)
    {
        if (ids.Any(x => !Integer(x) || Num(x) < 0)) return null;
        var set = Numbers(ids).ToHashSet(); return set.Count == ids.Count ? set : null;
    }
    private static bool Has(JsonObject context, string key, double id) => Numbers(context[key]).Contains(id);
    private static bool IngredientExcluded(double id, JsonObject context) => Has(context, "disabledIngredientIds", id) || Has(context, "excludedIngredientIds", id);
    private static bool BaseIngredientsAvailable(JsonObject recipe, Dictionary<string, JsonObject> byName, JsonObject context) =>
        Strings(recipe["ingredients"]).All(x => byName.TryGetValue(x, out var item)
            && (Has(context, "availableIngredientIds", Num(item["id"])) || NightCookingRules.FreeMenuBase(recipe, context))
            && !IngredientExcluded(Num(item["id"]), context));
    private static bool CookerAvailable(JsonObject recipe, JsonObject context) => !Bool(context["hasCookerSnapshot"]) || Strings(context["placedCookerNames"]).Contains(Str(recipe["cooker"]));
    private static double ExtraSlots(JsonObject recipe, JsonObject context) => Math.Max(0, Math.Min(5 - Arr(recipe["ingredients"]).Count, Num(context["maxExtraIngredients"])));
    private static JsonObject SpecialFoodTarget(JsonObject demand)
    {
        var target = Obj(demand["specialFoodTarget"]);
        return Object(("enforcement", Str(target["enforcement"], "none")), ("match", Str(target["match"], "any")),
            ("tags", Array(Strings(target["tags"]).Select(x => x.Trim()).Where(x => x.Length > 0).Distinct())));
    }
    /// <summary>轻量诊断复用搜索的纯值评估器，不另存一套标签/偏好规则。</summary>
    private static JsonObject EvaluateIngredientState(JsonObject recipe, IEnumerable<JsonObject> extras, JsonObject demand, JsonObject context)
    {
        var quantities = Obj(context["ownedIngredientQty"]);
        var search = new SearchDemand(demand, context);
        return new IngredientSearchState(new SearchRecipe(recipe, search), extras.Select(x => new SearchIngredient(x, quantities)).ToArray(),
            search).ToJson();
    }

    private static JsonObject FoodCandidate(JsonObject recipe, JsonObject state, JsonObject demand, JsonObject context, Dictionary<string, JsonObject> byName, bool includeCatalog = true)
    {
        var available = CookerAvailable(recipe, context); var meets = Bool(state["meetsRequiredFood"]); var special = SpecialFoodTarget(demand);
        var conditions = new JsonArray(Condition("food.required-tag", "food", meets ? "pass" : "warn", meets ? "hard" : "soft", "料理点单", $"{(meets ? "满足" : "未满足")}点单料理 {Str(demand["requiredFoodTag"])}"));
        if (Str(special["enforcement"]) != "none")
        {
            var all = Str(special["match"]) == "all"; var matched = Strings(state["matchedSpecialFoodTargetTags"]); var target = Strings(special["tags"]); var ok = Bool(state["meetsSpecialFoodTarget"]);
            var detail = ok ? $"{(all ? "同时满足" : "满足")}特殊目标 Tag {string.Join("、", matched)}" : target.Length == 0 ? "特殊目标 Tag 尚未完整读取" : $"{(all ? "未同时满足" : "未满足")}特殊目标 Tag {string.Join("、", target.Where(x => !matched.Contains(x)))}";
            conditions.Add(Condition("food.special-target-tag", "food", ok ? "pass" : "fail", "hard", "特殊目标 Tag", detail));
        }
        if (!available) conditions.Add(Condition("food.cooker", "food", "fail", "hard", "厨具", $"缺少厨具 {(Str(recipe["cooker"]).Length > 0 ? Str(recipe["cooker"]) : "未知")}"));
        foreach (var (field, id, status, severity, label, prefix) in new[] { ("matchedPositiveTags", "food.preference", "boost", "soft", "料理偏好", "命中"), ("matchedNegativeTags", "food.negative-tags", "warn", "soft", "厌恶标签", "包含"), ("suppressedTags", "food.suppressed-tags", "info", "info", "标签优先级", "压制") })
            if (Arr(state[field]).Count > 0) conditions.Add(Condition(id, "food", status, severity, label, $"{prefix} {string.Join("、", Strings(state[field]))}"));
        var reasons = new JsonObject(); var relevant = new[] { Str(demand["requiredFoodTag"]) }.Concat(Strings(Obj(demand["customer"])["positiveTags"])).Concat(Strings(special["tags"])).ToHashSet();
        foreach (var ingredient in Objects(state["ingredients"]))
        {
            var tags = Strings(ingredient["tags"]).Where(relevant.Contains).ToArray(); if (tags.Length > 0) reasons[Key(Num(ingredient["id"]))] = Array(tags);
        }
        // state仅由本类的ToJson/EvaluateIngredientState新建，所有调用点在此之后均不再读取它。
        // 从这个独占临时树拆下子节点，移交给最终候选，避免再深复制材料与标签。recipe仍来自
        // 调用方目录，必须复制；解释和条件则是本次新建、尚无父节点的独占值。
        JsonNode? TakeState(string field) { var value = state[field]; state.Remove(field); return value; }
        var result = new JsonObject
        {
            ["recipe"] = includeCatalog ? Clone(recipe) : Object(("id", recipe["id"])), ["extraIngredients"] = TakeState("ingredients"),
            ["extraIngredientReasonTags"] = reasons,
            ["baseCost"] = Strings(recipe["ingredients"]).Sum(x => byName.TryGetValue(x, out var item) ? Num(item["price"]) : 0),
            ["cookerAvailable"] = available, ["conditionResults"] = conditions,
        };
        foreach (var field in new[] { "activeTags", "suppressedTags", "matchedPositiveTags", "matchedNegativeTags", "matchedSpecialFoodTargetTags", "meetsRequiredFood", "extraCost", "resourcePressure" }) result[field] = TakeState(field);
        return result;
    }
    /// <summary>候选排序只使用领域信号；最终组合权重排序在方案层执行。</summary>
    public static int CompareFoodCandidates(JsonObject left, JsonObject right) => FirstComparison(
        Arr(right["matchedSpecialFoodTargetTags"]).Count.CompareTo(Arr(left["matchedSpecialFoodTargetTags"]).Count), Bool(right["meetsRequiredFood"]).CompareTo(Bool(left["meetsRequiredFood"])),
        Arr(left["matchedNegativeTags"]).Count.CompareTo(Arr(right["matchedNegativeTags"]).Count), Arr(right["matchedPositiveTags"]).Count.CompareTo(Arr(left["matchedPositiveTags"]).Count),
        Arr(left["extraIngredients"]).Count.CompareTo(Arr(right["extraIngredients"]).Count), Num(left["resourcePressure"]).CompareTo(Num(right["resourcePressure"])),
        (Num(left["baseCost"]) + Num(left["extraCost"])).CompareTo(Num(right["baseCost"]) + Num(right["extraCost"])), Num(Obj(left["recipe"])["id"]).CompareTo(Num(Obj(right["recipe"])["id"])));
    /// <summary>酒水排序：满足点单、偏好、库存、价格，然后 ID。</summary>
    public static int CompareBeverageCandidates(JsonObject left, JsonObject right) => FirstComparison(
        Bool(right["meetsRequiredBeverage"]).CompareTo(Bool(left["meetsRequiredBeverage"])), Arr(right["matchedTags"]).Count.CompareTo(Arr(left["matchedTags"]).Count),
        InventoryRank(Num(right["ownedQuantity"])).CompareTo(InventoryRank(Num(left["ownedQuantity"]))), Num(Obj(right["beverage"])["price"]).CompareTo(Num(Obj(left["beverage"])["price"])),
        Num(Obj(left["beverage"])["id"]).CompareTo(Num(Obj(right["beverage"])["id"])));
}
