using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Recommendation;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

// 验证精确 Top-K 的最终结果，而非镜像堆实现：对照同一规则下关闭剪枝且保留全部项的完整排序，
// 覆盖预算、原生评分等价组、特殊阶段、任务/收藏从后位提升、稳定并列及 JSON 所有权。
// 反射只用于测试内部入口，不启动游戏、不访问网络、不更改生产协议。
var search = typeof(RecommendationEngine).GetMethod("SelectRareOrderPlanValues", BindingFlags.Static | BindingFlags.NonPublic)!;
var safe = typeof(OrderRecommendationService).GetMethod("SafePlanValue", BindingFlags.Static | BindingFlags.NonPublic)!;
var valueType = safe.GetParameters()[0].ParameterType;
var checks = 0; long prunedTotal = 0;
void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); checks++; }

(JsonArray Plans, long Visited, long Pruned, long Materialized, int Count) Run(JsonObject options, JsonObject[] foods,
    JsonObject[] drinks, int limit, JsonObject rule, JsonObject policy, bool prune, JsonObject? planning = null)
{
    var parameter = Expression.Parameter(valueType, "plan");
    var predicate = Expression.Lambda(typeof(Func<,>).MakeGenericType(valueType, typeof(bool)),
        Expression.Call(safe, parameter, Expression.Constant(rule)), parameter).Compile();
    // 本参照入口直接提供完整候选，最后一个私有物化适配器保持null；全量无剪枝与Top-K
    // 两侧仍消费相同完整矩阵，不能在适配签名时缩减参照范围或改用生产选优结果当期望。
    var selected = search.Invoke(null, new object?[] { options, foods, drinks, limit, rule, true, predicate, planning, prune, null })!;
    var type = selected.GetType(); var work = type.GetProperty("Work")!.GetValue(selected)!;
    long Counter(string name) => (long)work.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(work)!;
    Check(Counter("Materialized") == 0, "选优阶段提前物化了 JSON");
    var rows = new JsonArray();
    foreach (var plan in (IEnumerable)type.GetProperty("Plans")!.GetValue(selected)!)
        rows.Add((JsonObject)valueType.GetMethod("Materialize", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(plan, null)!);
    return (rows, Counter("Visited"), Counter("Pruned"), Counter("Materialized"), (int)type.GetProperty("ExecutableCount")!.GetValue(selected)!);
}

JsonObject Food(int id, int quality, int price, bool required = true, bool negative = false)
{
    var likes = Enumerable.Range(0, quality).Select(i => $"喜好{i}").ToArray();
    var tags = (required ? new[] { "点菜" } : System.Array.Empty<string>()).Concat(likes).Concat(negative ? new[] { "厌恶" } : System.Array.Empty<string>());
    var conditions = new JsonArray();
    if (!required) conditions.Add(Object(("status", "warn"), ("severity", "soft"), ("detail", "未满足料理点单")));
    if (negative) conditions.Add(Object(("status", "warn"), ("severity", "soft"), ("detail", "料理厌恶")));
    return Object(("recipe", Object(("id", id), ("recipeId", id + 1000), ("price", price), ("level", id % 5 + 1), ("name", $"料理{id}"))),
        ("activeTags", Array(tags)), ("matchedPositiveTags", Array(likes)), ("matchedNegativeTags", Array(negative ? new[] { "厌恶" } : System.Array.Empty<string>())),
        ("matchedSpecialFoodTargetTags", new JsonArray()), ("meetsRequiredFood", required), ("extraIngredients", new JsonArray()),
        ("baseCost", id % 7), ("extraCost", id % 3), ("resourcePressure", id % 4), ("conditionResults", conditions));
}

JsonObject Drink(int id, int quality, int price, bool required = true)
{
    var likes = Enumerable.Range(0, quality).Select(i => $"酒好{i}").ToArray();
    var conditions = required ? new JsonArray() : new JsonArray(Object(("status", "warn"), ("severity", "soft"), ("detail", "未满足酒水点单")));
    return Object(("beverage", Object(("id", id), ("price", price), ("level", id % 5 + 1), ("name", $"酒水{id}"))),
        ("activeTags", Array((required ? new[] { "点酒" } : System.Array.Empty<string>()).Concat(likes))), ("matchedTags", Array(likes)),
        ("meetsRequiredBeverage", required), ("ownedQuantity", id % 4 == 0 ? -1 : id + 1), ("conditionResults", conditions));
}

var customer = Object(("id", 1), ("positiveTags", Array(Enumerable.Range(0, 5).Select(i => $"喜好{i}"))),
    ("negativeTags", new JsonArray("厌恶")), ("beverageTags", Array(Enumerable.Range(0, 5).Select(i => $"酒好{i}"))));
var random = new Random(712071);
for (var seed = 0; seed < 80; seed++)
{
    var foods = Enumerable.Range(0, 20 + seed % 7).Select(i => Food(i, random.Next(4), random.Next(5, 95), random.Next(5) != 0, random.Next(6) == 0)).ToArray();
    var drinks = Enumerable.Range(0, 15 + seed % 4).Select(i => Drink(i, random.Next(3), random.Next(3, 70), random.Next(5) != 0)).ToArray();
    var rule = SpecialBusinessRules.EmptyRule();
    if (seed % 4 == 1) { rule["requiresBaseOrderMatch"] = true; rule["requiresHighEvaluation"] = true; rule["highEvaluationMinPreferenceMatches"] = 2; }
    if (seed % 4 == 2) { rule["requiresBaseOrderMatch"] = true; rule["yuyukoProgressEvaluationMode"] = "retake-tag-order"; }
    if (seed % 4 == 3) { rule["requiresBaseOrderMatch"] = true; rule["yuyukoProgressEvaluationMode"] = "story-level-sum"; }
    var sort = Object(("favoriteRecipeKeys", new JsonArray("19:")), ("favoriteBeverageIds", new JsonArray(14)),
        ("pinFavoriteRecipe", seed % 3 == 0), ("pinFavoriteBeverage", seed % 3 == 1));
    if (seed % 5 == 0) { sort["missionRecipeFoodId"] = 18; sort["missionRecipeId"] = 1018; }
    // 相同大置顶等级下混合自定义与普通项，验证比较关系能形成一致的总顺序。
    foods[0]["customRecipePinned"] = true; foods[0]["customRecipeSortOrder"] = 2;
    foods[1]["customRecipePinned"] = true; foods[1]["customRecipeSortOrder"] = 1;
    var policy = Object(("requireRecipeFavorite", seed % 7 == 0), ("requireBeverageFavorite", seed % 7 == 1));
    var profile = RecommendationEngine.BuildDefaultRecommendationSortProfile(new[] { "balanced", "resources", "profit", "simple" }[seed % 4]);
    if (seed % 8 == 0) { profile["preset"] = "custom"; Obj(Arr(profile["objectives"])[5])["direction"] = "desc"; }
    var options = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
        ("context", Object(("budgetPolicy", seed % 3 == 0 ? "warn" : "block"), ("budget", Object(("remainingBudget", 45 + seed % 30), ("willPayMoney", true))))),
        ("sortProfile", profile), ("sortContext", sort));
    var before = options.ToJsonString() + string.Join("", foods.Concat(drinks).Select(x => x.ToJsonString()));
    var full = Run(options, foods, drinks, int.MaxValue, rule, policy, false);
    foreach (var limit in new[] { 0, 1, 4, 32, 80 })
    {
        var top = Run(options, foods, drinks, limit, rule, policy, true);
        Check(top.Plans.ToJsonString() == Array(full.Plans.Take(limit)).ToJsonString(), $"Top-K 与完整枚举不同：seed={seed}, K={limit}");
        Check(top.Count == full.Count, "剪枝改变了可执行总数");
        Check(top.Visited + top.Pruned == (long)foods.Length * drinks.Length, "搜索计数不守恒");
        Check(top.Materialized == top.Plans.Count && top.Materialized <= limit, "完整 JSON 物化数量超出上限");
        prunedTotal += top.Pruned;
    }
    Check(before == options.ToJsonString() + string.Join("", foods.Concat(drinks).Select(x => x.ToJsonString())), "搜索修改了输入");
}

// 公共 JSON 入口仍输出独立节点；limit 只限制输出，不能改变归一化范围或稳定并列。
var tieFoods = new[] { Food(4, 2, 30), Food(4, 2, 30) };
var tieDrinks = new[] { Drink(2, 1, 10), Drink(2, 1, 10) };
tieFoods[0]["marker"] = "first"; tieFoods[1]["marker"] = "second";
var tieOptions = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"), ("context", new JsonObject()),
    ("foodCandidates", Array(tieFoods)), ("beverageCandidates", Array(tieDrinks)), ("limit", 3));
var tieResult = RecommendationEngine.BuildRareOrderPlansFromCandidates(tieOptions);
Check(Str(tieResult[0]?["food"]?["marker"]) == "first" && Str(tieResult[1]?["food"]?["marker"]) == "first" && Str(tieResult[2]?["food"]?["marker"]) == "second", "完全并列没有保留笛卡尔积顺序");
Obj(tieResult[0]?["food"])["marker"] = "changed";
Check(Str(tieResult[1]?["food"]?["marker"]) == "first" && Str(tieOptions["foodCandidates"]?[0]?["marker"]) == "first", "返回值共享了可变 JSON 子树");
Check(prunedTotal > 0, "专项测试没有触发任何可证明剪枝");

// 旧条件比较的最小循环：A/B 均为自定义且 order(A)<order(B)，C 为普通项；特殊统一置顶后
// level(B)>level(C)>level(A)，旧比较得到 A<B、B<C、C<A。现在先形成自定义组，六种输入
// 排列都必须给出同一总顺序，普通场景不同 pin 等级的先后关系不受此修复影响。
var a = Food(31, 2, 30); var b = Food(32, 2, 30); var c = Food(33, 2, 30);
a["customRecipePinned"] = true; a["customRecipeSortOrder"] = 1; Obj(a["recipe"])["level"] = 1;
b["customRecipePinned"] = true; b["customRecipeSortOrder"] = 2; Obj(b["recipe"])["level"] = 3;
Obj(c["recipe"])["level"] = 2;
var transitiveSort = Object(("specialPreferDamageLevel", true), ("specialKoishiLevelToDamage", Object(("1", 1), ("2", 2), ("3", 3), ("4", 4))));
foreach (var permutation in new[] { new[] { a, b, c }, new[] { a, c, b }, new[] { b, a, c }, new[] { b, c, a }, new[] { c, a, b }, new[] { c, b, a } })
{
    var options = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
        ("context", new JsonObject()), ("sortContext", transitiveSort), ("foodCandidates", Array(permutation)), ("beverageCandidates", Array(new[] { Drink(1, 1, 10) })));
    var ordered = RecommendationEngine.BuildRareOrderPlansFromCandidates(options);
    Check(Objects(ordered).Select(p => Num(p["food"]?["recipe"]?["id"])).SequenceEqual(new double[] { 31, 32, 33 }), "特殊统一置顶后的比较关系仍依赖输入排列");
}
// 原生档位与用户排序是两个独立优先层：质量提高可越过成本偏好；同档位仍尊重八目标，
// 收藏和任务置顶保留既有更高优先级，而非把全部场景强制变为“只选择 ExGood”。
var cheapNormal = Food(41, 0, 10); cheapNormal["baseCost"] = 1;
var expensivePerfect = Food(42, 2, 100); expensivePerfect["baseCost"] = 100;
var cheapPerfect = Food(43, 3, 50); cheapPerfect["baseCost"] = 2;
var costProfile = RecommendationEngine.BuildDefaultRecommendationSortProfile("custom");
foreach (var objective in Objects(costProfile["objectives"])) { objective["enabled"] = Str(objective["key"]) == "totalCost"; objective["weight"] = 100; }
JsonArray QualityPlans(JsonObject[] foods, JsonObject? sort = null) => RecommendationEngine.BuildRareOrderPlansFromCandidates(Object(
    ("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"), ("context", new JsonObject()),
    ("foodCandidates", Array(foods)), ("beverageCandidates", Array(new[] { Drink(1, 0, 10) })), ("sortProfile", costProfile), ("sortContext", sort ?? new JsonObject())));
Check(Num(QualityPlans(new[] { cheapNormal, expensivePerfect })[0]?["food"]?["recipe"]?["id"]) == 42, "原生较高档位未优先于成本偏好");
Check(Num(QualityPlans(new[] { expensivePerfect, cheapPerfect })[0]?["food"]?["recipe"]?["id"]) == 43, "同原生档位没有继续尊重成本目标");
Check(Num(QualityPlans(new[] { cheapNormal, expensivePerfect }, Object(("pinFavoriteRecipe", true), ("favoriteRecipeKeys", new JsonArray("41:"))))[0]?["food"]?["recipe"]?["id"]) == 42, "已退役收藏字段不应影响有效方案排序");
Check(Num(QualityPlans(new[] { cheapNormal, expensivePerfect }, Object(("missionRecipeFoodId", 41), ("missionRecipeId", 1041)))[0]?["food"]?["recipe"]?["id"]) == 41, "原生档位越过了已验证任务置顶");

// 公共入口会保留 blocked 项：自定义置顶在硬阻断后已失效，不能借 Pin=0 的同组
// 排序越过普通可执行方案。订单内部已过滤 blocked，仍需单独守住公共完整排序的边界。
var blockedCustom = Food(71, 0, 2000); blockedCustom["customRecipePinned"] = true; blockedCustom["customRecipeSortOrder"] = 0;
var executableOrdinary = Food(72, 0, 20);
var mixedPlans = RecommendationEngine.BuildRareOrderPlansFromCandidates(Object(("customer", customer),
    ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
    ("context", Object(("budgetPolicy", "block"), ("budget", Object(("remainingBudget", 100), ("willPayMoney", true))))),
    ("foodCandidates", Array(new[] { blockedCustom, executableOrdinary })), ("beverageCandidates", Array(new[] { Drink(1, 0, 10) }))));
Check(mixedPlans.Count == 2 && Str(mixedPlans[0]?["bucket"]) == "complete" && Str(mixedPlans[1]?["bucket"]) == "blocked",
    "公共配对入口让已硬阻断的自定义置顶越过可执行方案");
var mixedSorted = RecommendationEngine.SortRareOrderPlans(Array(mixedPlans.Reverse()));
Check(Num(mixedSorted[0]?["food"]?["recipe"]?["id"]) == 72, "公共任意方案排序仍错误提升 blocked 自定义项");
// 三项全被硬阻断时，组内顺序也必须失效；只关闭自定义分组却保留双方自定义的
// sortOrder 比较，会再次构成 A<B、B<C、C<A 的循环，导致精确堆受输入排列影响。
foreach (var permutation in new[] { new[] { a, b, c }, new[] { a, c, b }, new[] { b, a, c }, new[] { b, c, a }, new[] { c, a, b }, new[] { c, b, a } })
{
    var blockedOrder = RecommendationEngine.BuildRareOrderPlansFromCandidates(Object(("customer", customer),
        ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
        ("context", Object(("budgetPolicy", "block"), ("budget", Object(("remainingBudget", 0), ("willPayMoney", true))))),
        ("sortContext", Object(("specialPreferHighFoodLevel", true))),
        ("foodCandidates", Array(permutation)), ("beverageCandidates", Array(new[] { Drink(1, 0, 10) }))));
    Check(Objects(blockedOrder).Select(p => Num(p["food"]?["recipe"]?["id"])).SequenceEqual(new double[] { 32, 33, 31 }),
        "全部 blocked 时失效的自定义组内顺序仍形成比较循环");
}

// 原始等级的可读性属于真实映射资格，不能被标量缺省值 0 吞掉。先访问合法零级与先访问
// 损坏等级必须都只保留合法项；双侧、双顺序同时验证 Unknown 不读取也不污染数值 memo。
foreach (var foodSide in new[] { true, false })
foreach (var invalidKind in new[] { "missing", "null", "numeric-string", "text", "boolean", "fraction", "negative" })
foreach (var invalidFirst in new[] { false, true })
{
    var validFood = Food(51, 0, 20); var validDrink = Drink(61, 0, 10);
    Obj(validFood["recipe"])["level"] = 0; Obj(validDrink["beverage"])["level"] = 0;
    validFood["marker"] = "valid"; validDrink["marker"] = "valid";
    var invalid = Obj(Clone(foodSide ? validFood : validDrink)); invalid["marker"] = "invalid";
    var item = Obj(invalid[foodSide ? "recipe" : "beverage"]);
    if (invalidKind == "missing") item.Remove("level");
    else item["level"] = invalidKind switch
    {
        "null" => null, "numeric-string" => JsonValue.Create("0"), "text" => JsonValue.Create("unknown"),
        "boolean" => JsonValue.Create(false), "fraction" => JsonValue.Create(0.5), _ => JsonValue.Create(-1),
    };
    var valid = foodSide ? validFood : validDrink;
    var candidates = invalidFirst ? new[] { invalid, valid } : new[] { valid, invalid };
    var table = Object(("0", 7));
    var rule = SpecialBusinessRules.EmptyRule(); rule["preferKoishiDamage"] = true;
    rule["requiresBaseOrderMatch"] = true; rule["koishiLevelToDamage"] = Clone(table);
    var options = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
        ("context", new JsonObject()), ("sortContext", Object(("specialPreferDamageLevel", true), ("specialKoishiLevelToDamage", table))));
    var result = Run(options, foodSide ? candidates : new[] { validFood }, foodSide ? new[] { validDrink } : candidates,
        80, rule, new JsonObject(), false, Object(("levelToDamage", table)));
    Check(result.Count == 1 && result.Plans.Count == 1, $"损坏等级污染了恋缓存资格：food={foodSide},kind={invalidKind},invalidFirst={invalidFirst}");
    Check(Str(result.Plans[0]?[foodSide ? "food" : "beverage"]?["marker"]) == "valid", "合法零级被未知等级替代");
    Check(OrderRecommendationService.SafePlan(Obj(result.Plans[0]), rule), "轻量资格与公共 JSON 资格不一致");
}

// 本轮怪诞 P2 的“目标恰好被顾客厌恶”会产生真实 ExGood，但旧无厌恶预筛把整组删掉。
// 对照关闭组剪枝的完整搜索与开启剪枝的 Top-K，并复核公共 JSON 资格，防止只修其中一层。
var forcedRule = SpecialBusinessRules.BuildOrderRule(Object(("active", true), ("challengeTypeAvailable", true),
    ("challengeType", SpecialBusinessRules.WackyChallenge), ("phase", "Phase2"), ("foodTargetTags", new JsonArray("厌恶"))), "wacky-rare-guest");
var forcedOptions = Object(("customer", customer), ("requiredFoodTag", "点菜"), ("requiredBeverageTag", "点酒"),
    ("context", new JsonObject()), ("sortContext", new JsonObject()));
var forcedFoods = new[] { Food(901, 3, 20, negative: true), Food(902, 0, 20, negative: true), Food(903, 4, 20) };
var forcedDrinks = new[] { Drink(904, 1, 10), Drink(905, 0, 10) };
var forcedFull = Run(forcedOptions, forcedFoods, forcedDrinks, int.MaxValue, forcedRule, new JsonObject(), false);
var forcedTop = Run(forcedOptions, forcedFoods, forcedDrinks, 80, forcedRule, new JsonObject(), true);
Check(forcedFull.Count == 2 && forcedTop.Count == 2 && forcedTop.Plans.ToJsonString() == forcedFull.Plans.ToJsonString(),
    "强制目标厌恶只保留两份实际达到 ExGood 的组合；组剪枝不能提前排除");
foreach (var plan in Objects(forcedTop.Plans))
{
    Check(OrderRecommendationService.SafePlan(plan, forcedRule), "完整方案与轻量强制目标资格一致");
    var native = NativeEvaluation.EvaluateCandidatePair(plan["food"], plan["beverage"], plan["demand"]);
    Check(native.NegativeCount == 1 && native.EvaluationScore == 4, "强制厌恶保留真实扣分，不伪造最高评价");
    var extraHate = Obj(Clone(plan));
    Arr(Obj(extraHate["demand"])["customer"]?["negativeTags"]).Add("其它厌恶");
    Arr(Obj(extraHate["food"])["activeTags"]).Add("其它厌恶");
    Check(!OrderRecommendationService.SafePlan(extraHate, forcedRule), "目标例外不放行其它料理厌恶");
    var hatedDrink = Obj(Clone(plan));
    Obj(Obj(hatedDrink["demand"])["customer"])["beverageNegativeTags"] = new JsonArray("厌酒");
    Arr(Obj(hatedDrink["beverage"])["activeTags"]).Add("厌酒");
    Check(!OrderRecommendationService.SafePlan(hatedDrink, forcedRule), "目标例外不放行酒水厌恶");
    foreach (var field in new[] { "meetsRequiredFood", "meetsRequiredBeverage" })
    {
        var missing = Obj(Clone(plan)); Obj(missing[field == "meetsRequiredFood" ? "food" : "beverage"])[field] = false;
        Check(!OrderRecommendationService.SafePlan(missing, forcedRule), "强制目标不能绕过原点单");
    }
}
// 删除窄例外后必须恢复旧严格行为；其它挑战与阶段根本不能构造该开关。
var strictForced = Obj(Clone(forcedRule)); strictForced.Remove("allowWackyForcedFoodNegativeTag");
Check(Run(forcedOptions, forcedFoods, forcedDrinks, 80, strictForced, new JsonObject(), true).Count == 0, "原无厌恶策略未被全局放宽");
foreach (var (challenge, phase, role) in new[] {
    ("Story_Basic", "Phase2", ""), ("Challenge_Yuyuko", "Phase2", SpecialBusinessRules.YuyukoRole),
    ("Challenge_Yuyuko", "Phase3", SpecialBusinessRules.YuyukoRole), (SpecialBusinessRules.YuumaChallenge, "Phase2", SpecialBusinessRules.YuumaRole),
    (SpecialBusinessRules.WackyChallenge, "Phase1", "wacky-rare-guest"), (SpecialBusinessRules.WackyChallenge, "Phase3", "wacky-rare-guest") })
{
    var unchanged = SpecialBusinessRules.BuildOrderRule(Object(("active", true), ("challengeTypeAvailable", true),
        ("challengeType", challenge), ("phase", phase), ("foodTargetTags", new JsonArray("厌恶", "点菜"))), role);
    Check(!Bool(unchanged["allowWackyForcedFoodNegativeTag"]), "普通/幽幽子/尤魔/怪诞其它阶段不得取得目标厌恶例外");
}
var ambiguous = Obj(Clone(forcedRule)); Arr(Obj(ambiguous["foodTarget"])["tags"]).Add("另一目标");
Check(Run(forcedOptions, forcedFoods, forcedDrinks, 80, ambiguous, new JsonObject(), true).Count == 0, "多目标歧义不能扩大厌恶例外");

var baselineArgument = System.Array.IndexOf(args, "--baseline");
checks += PopularityChecks.Run();
var baselinePath = baselineArgument >= 0 && baselineArgument + 1 < args.Length ? args[baselineArgument + 1] : null;
for (var argument = 0; argument + 1 < args.Length; argument += 2)
{
    if (args[argument] == "--baseline") checks += BeamBaselineChecks.Run(args[argument + 1]);
    else if (args[argument] == "--catalog")
    {
        var catalog = Obj(JsonNode.Parse(File.ReadAllText(Path.GetFullPath(args[argument + 1]))));
        var context = Object(("availableRecipeIds", Array(Objects(catalog["recipes"]).Select(r => Num(r["id"])))),
            ("availableIngredientIds", Array(Objects(catalog["ingredients"]).Select(r => Num(r["id"])))),
            ("availableBeverageIds", Array(Objects(catalog["beverages"]).Select(r => Num(r["id"])))),
            ("ownedIngredientQty", new JsonObject()), ("ownedBeverageQty", new JsonObject()),
            ("maxExtraIngredients", 5), ("hasCookerSnapshot", false), ("filterMissingCookers", false),
            ("tagPriorityRules", catalog["tagPriorityRules"]));
        foreach (var item in Objects(catalog["ingredients"])) Obj(context["ownedIngredientQty"])[Key(Num(item["id"]))] = 20;
        foreach (var item in Objects(catalog["beverages"])) Obj(context["ownedBeverageQty"])[Key(Num(item["id"]))] = 20;
        var index = 0;
        foreach (var profile in Objects(catalog["rareCustomerProfiles"]))
        {
            var foodTag = Strings(profile["positiveTags"]).FirstOrDefault(t => t is not ("流行喜爱" or "流行厌恶")) ?? "";
            var beverageTag = Strings(profile["beverageTags"]).FirstOrDefault(t => t is not ("流行喜爱" or "流行厌恶")) ?? "";
            if (foodTag.Length == 0 || beverageTag.Length == 0) throw new InvalidDataException("真实客人目录缺少可用于点单的标签");
            var demand = Object(("customer", profile), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag));
            var allFoods = RecommendationEngine.BuildRareFoodCandidates(catalog, demand, context);
            if (baselinePath != null)
            {
                BeamBaselineChecks.VerifyCompleteCatalogCandidates(baselinePath, catalog, demand, context, allFoods);
                checks++;
            }
            var foods = Objects(allFoods).Take(80).ToArray();
            var drinks = Objects(RecommendationEngine.BuildRareBeverageCandidates(catalog, demand, context)).Take(40).ToArray();
            var options = Object(("customer", profile), ("requiredFoodTag", foodTag), ("requiredBeverageTag", beverageTag),
                ("context", Object(("budgetPolicy", index % 2 == 0 ? "block" : "warn"), ("budget", Object(("remainingBudget", 80 + index % 4 * 60), ("willPayMoney", true))))),
                ("sortProfile", RecommendationEngine.BuildDefaultRecommendationSortProfile(new[] { "balanced", "resources", "profit", "simple" }[index % 4])), ("sortContext", new JsonObject()));
            var rule = SpecialBusinessRules.EmptyRule(); var policy = new JsonObject();
            var full = Run(options, foods, drinks, int.MaxValue, rule, policy, false);
            foreach (var limit in new[] { 1, 4, 32, 80 })
            {
                var top = Run(options, foods, drinks, limit, rule, policy, true);
                Check(top.Plans.ToJsonString() == Array(full.Plans.Take(limit)).ToJsonString(), $"真实完整目录Top-K不同：客人={Num(profile["id"])}，K={limit}");
                Check(top.Count == full.Count, "真实目录剪枝丢失可执行方案");
                Check(top.Materialized <= limit, "真实目录输出超额物化");
            }
            Console.WriteLine($"PASS real catalog Top-K: customer={Key(Num(profile["id"]))}; candidates={foods.Length}x{drinks.Length}; index={++index}");
        }
        Check(index > 0, "真实目录没有稀客画像");
    }
}
Console.WriteLine($"PASS recommendation pair search: {checks} checks; pruned combinations across probes={prunedTotal}.");
