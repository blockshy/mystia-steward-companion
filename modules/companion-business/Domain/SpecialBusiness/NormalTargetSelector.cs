using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.Support;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.SpecialBusiness;

/// <summary>
/// 特殊经营普通形态订单的纯目标选择。保留不同挑战的原配方要求、有限候选上限和失败说明。
/// 无缓存的调用结果仅依赖当前完整输入，宿主可按完整输入签名进行有界缓存。
/// </summary>
public static partial class NormalTargetSelector
{
    private static readonly string[] AllPlaces = { "妖怪兽道", "人间之里", "博丽神社", "红魔馆", "迷途竹林", "魔法森林", "妖怪之山", "旧地狱", "地灵殿", "命莲寺", "神灵庙", "太阳花田", "辉针城", "月之都", "魔界" };
    /// <summary>
    /// 根据已识别的特殊经营种类路由普客目标选择；类型未知或未适配时返回带说明的空目标。
    /// 可选缓存由调用方限定生命周期，必须与输入签名规则配套使用，不能跨会话复用旧目标。
    /// </summary>
    public static JsonObject Select(JsonObject args, OrderCandidateCache? cache = null)
        => Select(new SelectionInput(args), cache);

    /// <summary>
    /// 订单组合根的内部只读入口。目录、运行时及订单只按引用读取，不能为了参数袋先深复制
    /// 整个目录；公共JsonObject入口、独立输出及当前订单重绑语义保持不变。
    /// </summary>
    internal static JsonObject SelectOrder(OrderRecommendationInput payload, JsonObject order, OrderCandidateCache? cache, bool includeAlternatives)
        => Select(new SelectionInput(payload, order, includeAlternatives), cache);

    private static JsonObject Select(SelectionInput args, OrderCandidateCache? cache)
    {
        using var measurement = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.Selection);
        cache ??= new OrderCandidateCache(); var special = args["specialBusiness"]; var s = Obj(special);
        if (special != null && !Bool(s["challengeTypeAvailable"])) return Empty(SpecialBusinessRules.TextOr(Str(s["error"]).Trim(), "特殊经营类型暂时无法读取，自动化目标已暂停。"));
        if (args["runtime"] is JsonObject live && live.ContainsKey("nightCookingRules") && Str((live["nightCookingRules"] as JsonObject)?["status"]) != "ready")
            return Empty(NightCookingRules.Unavailable);
        if (!Bool(s["active"])) return args["runtime"] is JsonObject normalRuntime && normalRuntime.ContainsKey("nightCookingRules")
            ? SelectFixedNightOrder(args) : Empty();
        if (args["runtime"] is JsonObject runtime && !RecommendationEngine.IsPopularityContextAvailable(runtime))
            return Empty(RecommendationEngine.PopularityUnavailableMessage);
        var challenge = Str(s["challengeType"]);
        if (!SpecialBusinessRules.IsRegistered(challenge)) return Empty($"{SpecialBusinessRules.TextOr(Str(s["displayName"]).Trim(), SpecialBusinessRules.TextOr(challenge, "当前特殊经营"))}尚未适配普客自动化执行目标，当前订单已暂停。");
        // 既有挑战只在指定角色/阶段另选食谱。其余普通原单同样需要型号许可，再由调度器预约。
        if (args["runtime"]?["nightCookingRules"] != null && !SpecialBusinessRules.RequiresNormalTarget(s, Str(args["order"]?["specialBusinessRole"])))
            return SelectFixedNightOrder(args);
        if (challenge == SpecialBusinessRules.WackyChallenge) return SelectWacky(args, cache);
        if (SpecialBusinessRules.IsYuyuko(challenge))
            return CachedSelection(cache, args.CacheInput(), args, () => SelectYuyuko(args, cache));
        if (challenge == SpecialBusinessRules.YuumaChallenge) return CachedSelection(cache, args.CacheInput(), args, () => SelectYuuma(args, cache));
        return Empty();
    }
    public static JsonObject Empty(string message = "") => Object(("target", null), ("message", message));

    /// <summary>提供可直接聚合的短原因，并保留每道菜的具体阻断详情；仅在已读到完整营业规则时判断实物型号。</summary>
    private static JsonObject Blocked(string reason, string detail) => Object(("target", null), ("message", detail), ("blockReason", reason));

    private static JsonObject? CookingBlock(JsonObject food, JsonObject context, JsonObject data)
    {
        if (context["nightCookerModels"] is not JsonObject models) return null;
        var type = Str(food["recipe"]?["cooker"]);
        if (type.Length == 0) return Blocked("厨具类型未读到", "尚未读到这道料理所需的厨具类型。");
        if (Numbers(models[type]).Length == 0) return Blocked($"缺少{type}", $"当前没有摆放可制作这道料理的{type}。");
        if (!Strings(context["nightNormalCookerTypes"]).Contains(type))
            return Blocked($"{type}型号不适用", $"当前摆放的{type}没有能按本单评价规则制作的型号。");
        var banned = Str(context["nightBannedFoodTag"]);
        if (banned.Length > 0 && Strings(food["activeTags"]).Contains(banned))
            return Blocked($"禁止{banned}成品", $"成品带有当前经营禁止的「{banned}」标签。");
        var shortage = OrderDisplayStock.FoodShortage(food, context, data);
        return shortage.Length == 0 ? null : Blocked("缺少制作材料", shortage);
    }

    /// <summary>固定点单保留原始菜酒与零加料，仅验证当晚能否制作，并将同档可用型号交给预约层。</summary>
    private static JsonObject SelectFixedNightOrder(SelectionInput args)
    {
        var context = Context(args);
        if (context == null || Bool(context["nightRulesUnavailable"])) return Empty(NightCookingRules.Unavailable);
        var order = Obj(args["order"]); var data = Obj(args["data"]);
        var recipe = Recipe(order, data); var beverage = Beverage(order, data);
        var foodServed = Bool(order["hasServedFood"]); var drinkServed = Bool(order["hasServedBeverage"]);
        if (recipe == null || beverage == null) return Blocked("原单目录缺失", "尚未读到原单指定的配方或酒水。");
        if (!foodServed && !Numbers(context["availableRecipeIds"]).Contains(Num(recipe["id"])))
            return Blocked("原单未解锁", "原单料理不在当前已解锁配方中。");
        if (!foodServed && !NightCookingRules.AllowsRecipe(recipe, context))
            return Blocked("配方受限", "原单配方已被封锁或不在当晚限定菜单中。");
        var forbidden = Numbers(context["disabledIngredientIds"]).Concat(Numbers(context["excludedIngredientIds"])).ToHashSet();
        if (!foodServed && (recipe["ingredientIds"] is not JsonArray ingredientIds || Numbers(ingredientIds).Any(forbidden.Contains)))
            return Empty("原单所需材料已被封印、排除或尚未完整读取。");
        var food = Object(("recipe", recipe), ("extraIngredients", new JsonArray()));
        food["activeTags"] = Clone(RecommendationEngine.ResolveFoodTags(RecommendationEngine.CopyPopularityContext(context,
            Object(("recipe", recipe), ("extraIngredients", new JsonArray()), ("nightExtraTags", context["nightExtraTags"]),
                ("popularFoodTag", context["popularFoodTag"]), ("popularHateFoodTag", context["popularHateFoodTag"]),
                ("famousShopEnabled", context["famousShopEnabled"]), ("tagPriorityRules", context["tagPriorityRules"]))))["activeTags"]);
        if (!foodServed && CookingBlock(food, context, data) is { } blocked) return blocked;
        var drink = Object(("beverage", beverage), ("activeTags", RecommendationEngine.ResolveBeverageTags(
            RecommendationEngine.CopyPopularityContext(context, Object(("beverage", beverage), ("tagPriorityRules", context["tagPriorityRules"]))))["activeTags"]));
        if (!drinkServed && (!Numbers(context["availableBeverageIds"]).Contains(Num(beverage["id"])) ||
            !OrderDisplayStock.HasBeverage(context, Num(beverage["id"])) || Numbers(context["excludedBeverageIds"]).Contains(Num(beverage["id"]))))
            return Empty("原单酒水被排除或库存不足。");
        var cookers = new NightCookerEvaluation(context, food, rare: false);
        if (!foodServed && !cookers.HasModels) return Empty(NightCookingRules.NoCooker);
        var selection = Target(order, food, drink, "按原订单提供料理与酒水。");
        var prediction = cookers.Predict(2, 2, cookers.IsMediumAlcohol(drink), rare: false,
            NightCookerEvaluation.MatchedFloor(context["nightDrinkFloors"], Strings(drink["activeTags"])),
            drinkServed ? NullableNumber(order["servedBeverageId"]) : NullableNumber(beverage["id"]));
        // 普通原菜原酒以2起算，成品新增喜好标签可升3；只有已证评价保底才发布固定预测档位。
        // 已送的菜酒没有成品标签/来源证据，仍允许处理余项，不能替其回填预测或虚构原锅。
        if (foodServed)
        {
            var destination = Obj(selection["target"]);
            destination["eligibleCookerIds"] = new JsonArray();
            var servedDrinkId = drinkServed ? NullableNumber(order["servedBeverageId"]) : NullableNumber(beverage["id"]);
            if ((!Bool(context["nightIgnoreBuffBenefits"]) || !Bool(context["nightIgnoreCookerBenefits"]))
                && Bool(order["servedFoodHasReorderPoison"]) && servedDrinkId.HasValue && servedDrinkId != 24)
            {
                destination["reorderChanceContribution"] = 0;
                destination["cookerEvaluationReason"] = "已上桌的料理带忧郁之毒，未搭配牛奶，本单后客人会离桌。";
            }
        }
        else prediction.Write(Obj(selection["target"]), context, !drinkServed && prediction.Score == 3);
        return selection;
    }
    private static JsonObject? Context(SelectionInput args)
    {
        if (args["runtime"] is not JsonObject runtime) return null;
        var data = Obj(args["data"]); var sets = RuntimeRecommendationSupport.BuildRuntimeSets(runtime, data);
        if (sets == null) return null;
        var context = RuntimeRecommendationSupport.BuildRecommendationRuntimeContext(runtime, sets, Obj(args["preferences"]), data);
        NightCookingRules.Apply(context, runtime, data, !Bool(args["specialBusiness"]?["active"]), NightRecommendationModules.Read(args["preferences"]));
        if (context["nightCookerModels"] != null && args["order"] is JsonObject order)
        {
            // 普客挑战亦可能只剩半单。候选中的配酒或新锅不能覆盖已经上桌的实物，
            // 酒在投递途中或具体编号缺读时继续保留 null，不按原菜单猜测牛奶。
            if (Bool(order["hasServedBeverage"])) context["nightNormalServedDrink"] = Clone(order["servedBeverageId"]);
            if (Bool(order["hasServedFood"]))
            {
                context["nightNormalFoodServed"] = true;
                if (Bool(order["servedFoodHasReorderPoison"])) context["nightServedReorderPoison"] = true;
            }
        }
        if (context["nightReorderModifiers"] != null)
        {
            var gate = NightCookerEvaluation.ReorderGate(args["order"] as JsonObject);
            if (gate.NoBenefit) context["nightNoReorder"] = true;
            if (gate.NoBenefit && NightCookerEvaluation.ForcedNextOrder(args["order"] as JsonObject)) context["nightForcedNextOrder"] = true;
            if (gate.Unknown) context["nightReorderOverride"] = true;
        }
        RecommendationEngine.ApplyCookerPreferences(context, args["preferences"]?["recommendationSortProfile"]);
        return context;
    }
    private static JsonObject? Recipe(JsonObject o, JsonObject data) => Objects(data["recipes"]).LastOrDefault(x => Num(x["id"]) == Num(o["foodId"]));
    private static JsonObject? Beverage(JsonObject o, JsonObject data) => Objects(data["beverages"]).FirstOrDefault(x => Num(x["id"]) == Num(o["beverageId"]));
    public static bool NoHardFailures(JsonObject candidate, string? ignored = null) => !Objects(candidate["conditionResults"]).Any(x => Str(x["id"]) != ignored && Str(x["status"]) == "fail" && Str(x["severity"]) == "hard");
    private static int Count(JsonObject value, string field) => Arr(value[field]).Count;
    private static double Number(JsonObject value, string owner, string field) => Num(Obj(value[owner])[field]);
    private static double Stock(JsonObject value, double maximum) => Num(value["ownedQuantity"]) == -1 ? maximum : Math.Min(Num(value["ownedQuantity"]), maximum);
    private static string First(IEnumerable<string> tags) => tags.FirstOrDefault(x => x.Trim().Length > 0) ?? "";
    private static string FoodLabel(JsonObject o, string prefix = "#") => SpecialBusinessRules.TextOr(Str(o["foodName"]), prefix + Key(Num(o["foodId"])));
    private static string BeverageLabel(JsonObject o, string prefix = "#") => SpecialBusinessRules.TextOr(Str(o["beverageName"]), prefix + Key(Num(o["beverageId"])));
    /// <summary>将普客或合成偏好适配为统一候选搜索需求；需求类型不改变原订单在运行时的身份。</summary>
    public static JsonObject Demand(JsonObject customer, string food = "", string beverage = "", JsonNode? target = null)
    { var result = Object(("type", "rare-tag-order"), ("customer", customer), ("requiredFoodTag", food), ("requiredBeverageTag", beverage)); if (target != null) result["specialFoodTarget"] = Clone(target); return result; }
    public static JsonObject Customer(double id, string name, IEnumerable<string> food, IEnumerable<string> negative, IEnumerable<string> beverage, bool allPlaces = true) => Object(
        ("id", id), ("name", name), ("description", ""), ("dlc", 0), ("places", Array(allPlaces ? AllPlaces : System.Array.Empty<string>())), ("price", new JsonArray(0, 0)), ("enduranceLimit", 1),
        ("positiveTags", Array(food)), ("negativeTags", Array(negative)), ("beverageTags", Array(beverage)), ("collection", false), ("evaluation", new JsonObject()), ("spellCards", Object(("positive", new JsonArray()), ("negative", new JsonArray()))));
    public static JsonObject? ExactCustomer(JsonObject data, double id)
    {
        var profile = Objects(data["rareCustomerProfiles"]).FirstOrDefault(x => Num(x["id"]) == id);
        return profile == null ? null : CopyBeverageNegativeTags(Customer(Num(profile["id"]), Str(profile["name"]),
            Strings(profile["positiveTags"]), Strings(profile["negativeTags"]), Strings(profile["beverageTags"]), false), profile);
    }
    private static JsonObject SyntheticCustomer(JsonObject o, JsonObject data, bool preferRare, JsonNode? fallback)
    {
        var role = Str(o["specialBusinessRole"]).Trim(); var allowRare = role.Length > 0 && role != "wacky-target-order";
        var rare = allowRare && o["guestId"] != null ? Objects(data["rareCustomers"]).FirstOrDefault(x => Num(x["id"]) == Num(o["guestId"])) : null;
        // 直接采用完整稀客画像时也交付独立 JSON；特殊需求不得通过修改结果反向污染运行时目录。
        if (preferRare && rare != null) return Obj(Clone(rare));
        var normal = o["guestId"] == null ? null : Objects(data["normalCustomers"]).FirstOrDefault(x => Num(x["id"]) == Num(o["guestId"]));
        return CopyBeverageNegativeTags(Customer(Num(o["guestId"], -1), SpecialBusinessRules.TextOr(Str(o["guestName"]), "普客"),
            SpecialBusinessRules.NormalizeTags(Strings(o["foodPreferenceTags"]).Concat(Strings(normal?["positiveTags"])).Concat(Strings(rare?["positiveTags"])).Concat(Strings(fallback))),
            Strings(rare?["negativeTags"]), SpecialBusinessRules.NormalizeTags(Strings(o["beveragePreferenceTags"]).Concat(Strings(normal?["beverageTags"])).Concat(Strings(rare?["beverageTags"])))), rare);
    }

    /// <summary>
    /// 画像重建必须保留独立的酒水厌恶来源。只在源字段存在时复制，保持旧无字段输入的完整
    /// JSON 形状；显式空数组/空值原样保留，且结果不能共享输入或其他需求的可变 JSON 节点。
    /// </summary>
    private static JsonObject CopyBeverageNegativeTags(JsonObject customer, JsonObject? source)
    {
        if (source?.ContainsKey("beverageNegativeTags") == true)
            customer["beverageNegativeTags"] = Clone(source["beverageNegativeTags"]);
        return customer;
    }
    /// <summary>同时保存原订单匹配编号和实际执行编号，使替代方案不能脱离触发它的原始订单。</summary>
    private static JsonObject Target(JsonObject order, JsonObject food, JsonObject beverage, string reason, JsonObject? options = null)
    {
        options ??= new JsonObject(); var result = SpecialBusinessRules.EmptyWirePolicy(); var recipe = Obj(food["recipe"]); var drink = Obj(beverage["beverage"]);
        foreach (var p in Object(("matchFoodId", order["foodId"]), ("matchBeverageId", order["beverageId"]), ("foodId", recipe["id"]), ("recipeId", recipe["recipeId"]), ("allowYuumaControlledProgression", Bool(options["allowYuumaControlledProgression"])),
            ("recipeName", recipe["name"]), ("extraIngredientIds", Array(Objects(food["extraIngredients"]).Select(x => x["id"]))), ("beverageId", drink["id"]), ("beverageName", drink["name"]), ("cookerName", recipe["cooker"]), ("foodTags", food["activeTags"]),
            ("expectedFoodModifierTags", Array(SpecialBusinessRules.NormalizeTags(options["expectedFoodModifierTags"]))), ("beverageTags", beverage["activeTags"]), ("specialTargetFoodTags", Array(SpecialBusinessRules.NormalizeTags(options["specialTargetFoodTags"]))), ("reason", reason))) result[p.Key] = Clone(p.Value);
        if (Str(options["executionMode"]).Length > 0) result["executionMode"] = Clone(options["executionMode"]);
        return Object(("target", result), ("message", ""));
    }
    private static JsonObject ExactData(JsonObject data, JsonObject recipe, JsonObject beverage)
    { var exact = Obj(Clone(data)); exact["recipes"] = Array(new[] { recipe }); exact["beverages"] = Array(new[] { beverage }); return exact; }
    private static JsonObject WithoutExtras(JsonObject context) { var value = Obj(Clone(context)); value["maxExtraIngredients"] = 0; return value; }

    /// <summary>
    /// 不可写的内部参数视图，不设置JsonNode.Parent、不缓存输入节点、不跨出本次同步选择。
    /// 非怪诞旧分支仍按完整参数建立缓存键；公共调用保留未知字段，订单入口生成旧字段顺序。
    /// </summary>
    private readonly struct SelectionInput
    {
        private readonly JsonObject? _source;
        private readonly OrderRecommendationInput? _payload;
        private readonly JsonObject? _order;
        private readonly JsonNode? _rejected;
        internal bool IncludeAlternatives { get; }
        // 执行专用调用维持原有输出和缓存；只有伴随窗口详情才需要有界的展示列表。
        internal SelectionInput(JsonObject source) { _source = source; _payload = null; _order = null; _rejected = source["rejectedRecipeKeys"]; IncludeAlternatives = false; }
        internal SelectionInput(OrderRecommendationInput payload, JsonObject order, bool includeAlternatives)
        { _source = null; _payload = payload; _order = order; _rejected = payload["specialBusinessRejectedRecipeKeys"] ?? new JsonArray(); IncludeAlternatives = includeAlternatives; }
        internal double? AlternativeBudget
        {
            get
            {
                var order = Obj(this["order"]);
                if (!IncludeAlternatives || Bool(order["isFreeOrder"]) ||
                    SpecialBusinessRules.TextOr(Str(this["preferences"]?["recommendationBudgetPolicy"]), "block") != "block")
                    return null;
                return Bool(order["willPayMoney"], true) ? KoishiEvaluation.NonNegativeInt(order["fund"]) : -1;
            }
        }
        internal JsonNode? this[string field] => _order == null ? _source![field] : field switch
        {
            "order" => _order,
            "rejectedRecipeKeys" => _rejected,
            _ => _payload![field],
        };
        internal JsonObject CacheInput() => _order == null ? _source! : Object(("order", _order),
            ("specialBusiness", this["specialBusiness"]), ("runtime", this["runtime"]),
            ("preferences", this["preferences"]), ("data", this["data"]), ("dataSignature", this["dataSignature"]),
            ("rejectedRecipeKeys", this["rejectedRecipeKeys"] ?? new JsonArray()));
    }
}
