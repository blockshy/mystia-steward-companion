using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>将当晚制作规则施加于经营专用上下文。只读主线程发布的值；离线、手动试配及历史输入没有此上下文。</summary>
internal static class NightCookingRules
{
    internal const string Unavailable = "当前经营制作限制尚未完整读取，等待刷新后再推荐料理。";
    internal const string NoCooker = "当前摆放的厨具中，没有可确认能做出该成品并达到预计评价的型号。";

    /// <summary>将配方原生编号与商品编号明确分开；材料禁制同时作用于基础料和加料。</summary>
    internal static void Apply(JsonObject context, JsonObject runtime, JsonObject data, bool standardEvaluation, NightRecommendationModules modules)
    {
        if (!runtime.ContainsKey("nightCookingRules")) return;
        var rules = runtime["nightCookingRules"] as JsonObject;
        var fields = new[] { "activeTimedBuffIds", "lockedRecipeIds", "menuRecipeIds", "sealedIngredientIds", "sealedIngredientTagIds", "extraCookTagIds" };
        if (Str(rules?["status"]) != "ready" || fields.Any(field => rules![field] is not JsonArray list ||
            list.Any(value => !Integer(value) || Num(value) < (field is "extraCookTagIds" or "sealedIngredientTagIds" ? int.MinValue : 0) || Num(value) > int.MaxValue))
            || new[] { "ingredientCostMultiplier", "beverageCostMultiplier" }.Any(field => !Integer(rules![field]) || Num(rules[field]) is < 1 or > int.MaxValue)
            || new[] { "freeCook", "freeBeverage" }.Any(field => rules![field] is not JsonValue value || !value.TryGetValue<bool>(out _))
            || !Bool(runtime["placedCookerSnapshotComplete"]))
        {
            context["nightRulesUnavailable"] = true;
            context["availableRecipeIds"] = new JsonArray();
            return;
        }
        var active = Numbers(rules!["activeTimedBuffIds"]).ToHashSet();
        // 默认双开保持既有上下文形状；只把关闭状态传给候选与配对，绝不改变原生作用域或开锅请求。
        if (!modules.Cooker) context["nightIgnoreCookerBenefits"] = true;
        if (!modules.Buff) context["nightIgnoreBuffBenefits"] = true;
        var locked = Numbers(rules["lockedRecipeIds"]).ToHashSet();
        var menu = Numbers(rules["menuRecipeIds"]).ToHashSet();
        var sealedIds = Numbers(rules["sealedIngredientIds"]).ToHashSet();
        var legendary = Str(data["foodTagIdMap"]?["5"], "传说");
        var sealedTags = Numbers(rules["sealedIngredientTagIds"]).Select(id => Str(data["foodTagIdMap"]?[Key(id)])).ToHashSet();
        if (sealedTags.Contains(""))
        { context["nightRulesUnavailable"] = true; context["availableRecipeIds"] = new JsonArray(); return; }
        sealedIds.UnionWith(Objects(data["ingredients"]).Where(i => Strings(i["tags"]).Any(sealedTags.Contains)).Select(i => Num(i["id"])));
        if (active.Contains(152))
        {
            context["nightBannedFoodTag"] = legendary;
            sealedIds.UnionWith(Objects(data["ingredients"]).Where(i => Strings(i["tags"]).Contains(legendary)).Select(i => Num(i["id"])));
        }
        // 原生的封锁与菜单按配方编号判断；同一种商品可有多种做法，不能丢失这层区别。
        context["nightLockedRecipes"] = Array(locked.OrderBy(id => id));
        if (active.Contains(162)) context["nightMenuOnly"] = true;
        context["disabledIngredientIds"] = Array(sealedIds.OrderBy(id => id));
        var extraTags = Numbers(rules["extraCookTagIds"]).Select(id => Str(data["foodTagIdMap"]?[Key(id)])).ToArray();
        if (extraTags.Any(string.IsNullOrWhiteSpace))
        {
            context["nightRulesUnavailable"] = true;
            context["availableRecipeIds"] = new JsonArray();
            return;
        }
        if (extraTags.Length > 0) context["nightExtraTags"] = Array(extraTags);
        // 原生退桌读取实物 AdditiveTags 的 4000，而不是所有有效标签或符卡编号。
        // MatchedCookCombo.GetResult 将此登记列表追加到新制品，旧成品须从实物另取事实。
        if (Numbers(rules["extraCookTagIds"]).Contains(4000)) context["nightAddsReorderPoison"] = true;
        context["nightCultureTag"] = Str(data["foodTagIdMap"]?["25"], "文化底蕴");
        context["nightAlcoholTag"] = Str(data["beverageTagIdMap"]?["1"], "中酒精");
        if (active.Contains(110)) context["ignoreIngredientTaboo"] = true;
        // 保留实际摆放型号及其受支持类型；锅的忙闲和控制器身份仅在调度与开锅时使用，不能进入推荐缓存。
        var models = GetPlacedCookerModels(runtime);
        context["nightCookerModels"] = models;
        NightCookerRecommendationModule.ProjectProfiles(context, runtime, data, modules.Cooker);
        NightBuffRecommendationModule.ProjectModifiers(context, rules, data, models, active, modules);
        // 在裁剪前滤出可用于该订单的锅类。核能的随机改菜有可验证的完工回退，评价改判仍按具体菜酒区分。
        foreach (var rare in new[] { true, false })
            context[rare ? "nightRareCookerTypes" : "nightNormalCookerTypes"] = Array(models.Where(group =>
                Numbers(group.Value).Any(id => Profile(context, (int)id).CanAttempt(active.Contains(141), active.Contains(173))
                    && (!rare || standardEvaluation || active.Contains(141) || Profile(context, (int)id).Behavior != "SparrowSeries"))).Select(group => group.Key));
        // 名称来自同一实物的本地化详情。一个型号放置多台时只保存一份，把型号显示与槽位占用解耦。
        var names = new JsonObject();
        foreach (var cooker in Objects(runtime["placedCookers"]).Where(c => Integer(c["cookerId"]) && Str(c["displayName"]).Length != 0))
            names[Key(Num(cooker["cookerId"]))] = Str(cooker["displayName"]);
        context["nightCookerNames"] = names;
        // 文化之风和猫醉步本身也是原生 MinEvalLevelSet 的调用者。当前登记完整时以成品标签、
        // 上下文实际给出的档位为准；既有快照没有登记数据时保留原版本已核实的专用分支。
        if (!modules.Buff || NightBuffRecommendationModule.ProjectEvaluationFloors(context, rules["evaluationFloors"], data))
            active.ExceptWith(new[] { 24d, 62d });
        context["nightEffectIds"] = Array(active.Where(id => id is 24 or 62 or 127 or 141 or 163 or 173).OrderBy(id => id));
        context["nightStandardEvaluation"] = standardEvaluation;
        context["nightEvaluationOrder"] = standardEvaluation && (context["nightFoodFloors"] != null || context["nightDrinkFloors"] != null
            || active.Overlaps(new double[] { 24, 62, 127, 163 })
            || !active.Contains(141) && models.Any(g => Numbers(g.Value).Any(id => Profile(context, (int)id).Behavior == "SparrowSeries")));
        context["nightFreeCook"] = Bool(rules["freeCook"]);
        context["nightMenuRecipes"] = Array(menu.OrderBy(id => id));
        context["nightIngredientMultiplier"] = Math.Max(1, Num(rules["ingredientCostMultiplier"], 1));
        context["nightFreeBeverage"] = Bool(rules["freeBeverage"]);
        context["nightBeverageMultiplier"] = Math.Max(1, Num(rules["beverageCostMultiplier"], 1));
    }


    // 每个纯托管上下文的资产表只解析一次。弱键随订单/快照一起回收，不持有 Unity 对象或跨夜控制器。
    private static readonly ConditionalWeakTable<JsonObject, Dictionary<int, NightCookerProfile>> ProfileCache = new();

    internal static NightCookerProfile Profile(JsonObject context, int id)
    {
        if (context["nightCookerProfiles"] is not JsonObject profiles) return NightCookerProfile.Legacy(id);
        var parsed = ProfileCache.GetValue(profiles, values => values.ToDictionary(p =>
            int.Parse(p.Key, System.Globalization.CultureInfo.InvariantCulture), p => NightCookerProfile.Read(p.Value as JsonObject)));
        return parsed.TryGetValue(id, out var profile) ? profile : NightCookerProfile.Unknown;
    }

    /// <summary>评分与展示共用型号集合。两台同型号厨具的忙闲、顺序和预约身份都不改变可达到的评价。</summary>
    internal static JsonObject GetPlacedCookerModels(JsonObject runtime)
    {
        var models = new JsonObject();
        foreach (var group in Objects(runtime["placedCookers"]).Where(c => Integer(c["cookerId"]) && Bool(c["couldOpen"])
                     && !Bool(c["challengeLocked"])).SelectMany(c => Strings(c["typeNames"]).Select(type => (type, id: (int)Num(c["cookerId"]))))
                 .GroupBy(item => item.type, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            models[group.Key] = Array(group.Select(item => (double)item.id).Distinct().OrderBy(id => id));
        return models;
    }

    /// <summary>将原生资产归并为型号到行为的表，供求解器和只读展示来源共用。
    /// 已锁定的锅和槽位忙闲均不提供一条新的可选行为。两台同型号且参数、锅类一致时仅保留一份；
    /// 同型号的有效证据冲突则标为未知，禁止随摆放顺序选取其中之一。旧协议缺少此能力时保留原始形状。</summary>
    internal static JsonObject? GetPlacedCookerProfiles(JsonObject runtime)
    {
        var placed = Objects(runtime["placedCookers"]).ToArray();
        if (!placed.Any(slot => slot.ContainsKey("nativeEffect"))) return null;
        var profiles = new JsonObject();
        foreach (var group in placed.Where(slot => Integer(slot["cookerId"]) && Bool(slot["couldOpen"]) && !Bool(slot["challengeLocked"]))
                     .GroupBy(slot => (int)Num(slot["cookerId"])).OrderBy(group => group.Key))
        {
            var first = RawProfile(group.First());
            // 大多数型号只摆一台，只有确实存在第二台时才比较两份规范化参数。
            string? firstText = null;
            var same = group.Skip(1).All(slot => RawProfile(slot).ToJsonString() == (firstText ??= first.ToJsonString()));
            profiles[Key(group.Key)] = same ? first : new JsonObject();
        }
        return profiles;
    }

    // 仅这些原生参数及锅类参与当前算法。使用固定字段顺序，诊断文字或 JSON 属性次序
    // 都不应使等价实物分裂为两个行为。返回的节点归调用方所有，目录翻译不会改写现场数据。
    private static readonly string[] CookerEffectFields =
    {
        "behavior", "baseTimeMultiplier", "baseReorderBonus", "extraTimeMultiplier",
        "meatTimeMultiplier", "extraReorderBonus", "meatTagId", "fullQteFailureProbability",
    };

    private static JsonObject RawProfile(JsonObject slot)
    {
        var profile = new JsonObject();
        if (slot["nativeEffect"] is JsonObject effect)
            foreach (var field in CookerEffectFields)
                if (effect.TryGetPropertyValue(field, out var value)) profile[field] = Clone(value);
        profile["types"] = Array(Arr(slot["typeIds"]).Where(id => Integer(id) && Num(id) is >= 1 and <= 5)
            .Select(id => Num(id)).Distinct().OrderBy(id => id));
        return profile;
    }

    /// <summary>确定免费且在菜单内的配方可由游戏直接导入基础料；封印仍然生效，绝不豁免禁制。</summary>
    internal static bool FreeMenuBase(JsonObject recipe, JsonObject context) => Bool(context["nightFreeCook"])
        && Integer(recipe["recipeId"]) && Numbers(context["nightMenuRecipes"]).Contains(Num(recipe["recipeId"]));

    /// <summary>对单个原生配方检查锁定和菜单门禁；成品标签按加料、厨具及流行压制后的结果另行检查。</summary>
    internal static bool AllowsRecipe(JsonObject recipe, JsonObject context) => context["nightCookerModels"] == null ||
        Integer(recipe["recipeId"]) && !Numbers(context["nightLockedRecipes"]).Contains(Num(recipe["recipeId"]))
        && (!Bool(context["nightMenuOnly"]) || Numbers(context["nightMenuRecipes"]).Contains(Num(recipe["recipeId"])));

    /// <summary>状态筛选在执行窗口裁剪前完成，避免被封成品或库存不足的组合挤占合法候选。</summary>
    internal static bool CanServeFood(JsonObject food, JsonObject context, bool rare = true)
    {
        if (context["nightCookerModels"] == null) return !Bool(context["nightRulesUnavailable"]);
        if (Str(food["supplySource"]) is "stored" or "served") return OrderDisplayStock.HasFood(food, context);
        var type = Str((food["productionRecipe"] ?? food["recipe"])?["cooker"]);
        var requiresRareCheck = rare && !Bool(context["nightIndependentChallengeScore"]) && Num(food["recipe"]?["id"]) != -1;
        return Strings(context[requiresRareCheck ? "nightRareCookerTypes" : "nightNormalCookerTypes"]).Contains(type)
            && (context["nightBannedFoodTag"] == null || !Strings(food["activeTags"]).Contains(Str(context["nightBannedFoodTag"])))
            && OrderDisplayStock.HasFood(food, context);
    }

    /// <summary>只有已确认剧毒中和生效时放开配方禁忌。材料标签优先级及挑战独立禁制仍由各自原有路径处理。</summary>
    internal static bool ForbidsExtra(JsonObject ingredient, JsonObject recipe, JsonObject context) =>
        !Bool(context["ignoreIngredientTaboo"]) && RecommendationEngine.HasForbiddenIngredientTag(ingredient, recipe);
}
