using System.Reflection;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.SpecialBusiness;

// 预期值来自本轮原生反编译控制流，刻意不用生产评分函数构造期望值。
// 这里验证纯模型及安全边界；实际 Unity 回调和后置 Buff 仍须由真实游戏回执验证。
var assertions = 0;
void Equal<T>(T expected, T actual, string name)
{
    assertions++;
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{name}: expected {expected}, got {actual}");
}
JsonArray Tags(params string[] tags) => new(tags.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
JsonObject Candidate(bool food, bool required, params string[] tags) => new()
{
    [food ? "meetsRequiredFood" : "meetsRequiredBeverage"] = required,
    ["activeTags"] = Tags(tags),
    [food ? "recipe" : "beverage"] = new JsonObject { ["level"] = 2, ["price"] = 20 },
    ["matchedPositiveTags"] = Tags(tags), ["matchedTags"] = Tags(tags),
};
var demand = new JsonObject
{
    ["requiredFoodTag"] = "点菜", ["requiredBeverageTag"] = "点酒",
    ["customer"] = new JsonObject
    {
        ["positiveTags"] = Tags("点菜", "喜甲", "喜乙", "重叠"),
        ["negativeTags"] = Tags("点菜", "厌甲", "厌乙", "重叠"),
        ["beverageTags"] = Tags("点酒", "喜酒"),
        ["beverageNegativeTags"] = Tags("点酒", "厌酒"),
    },
};
var food = Candidate(true, true, "点菜", "喜甲", "喜甲", "重叠", "厌甲");
var beverage = Candidate(false, true, "点酒", "喜酒", "厌酒");
var score = NativeEvaluation.EvaluateCandidatePair(food, beverage, demand);
Equal(2, score.BaseDemandScore, "双点单各一分");
Equal(3, score.ExtraPreferenceScore, "点单去重、集合去重、喜好优先");
Equal(2, score.NegativeCount, "料理和酒水厌恶独立");
Equal(3, score.RawScore, "未保底原始和");
Equal(3, score.EvaluationScore, "最终基础档位");
Equal(score, NativeEvaluation.Combine(NativeEvaluation.EvaluateCandidatePair(food, null, demand),
    NativeEvaluation.EvaluateCandidatePair(null, beverage, demand)), "单侧预计算合并完全相同");
foreach (var foodRequired in new[] { false, true })
foreach (var beverageRequired in new[] { false, true })
{
    var low = NativeEvaluation.EvaluateCandidatePair(Candidate(true, foodRequired, "厌甲", "厌乙"), Candidate(false, beverageRequired, "厌酒"), demand);
    Equal(foodRequired && beverageRequired ? 2 : 0, low.EvaluationScore, "厌恶下点单保底");
    var high = NativeEvaluation.EvaluateCandidatePair(Candidate(true, foodRequired, "喜甲", "喜乙", "重叠"), Candidate(false, beverageRequired, "喜酒"), demand);
    Equal(foodRequired && beverageRequired ? 4 : foodRequired || beverageRequired ? 3 : 1, high.EvaluationScore, "点单缺失时最高档位");
}

// NormalOrder 只看精确 ID 与新增标签是否存在；不把多个喜好累计成 ExGood。
Equal(0, NativeEvaluation.EvaluateNormalOrder(false, true, true, Array.Empty<string>(), new[] { "喜甲" }, new[] { "喜甲" }), "错料理 ID");
Equal(0, NativeEvaluation.EvaluateNormalOrder(true, false, true, Array.Empty<string>(), new[] { "喜甲" }, new[] { "喜甲" }), "错酒水 ID");
Equal(2, NativeEvaluation.EvaluateNormalOrder(true, true, false, Array.Empty<string>(), new[] { "喜甲" }, new[] { "喜甲" }), "Modifier null");
Equal(2, NativeEvaluation.EvaluateNormalOrder(true, true, true, new[] { "喜甲" }, new[] { "喜甲" }, new[] { "喜甲" }), "原配方标签不算新增");
Equal(3, NativeEvaluation.EvaluateNormalOrder(true, true, true, Array.Empty<string>(), new[] { "煮锅", "喜甲", "喜乙" }, new[] { "煮锅", "喜甲", "喜乙" }), "多标签最高 Good");
Equal(3, NativeEvaluation.EvaluateNormalOrder(true, true, true, Array.Empty<string>(), new[] { "煮锅" }, new[] { "煮锅" }), "零加料非 null Modifier 的厨具标签");
foreach (var (level, expected) in new[] { (0d, 5d), (1d, 5d), (2d, 2d), (4d, 2d), (5d, 3d), (7d, 3d), (8d, 4d), (10d, 4d) })
    Equal(expected, YuyukoEvaluation.StoryScore(level), "幽幽子剧情等级边界（Null 不是高评价）");

// 非线性映射确保实现确实查表，不能以等级和或价格恰好替代。
var map = new JsonObject { ["1"] = 3, ["2"] = 9, ["5"] = 25 };
Equal(true, KoishiEvaluation.TryReadFeedScore(map, JsonValue.Create(2), JsonValue.Create(5), out var feed), "完整等级命中");
Equal(34d, feed, "真实表值相加");
Equal(false, KoishiEvaluation.TryReadFeedScore(map, JsonValue.Create(3), JsonValue.Create(5), out _), "缺等级不得推测");
foreach (var invalid in new[] { "{}", "{\"01\":2}", "{\"-1\":2}", "{\"1\":-1}", "{\"1\":1.5}", "{\"1\":100001}", "{\"1\":\"2\"}" })
    Equal(false, KoishiEvaluation.HasDamageTable(JsonNode.Parse(invalid)), "非法映射关闭许可");
var context = new JsonObject { ["levelToDamage"] = JsonNode.Parse(map.ToJsonString()), ["remainingBudget"] = 500 };
var first = KoishiEvaluation.EvaluatePair(food, beverage, context);
food["matchedNegativeTags"] = Tags("厌恶"); food["matchedPositiveTags"] = Tags();
Equal(first.FeedScore, KoishiEvaluation.EvaluatePair(food, beverage, context).FeedScore, "破防喜恶不改变投食");
food["recipe"]!["price"] = 999;
Equal(first.FeedScore, KoishiEvaluation.EvaluatePair(food, beverage, context).FeedScore, "破防价格只影响预算不改变投食");
Equal(false, KoishiEvaluation.EvaluatePair(food, beverage, new JsonObject()).Known, "无表即未知");
var shield = new JsonObject { ["koishiFoodPreferenceTags"] = Tags("甲", "乙", "丙"), ["koishiFoodHateTags"] = Tags("厌"), ["koishiBeveragePreferenceTags"] = Tags("酒甲", "酒乙") };
Equal(true, KoishiEvaluation.IsShieldPair(Candidate(true, false, "甲", "乙"), Candidate(false, false, "酒甲", "酒乙"), shield), "净喜好达到 N-1");
Equal(false, KoishiEvaluation.IsShieldPair(Candidate(true, true, "甲", "乙", "厌"), Candidate(false, true, "酒甲", "酒乙"), shield), "护盾厌恶相减");
Equal(false, KoishiEvaluation.IsShieldPair(Candidate(true, true, "甲", "乙", "丙"), Candidate(false, true, "酒甲"), shield), "护盾全部酒水标签");
for (var count = 0; count <= 5; count++)
    Equal(Math.Min(3, count), KoishiEvaluation.NormalPhaseOneScore(Candidate(true, true, Enumerable.Range(0, count).Select(x => $"喜{x}").ToArray()), Candidate(false, true)), "第一阶段独立改判阈值");
Equal(2, KoishiEvaluation.NormalPhaseOneScore(Candidate(true, true, "流行喜爱", "甲"), Candidate(false, true, "乙")), "第一阶段排除料理流行喜爱");

// 通过公开选择器验证真实路由边界，不反射调用仅服务三阶段的私有求解器。这里的目录、
// 库存及完整流行能力均为明确合成值，不连接游戏；排除数据缺失后，二阶段仍因无法证明
// 原生后置升档而拒绝提交，不能把此测试误写成“配方缺失时返回空目标”就算通过。
var phaseTwoInput = new JsonObject
{
    ["order"] = new JsonObject { ["foodId"] = 11, ["beverageId"] = 21, ["guestId"] = 31,
        ["specialBusinessRole"] = "wacky-target-order" },
    ["specialBusiness"] = new JsonObject { ["active"] = true, ["challengeTypeAvailable"] = true,
        ["challengeType"] = SpecialBusinessRules.WackyChallenge, ["phase"] = "Phase 2",
        ["foodTargetTags"] = Tags("鲜"), ["targetTagTimeProgress"] = 1 },
    ["data"] = new JsonObject
    {
        ["source"] = "runtime",
        ["ingredients"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = "合成豆腐", ["tags"] = Tags("鲜") }),
        ["recipes"] = new JsonArray(new JsonObject { ["id"] = 11, ["recipeId"] = 101, ["name"] = "合成鲜菜",
            ["ingredients"] = Tags("合成豆腐"), ["positiveTags"] = Tags("鲜"), ["negativeTags"] = Tags(),
            ["cooker"] = "煮锅", ["price"] = 20, ["level"] = 1 }),
        ["beverages"] = new JsonArray(new JsonObject { ["id"] = 21, ["name"] = "合成果饮", ["tags"] = Tags("水果"),
            ["price"] = 10, ["level"] = 1 }),
        ["normalCustomers"] = new JsonArray(new JsonObject { ["id"] = 31, ["name"] = "合成普客",
            ["positiveTags"] = Tags("鲜"), ["beverageTags"] = Tags("水果") }),
        ["rareCustomers"] = new JsonArray(), ["rareCustomerProfiles"] = new JsonArray(), ["tagPriorityRules"] = new JsonArray(),
    },
    ["runtime"] = new JsonObject
    {
        ["availableRecipeIds"] = new JsonArray(11), ["availableIngredientIds"] = new JsonArray(1),
        ["availableBeverageIds"] = new JsonArray(21), ["ownedIngredientQty"] = new JsonObject { ["1"] = 99 },
        ["ownedBeverageQty"] = new JsonObject { ["21"] = 99 }, ["placedCookerTypeIds"] = new JsonArray(1),
        ["placedCookerSnapshotComplete"] = true, ["placedCookerControllerCount"] = 1,
        ["placedCookerEmptyControllerCount"] = 0, ["placedCookerLockedControllerCount"] = 0,
        ["placedCookerReadFailureCount"] = 0, ["popularityTagsAvailable"] = true,
        ["popularFoodTags"] = Tags(), ["popularHateFoodTags"] = Tags(),
        ["popularBeverageTags"] = Tags(), ["popularHateBeverageTags"] = Tags(),
    },
    ["preferences"] = new JsonObject { ["filterMissingCookers"] = true },
};
var phaseTwoBefore = phaseTwoInput.ToJsonString();
var blocked = NormalTargetSelector.Select(phaseTwoInput);
Equal(true, blocked["target"] == null, "阶段二普客不以加料数伪造 ExGood");
Equal(true, blocked["message"]!.GetValue<string>().Contains("后置效果"), "阶段二阻断给出真实未知边界");
Equal(phaseTwoBefore, phaseTwoInput.ToJsonString(), "公开普客选择器不修改合成输入");
// 实时倒计时检查仍先于阶段二固定阻断，优化不能用缓存或私有路径隐藏当前等待刷新原因。
phaseTwoInput["specialBusiness"]!["targetTagTimeProgress"] = 0.1;
var countdownBlocked = NormalTargetSelector.Select(phaseTwoInput);
Equal(true, countdownBlocked["target"] == null, "阶段二临近目标刷新仍不授予执行目标");
Equal(true, countdownBlocked["message"]!.GetValue<string>().Contains("倒计时"), "实时倒计时阻断保持原优先级");
// 酒水候选不必预先带厌恶命中数组；解释和无厌恶安全门都必须从完整顾客字段得到相同结果。
var likedFood = Candidate(true, true, "点菜", "喜甲", "喜乙", "重叠");
var hatedDrink = Candidate(false, true, "点酒", "厌酒");
var hatedPair = YuyukoEvaluation.PositiveSpellPair(likedFood, hatedDrink, demand);
Equal(4, hatedPair["evaluationScore"]!.GetValue<int>(), "有酒水厌恶仍可能原生 ExGood");
Equal("厌酒", hatedPair["negativeTags"]![0]!.GetValue<string>(), "酒水厌恶解释不遗漏");
Equal(false, hatedPair["canTriggerPositiveSpell"]!.GetValue<bool>(), "项目无厌恶安全策略仍单独生效");
// 特殊画像适配不可在重建时丢掉酒水厌恶；旧输入字段缺失的 JSON 形状保持不变。
var oldProfile = NormalTargetSelector.Customer(19, "测试画像", new[] { "鲜" }, new[] { "肉" }, new[] { "低酒精" }, false);
var oldCatalog = new JsonObject { ["rareCustomerProfiles"] = new JsonArray(JsonNode.Parse(oldProfile.ToJsonString())) };
Equal(oldProfile.ToJsonString(), NormalTargetSelector.ExactCustomer(oldCatalog, 19)!.ToJsonString(), "旧精确画像完整JSON不变");
var fullProfile = JsonNode.Parse(oldProfile.ToJsonString())!.AsObject(); fullProfile["beverageNegativeTags"] = Tags("流行喜爱");
var fullCatalog = new JsonObject { ["rareCustomerProfiles"] = new JsonArray(JsonNode.Parse(fullProfile.ToJsonString())), ["rareCustomers"] = new JsonArray(JsonNode.Parse(fullProfile.ToJsonString())), ["normalCustomers"] = new JsonArray() };
var exactProfile = NormalTargetSelector.ExactCustomer(fullCatalog, 19)!;
Equal("流行喜爱", exactProfile["beverageNegativeTags"]![0]!.GetValue<string>(), "真实精确画像字段保留");
exactProfile["beverageNegativeTags"]![0] = "污染";
Equal("流行喜爱", fullCatalog["rareCustomerProfiles"]![0]!["beverageNegativeTags"]![0]!.GetValue<string>(), "精确画像输出不共享输入");
Equal("流行喜爱", NormalTargetSelector.ExactCustomer(fullCatalog, 19)!["beverageNegativeTags"]![0]!.GetValue<string>(), "精确画像输出不共享后续结果");
var synthetic = typeof(NormalTargetSelector).GetMethod("SyntheticCustomer", BindingFlags.NonPublic | BindingFlags.Static)!;
var sourceOrder = new JsonObject { ["guestId"] = 19, ["specialBusinessRole"] = "yuyuko-boss-order" };
JsonObject Synthetic(JsonObject data, bool preferRare) => (JsonObject)synthetic.Invoke(null, new object?[] { sourceOrder, data, preferRare, null })!;
var oldSyntheticCatalog = new JsonObject { ["rareCustomers"] = new JsonArray(JsonNode.Parse(oldProfile.ToJsonString())), ["normalCustomers"] = new JsonArray() };
Equal(false, Synthetic(oldSyntheticCatalog, false).ContainsKey("beverageNegativeTags"), "旧合成画像不新增字段");
Equal(oldProfile.ToJsonString(), Synthetic(oldSyntheticCatalog, true).ToJsonString(), "旧直接稀客画像完整JSON不变");
foreach (var preferRare in new[] { false, true })
{
    var projected = Synthetic(fullCatalog, preferRare);
    Equal("流行喜爱", projected["beverageNegativeTags"]![0]!.GetValue<string>(), "合并和直接稀客均保留真实字段");
    projected["beverageNegativeTags"]![0] = "污染";
    Equal("流行喜爱", fullCatalog["rareCustomers"]![0]!["beverageNegativeTags"]![0]!.GetValue<string>(), "合成画像输出不共享输入");
    Equal("流行喜爱", Synthetic(fullCatalog, preferRare)["beverageNegativeTags"]![0]!.GetValue<string>(), "合成画像输出不共享后续结果");
}
assertions += RuntimeProjectionTests.Run();
assertions += RuntimePopularityTests.Run();
Console.WriteLine($"PASS: {assertions} native evaluation and runtime rule boundary assertions.");
