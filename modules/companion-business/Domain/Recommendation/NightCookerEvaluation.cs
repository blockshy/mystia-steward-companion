using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Support;
using static MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.Business.Domain.Recommendation;

/// <summary>
/// 一份做法至多有普通评价、雀之歌评价两种结果。先按型号分组；每次配酒只比较这两个分值，
/// 不扩展“菜×酒×实物锅”矩阵。型号列表包含已摆放的忙锅，实际预约仍由调度器按现场空闲过滤。
/// </summary>
internal sealed class NightCookerEvaluation
{
    private sealed record Option(int Id, bool Sparrow, double? Time, double? Chance, double? Factor, int Capabilities, double FailureProbability);
    private readonly Option[] _options;
    // 每份做法只保存可实现的两种评价集合。发生“毒+酒”组合时才建第二份顺序，
    // 配酒只须选择哪份，不逐杯重排所有实物。
    private sealed record Group(Option? Best, int[] Ids, string OutputRisk);
    private sealed record RankedModels(Group All, Group Ordinary, Group Sparrow);
    private RankedModels _ranked = null!;
    private RankedModels? _withoutReorder;
    internal bool Poisoned { get; }
    private readonly double _exitPenalty;
    private readonly double _timeWeight, _reorderWeight;
    private (double Min, double Max)? _rankRange;
    private readonly bool _standard, _globalTune, _culture, _alcoholBuff;
    private readonly bool _countBuffBenefits, _countCookerBenefits;
    private readonly string _alcoholTag;
    private readonly int _foodFloor;
    private readonly bool _allowsEventFloor;
    private readonly bool _served, _stored, _servedMark, _servedCanRepeat;
    private readonly int? _servedModel;
    private readonly JsonObject _context;
    internal double? PreferredTime(bool milkFeasible) => (milkFeasible || !Poisoned ? _ranked : WithoutReorder()).All.Best?.Time;
    internal double? PreferredChance(bool milkFeasible) => !milkFeasible && Poisoned ? -_exitPenalty : _ranked.All.Best?.Chance;
    internal IEnumerable<double> ReachableTimes() => _options.Where(o => o.Time.HasValue).Select(o => o.Time!.Value);
    internal bool HasModels => _served || _stored || _options.Length != 0;

    internal NightCookerEvaluation(JsonObject context, JsonObject food, bool rare)
    {
        _context = context;
        _countBuffBenefits = !Bool(context["nightIgnoreBuffBenefits"]);
        _countCookerBenefits = !Bool(context["nightIgnoreCookerBenefits"]);
        _timeWeight = Num(context["nightCookTimeWeight"]);
        _reorderWeight = Num(context["nightReorderWeight"]);
        var active = Numbers(context["nightEffectIds"]).ToHashSet();
        var disabled = active.Contains(141);
        _standard = Bool(context["nightStandardEvaluation"]);
        // 原生 EvaluateUnderSparrowTune 对黑暗料理直接返回原分；全球事件和夜雀锅都遵循同一分支。
        _globalTune = rare && _standard && Num(food["recipe"]?["id"]) != -1 && (active.Contains(127) || active.Contains(163));
        var tags = Strings(food["activeTags"]).ToHashSet();
        _allowsEventFloor = _standard && tags.Count != 0;
        _foodFloor = _allowsEventFloor ? MatchedFloor(context["nightFoodFloors"], tags) : 0;
        _culture = _standard && active.Contains(24) && tags.Contains(Str(context["nightCultureTag"]));
        _alcoholBuff = _standard && active.Contains(62);
        _alcoholTag = Str(context["nightAlcoholTag"]);
        _served = Str(food["supplySource"]) == "served" || Bool(context["nightNormalFoodServed"]);
        _stored = Str(food["supplySource"]) == "stored";
        _servedModel = Integer(context["nightServedFoodCookerId"]) ? (int)Num(context["nightServedFoodCookerId"]) : null;
        _servedMark = !disabled && Num(food["recipe"]?["id"]) != -1 && Bool(context["nightServedFoodHasSparrowMark"]);
        _servedCanRepeat = !disabled && active.Contains(173) && (_servedModel == null || _servedModel >= 0 && NightCookingRules.Profile(context, _servedModel.Value).Behavior is "ByakurenCuttingBoard" or "unknown");
        var recipe = food["productionRecipe"] ?? food["recipe"];
        var type = Str(recipe?["cooker"]);
        var independent = Bool(context["nightIndependentChallengeScore"]);
        var black = Num(food["recipe"]?["id"]) == -1;
        Poisoned = (_countBuffBenefits || _countCookerBenefits)
            && (_served ? Bool(context["nightServedReorderPoison"]) : !_stored && !black && Bool(context["nightAddsReorderPoison"]));
        if (Poisoned && _countBuffBenefits)
        {
            // 未中毒的候选沿用原有“相对基础的增量”计分。当非牛奶明确令客人离桌，
            // 额外扣去本来可保留的基础机会，即使两口锅都无技能也能比较牛奶与非牛奶。
            _exitPenalty = Bool(context["nightForcedNextOrder"]) ? 1 :
                Bool(context["nightNoReorder"]) || Bool(context["nightReorderOverride"]) ? 0 : Math.Clamp(.6 * Num(context["nightOrderCycleRate"]), 0, 1);
        }
        var hasModifier = Arr(food["extraIngredients"]).Count != 0;
        var popular = tags.Contains("流行喜爱") || tags.Contains("流行·喜爱");
        var typeId = Cookers.ResolveCookerTypeId(type);
        var quick = Bool(context["nightQuickCooking"]);
        var eventFactor = TimingFactor(context, tags, typeId);
        var seconds = NullableNumber(recipe?["baseCookTime"]);
        var options = new List<Option>();
        foreach (var number in Numbers(context["nightCookerModels"]?[type]))
        {
            var id = (int)number;
            var profile = NightCookingRules.Profile(context, id);
            var song = !disabled && !independent && rare && !black && profile.Behavior == "SparrowSeries";
            if (!profile.CanAttempt(disabled, active.Contains(173)) || !_standard && song) continue;
            var types = Numbers(context["nightCookerProfiles"]?[Key(id)]?["types"]);
            var factor = _countCookerBenefits ? profile.TimeFactor(disabled, tags, hasModifier, popular) : 1;
            double? time = _stored || _served ? null : quick ? .01 :
                seconds > 0 && eventFactor.HasValue && factor.HasValue ? Math.Clamp(seconds.Value * eventFactor.Value * factor.Value, .01, 10000) : null;
            var bonus = _countCookerBenefits ? profile.ReorderBonus(disabled, hasModifier, popular) : 0;
            var chance = _stored || _served ? null : ReorderContribution(context, tags, types, bonus);
            var capabilities = types.Length == 0 ? (profile.Behavior == "HecatiaTrinityPotSteamerFryer" ? 3 : 1) : types.Length;
            // 以正确成品的评价给型号分档。明确要求黑暗料理时，随机替换成同编号仍需按真实成品检查任务和标签。
            options.Add(new(id, song, time, chance, factor, capabilities, disabled || black ? 0 : profile.FullQteFailureProbability));
        }
        _options = options.ToArray();
        // 固定原单只比较本做法的实物。稀客多菜配对在取得全窗口的时间尺度后统一重新排序。
        var times = ReachableTimes().ToArray();
        Rank(times.Length > 0 ? (times.Min(), times.Max()) : (0, 0));
    }

    /// <summary>按实际配方锅类及成品标签乘以原生耗时倍率。未解释的匹配谓词仅使当前组合的时间未知。</summary>
    private static double? TimingFactor(JsonObject context, HashSet<string> tags, int typeId)
    {
        if (context["nightTimeModifiers"] is not JsonArray modifiers || typeId < 1) return null;
        double factor = 1;
        foreach (var rule in Objects(modifiers))
        {
            var type = Num(rule["type"]); var tag = Str(rule["tag"]);
            if (type != 0 && type != typeId || tag.Length != 0 && !tags.Contains(tag)) continue;
            if (Bool(rule["conditional"])) return null;
            factor *= Num(rule["factor"], 1);
        }
        return factor;
    }

    /// <summary>原生 CheckOrderCount 以扣次前的剩余单数决定离桌。还能点单时，
    /// 排头额外订单自带免费属性（如冴月麟的免单）与 freeOrderCount 两个来源均可强制继续。
    /// 已发布却无法读取的逐桌字段使机会未知。历史数据没有这些字段时仍可显示已知锅具机制的贡献。</summary>
    internal static (bool NoBenefit, bool Unknown) ReorderGate(JsonObject? order)
    {
        if (order == null) return (false, true);
        var remaining = NullableNumber(order["remainingOrderCount"]);
        var free = NullableNumber(order["freeOrderCount"]);
        var queuedFree = order["nextQueuedFreeOrder"] is JsonValue queued && queued.TryGetValue<bool>(out var value)
            ? value : (bool?)null;
        // RemainOrderCount 的原生 getter 会把负数读成零。即便同时缺失另一个门槛，
        // 只要确定离桌或一定续单，厨具对本次续单的边际贡献就已确定为零。
        if (remaining <= 0 || free > 0 || queuedFree == true) return (true, false);
        var unknown = order.ContainsKey("hasReorderOverride") &&
            (order["hasReorderOverride"] is not JsonValue flag || !flag.TryGetValue<bool>(out var hasOverride) || hasOverride)
            || order.ContainsKey("freeOrderCount") && free == null
            || order.ContainsKey("nextQueuedFreeOrder") && queuedFree == null
            || order.ContainsKey("remainingOrderCount") && remaining == null;
        return (false, unknown);
    }

    /// <summary>原生排头免单或免费计数只在仍有下一单时强制继续。毒料理配非牛奶可以在此门槛以前令客人离桌。</summary>
    internal static bool ForcedNextOrder(JsonObject? order) => NullableNumber(order?["remainingOrderCount"]) > 0 &&
        (NullableNumber(order?["freeOrderCount"]) > 0 || Bool(order?["nextQueuedFreeOrder"]));

    /// <summary>只计算已知厨具与登记产生的机会增量。原生按上桌成品的来源锅全部支持类型匹配，
    /// 并在 0.6×场内倍率的基础上截断概率。客组回调、结账及接单资格会继续影响最终结果。</summary>
    private static double? ReorderContribution(JsonObject context, HashSet<string> tags, double[] types, double bonus)
    {
        if (context["nightReorderModifiers"] is not JsonArray modifiers || NullableNumber(context["nightOrderCycleRate"]) is not double rate) return null;
        if (rate == 0 || Bool(context["nightNoReorder"])) return 0;
        // 客组可以用自己的委托覆盖整段原生增量。即使锅的基础字段已知，也无法证明影响这桌。
        if (Bool(context["nightReorderOverride"])) return null;
        foreach (var rule in Objects(modifiers))
        {
            var type = Num(rule["type"]); var tag = Str(rule["tag"]);
            if (type != 0 && !types.Contains(type) || tag.Length != 0 && !tags.Contains(tag)) continue;
            if (Bool(rule["conditional"])) return null;
            bonus += Num(rule["bonus"]);
        }
        return Math.Clamp(.6 * rate + bonus, 0, 1) - Math.Clamp(.6 * rate, 0, 1);
    }

    /// <summary>先在能取得同一评价的集合中按权重选择实物；排序结果缓存到本做法，不为每杯候选酒重算。
    /// 续单用百分点绝对差，耗时沿用该请求的秒数归一化。等效时优先专用锅，避免多用锅无谓占槽。</summary>
    internal void Rank((double Min, double Max) range)
    {
        // 一口锅或关闭耗时项时，扩大候选窗口不会改变本做法的实物顺序。
        if (_rankRange is { } previous && (_options.Length < 2 || _timeWeight == 0 || previous == range)) return;
        _rankRange = range;
        _ranked = SortModels(range, _reorderWeight);
        _withoutReorder = null;
    }

    /// <summary>中毒不配牛奶、确定 ExBad 两种状态复用同一份“忽略续单”排序。
    /// 只有实际需要比较多口锅时才物化，常规营业和单锅不支付第二份排序的成本。</summary>
    private RankedModels WithoutReorder() => _withoutReorder ??= _reorderWeight != 0 && _options.Length > 1
        ? SortModels(_rankRange!.Value, 0) : _ranked;

    private RankedModels SortModels((double Min, double Max) range, double reorderWeight)
    {
        double Score(Option o) => (_timeWeight == 0 || o.Time == null || range.Min == range.Max ? 0 :
            RecommendationEngine.CookTimeScore(o.Time.Value, range, _timeWeight > 0, Math.Abs(_timeWeight)))
            + (o.Chance ?? 0) * reorderWeight;
        // 先尊重耗时和续单偏好；两台同分时选误产率较低的锅，减少重复用料。保留同档的核能备选供空闲槽预约。
        var all = _options.OrderByDescending(Score).ThenBy(o => o.FailureProbability).ThenBy(o => o.Factor ?? double.PositiveInfinity)
            .ThenBy(o => o.Capabilities).ThenBy(o => o.Id).ToArray();
        static Group GroupOf(IEnumerable<Option> values)
        {
            var entries = values.ToArray();
            var best = entries.FirstOrDefault();
            // 风险提示随同评价的候选集合缓存，不读取忙闲状态。若安全首选忙碌，调度仍可能选中风险不同的核能备选。
            var risk = "";
            if (best is { FailureProbability: > 0 })
                risk = $"首选核能厨具满分时有 {best.FailureProbability * 100:0.##}% 概率产出黑暗料理。";
            else if (entries.Any(o => o.FailureProbability > 0))
            {
                var risks = entries.Where(o => o.FailureProbability > 0).Select(o => o.FailureProbability * 100).ToArray();
                var min = risks.Min();
                var max = risks.Max();
                var percent = min == max ? $"{min:0.##}%" : $"{min:0.##}%～{max:0.##}%";
                risk = $"首选忙碌时可能改用核能厨具，核能备选满分时有 {percent} 概率产出黑暗料理。";
            }
            if (risk.Length != 0)
                risk += "预计评价按目标成品计算。开启自动收菜后会核对实物，误产入箱后按回退上限重做。";
            return new(best, entries.Select(o => o.Id).ToArray(), risk);
        }
        return new(GroupOf(all), GroupOf(all.Where(o => !o.Sparrow)), GroupOf(all.Where(o => o.Sparrow)));
    }

    /// <summary>评价保底在厨具改判后生效。两个来源达到相同档位时均可使用；只在显示或执行物化时复制编号。</summary>
    internal NightPrediction Predict(int baseScore, int tuneScore, bool mediumAlcohol, bool rare, int beverageFloor = 0, double? beverageId = null)
    {
        // 落桌酒身份缺读时不给中毒套餐一个未经证实的锅具收益。缺失只影响该项，
        // 仍可按现有评价、时间等确定条件选锅并完成能够确认的制作。
        if (_context.ContainsKey("nightNormalServedDrink")) beverageId = NullableNumber(_context["nightNormalServedDrink"]);
        var leaves = Poisoned && beverageId.HasValue && beverageId != 24;
        var uncertain = Poisoned && !beverageId.HasValue;
        NightPrediction ApplyPair(NightPrediction normal)
        {
            if (!leaves && !uncertain) return normal;
            var lowest = _standard && normal.Known && normal.Score == 0;
            return normal with { ReorderContribution = leaves || lowest ? 0 : null, ReorderExitPenalty = leaves && !lowest ? _exitPenalty : 0,
                Reason = leaves ? normal.Reason + "忧郁之毒未搭配牛奶，本单后客人会离桌。" : normal.Reason };
        }
        var groups = _ranked;
        var cap = rare ? 4 : 3;
        var floor = _culture || _alcoholBuff && mediumAlcohol ? cap :
            _allowsEventFloor ? Math.Clamp(Math.Max(_foodFloor, beverageFloor), 0, cap) : 0;
        // 关闭某个来源时不据其提高承诺档位，但原生强制改判仍然可能降低评价。
        // 夜雀与全场雀歌能独立提供同一项收益，任一已开启的有效来源都可以承认它。
        var conservativeTune = Math.Min(baseScore, tuneScore);
        var standard = Math.Max(floor, !_globalTune ? baseScore : _countBuffBenefits ? tuneScore : conservativeTune);
        var song = Math.Max(floor, _countCookerBenefits || _globalTune && _countBuffBenefits ? tuneScore : conservativeTune);
        if (_stored)
        {
            // 箱源并非新开锅。已证任务暗黑成品在普通经营有任务下限2；单杯酒能独立触发4档时才发布精确档位。
            return new(Math.Max(2, standard), System.Array.Empty<int>(),
                floor == 4 ? _alcoholBuff && mediumAlcohol ? "保温箱成品搭配中酒精酒水，触发猫醉步评价保底。" : "保温箱成品搭配当前酒水，触发评价保底。" : "使用保温箱中的现有成品。",
                Served: true, Known: floor == 4);
        }
        if (_served)
        {
            // 原生只对“这件成品”登记的源锅执行回调。-1 表示已证实无源锅，null 表示来源未知。
            // 未知来源同时兼有夜雀标志或记忆效果时按可证的下界选酒，避免显示未经证实的精确评分。
            var possibleSparrow = _servedMark && (_servedModel == null || _servedModel >= 0 && NightCookingRules.Profile(_context, _servedModel.Value).Behavior == "unknown");
            var actualSparrow = _servedMark && _servedModel.HasValue && NightCookingRules.Profile(_context, _servedModel.Value).Behavior == "SparrowSeries";
            var score = _servedCanRepeat ? floor : actualSparrow ? song : possibleSparrow ? Math.Min(song, standard) : standard;
            var known = floor == 4 || (!_servedCanRepeat && (!possibleSparrow || song == standard));
            var description = !_standard ? "按已上桌料理与当前挑战阶段选择酒水。"
                : _culture ? "已上桌料理带文化底蕴，触发文化之风评价保底。"
                : _alcoholBuff && mediumAlcohol ? "中酒精酒水触发猫醉步评价保底。"
                : floor > 0 ? $"上桌成品与酒水命中当前经营的 {floor} 档评价保底。"
                : actualSparrow || _globalTune ? "已上桌料理按雀之歌与实际菜酒标签评价。" : "按已上桌料理的实际标签选择酒水。";
            return ApplyPair(new(score, System.Array.Empty<int>(), description, Served: true, Known: known,
                ReorderContribution: _standard && known && score == 0 && _context["nightReorderModifiers"] != null ? 0 : null));
        }
        var best = groups.Ordinary.Best == null ? song : groups.Sparrow.Best == null ? standard : Math.Max(standard, song);
        // 原生 ExBadLeave 允许续单的特殊桌也传 0 作为加算量。仅普通经营下明确预测为
        // 最低档时忽略锅与登记的贡献；不能据此断言所有特殊客桌一定离开。
        var ignoresBonus = _standard && best == 0;
        if (leaves || uncertain || ignoresBonus) groups = WithoutReorder();
        var group = best == song && best == standard ? groups.All : best == song ? groups.Sparrow : groups.Ordinary;
        if (groups.Sparrow.Best == null) { best = standard; group = groups.Ordinary; }
        var reason = _culture ? "文化之风生效时，文化底蕴料理触发评价保底。"
            : _alcoholBuff && mediumAlcohol ? "猫醉步生效时，中酒精酒水触发评价保底。"
            : floor > 0 ? $"所选料理与酒水命中当前经营的 {floor} 档评价保底。"
            : _globalTune ? "当前状态按雀之歌规则，整单按客人喜恶评价。"
            : _standard && groups.Sparrow.Best != null && !_globalTune && best == song && (groups.Ordinary.Best == null || song > standard)
                ? "夜雀厨具须完美歌唱或处于热火朝天，整单按客人喜恶评价。" : "";
        reason += group.OutputRisk;
        return ApplyPair(new(best, group.Ids, reason, CookTime: group.Best?.Time, ReorderContribution: ignoresBonus && _context["nightReorderModifiers"] != null ? 0 : group.Best?.Chance));
    }

    /// <summary>只读已核实的最低档运算，空标签为原生通配；客人私有谓词不进入这份映射。</summary>
    internal static int MatchedFloor(JsonNode? rules, IEnumerable<string> tags)
    {
        if (rules is not JsonObject floors) return 0;
        var floor = (int)Num(floors[""]);
        foreach (var tag in tags) floor = Math.Max(floor, (int)Num(floors[tag]));
        return floor;
    }

    internal bool IsMediumAlcohol(JsonObject beverage) => _alcoholBuff && Strings(beverage["activeTags"]).Contains(_alcoholTag);

    /// <summary>雀之歌从零累计有效料理与酒水标签，命中喜好优先；原点单标签也参与喜恶计分。</summary>
    internal static int PreferenceScore(JsonObject candidate, JsonObject customer, bool food)
    {
        var likes = Strings(customer[food ? "positiveTags" : "beverageTags"]).ToHashSet(StringComparer.Ordinal);
        var hates = Strings(customer[food ? "negativeTags" : "beverageNegativeTags"]).ToHashSet(StringComparer.Ordinal);
        return Strings(candidate["activeTags"]).Distinct().Sum(tag => likes.Contains(tag) ? 1 : hates.Contains(tag) ? -1 : 0);
    }
}

/// <summary>同一配对的厨具阶段预测。字段仅在新的夜间快照可读时输出，历史回放保留原协议。</summary>
internal readonly record struct NightPrediction(int Score, int[] EligibleIds, string Reason, bool Served = false, bool Known = true, double? CookTime = null, double? ReorderContribution = null, double ReorderExitPenalty = 0)
{
    /// <summary>供展示标题及具体做法共用的首选型号。已送达或保温箱成品均没有待制作的锅。</summary>
    internal int? DisplayModelId => !Served && EligibleIds.Length > 0 ? EligibleIds[0] : null;

    internal void Write(JsonObject output, JsonObject context, bool publishScore)
    {
        if (!Served) output["eligibleCookerIds"] = Array(EligibleIds.Select(id => (double)id));
        // 展示取与首选名称相同的型号。授权预约仍使用完整合格集合，图标不能把合法备选限制为一台。
        if (DisplayModelId is int model) output["cookerModelId"] = model;
        if (EligibleIds.Length > 0 && context["nightCookerNames"]?[Key(EligibleIds[0])] is JsonNode name)
            output["cookerDisplayName"] = Clone(name);
        if (publishScore && Known) output["predictedEvaluation"] = Score;
        if (CookTime.HasValue) output["estimatedBaseCookSeconds"] = CookTime.Value;
        if (ReorderContribution.HasValue) output["reorderChanceContribution"] = ReorderContribution.Value;
        // 公共“已有方案重排”入口也保留失去的基础机会。玩家看到的加成只显示锅具和有效登记的贡献。
        if (ReorderExitPenalty > 0) output["reorderExitPenalty"] = ReorderExitPenalty;
        if (Reason.Length != 0) output["cookerEvaluationReason"] = Reason;
    }
}
