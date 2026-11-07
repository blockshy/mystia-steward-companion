using MystiaStewardCompanion.Save;

/// <summary>
/// 仅在显式合成媒体宿主中使用的库存夹具。复用生产读写回读规则与生产 HTTP 包装，
/// 无真实游戏类型、文件或原生调用；9902无限、9903有限、9904已达目标，身份固定可审计。
/// </summary>
internal static class SyntheticInventoryFixture
{
    /// <summary>实读旗标必须影响正式快照签名，否则客户端可能沿用旧的可写性。</summary>
    internal static void VerifySnapshotSignature()
    {
        var method = typeof(MystiaStewardCompanion.Ui.StewardOverlayController).GetMethod(
            "BuildLocalApiSnapshotContentSignature", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static)
            ?? throw new InvalidOperationException("Missing production snapshot signature.");
        string Signature(bool ready) => (string)method.Invoke(null, new object[]
        {
            new MystiaStewardCompanion.LocalApi.LocalApiSnapshot
            {
                RecommendationState = new MystiaStewardCompanion.LocalApi.RecommendationStateSnapshot
                {
                    InventoryReadReady = ready,
                    OwnedBeverageQty = new Dictionary<int, int> { [0] = 99 },
                },
            },
        })!;
        if (Signature(false) == Signature(true))
            throw new InvalidOperationException("库存来源改变未使正式snapshot签名失效。");
        // 直接调用生产完整快照签名；固定来源、错误、订单和调度DTO，分别只翻转一种客人的
        // 采集完整位。不能用稀客 ready 或 Source 改变替这两个独立字段提供偶然的覆盖。
        string OrderSignature(bool rare, bool complete) => (string)method.Invoke(null, new object[]
        {
            new MystiaStewardCompanion.LocalApi.LocalApiSnapshot
            {
                NightBusiness = new MystiaStewardCompanion.Core.NightBusinessContext
                {
                    OrdersReadComplete = rare && complete,
                    Source = "synthetic-unchanged",
                    Orders = new List<MystiaStewardCompanion.Core.NightBusinessOrder>
                    {
                        new() { TraceId = "R-0010", OrderLifecycleSequence = 3, GuestId = 4 },
                    },
                },
                NormalBusiness = new MystiaStewardCompanion.Core.NormalBusinessContext
                {
                    OrdersReadComplete = !rare && complete,
                    Source = "synthetic-unchanged",
                    Orders = new List<MystiaStewardCompanion.Core.NormalBusinessOrder>
                    {
                        new() { TraceId = "N-0011", OrderLifecycleSequence = 7, OrderKey = "ptr:11" },
                    },
                },
            },
        })!;
        foreach (var rare in new[] { true, false })
        {
            if (OrderSignature(rare, false) == OrderSignature(rare, true))
                throw new InvalidOperationException($"{(rare ? "稀客" : "普客")}订单完整性单独改变未使正式snapshot签名失效。");
            if (OrderSignature(rare, true) != OrderSignature(rare, true))
                throw new InvalidOperationException("相同订单完整性输入生成了不稳定快照签名。");
        }

        // 映射变化可能没有任何HUD进度变化，必须独立影响正式签名；反向插入的同值字典应等价。
        string RuleSignature(bool available, long revision, Dictionary<int, int> mapping) => (string)method.Invoke(null, new object[]
        {
            new MystiaStewardCompanion.LocalApi.LocalApiSnapshot
            {
                SpecialBusiness = new MystiaStewardCompanion.Core.SpecialBusinessContext
                {
                    WackyKoishiShieldBroken = true, WackyKoishiRulesAvailable = available,
                    WackyKoishiRuleRevision = revision, WackyKoishiLevelToDamage = mapping,
                },
            },
        })!;
        var rules = new Dictionary<int, int> { [1] = 3, [2] = 7 };
        var ruleSignature = RuleSignature(true, 4, rules);
        if (ruleSignature == RuleSignature(false, 4, rules)
            || ruleSignature == RuleSignature(true, 5, rules)
            || ruleSignature == RuleSignature(true, 4, new Dictionary<int, int> { [1] = 3, [2] = 8 }))
            throw new InvalidOperationException("恋原生计分规则变化没有使正式快照签名失效。");
        if (ruleSignature != RuleSignature(true, 4, new Dictionary<int, int> { [2] = 7, [1] = 3 }))
            throw new InvalidOperationException("相同计分规则的枚举顺序改变了正式快照签名。");

        // 同时覆盖采集态去重和发布快照去重，防止其中一层吞掉第二项食品或酒水规则变化。
        var stateMethod = typeof(MystiaStewardCompanion.Ui.StewardOverlayController).GetMethod(
            "BuildRecommendationStateSignature", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Static) ?? throw new InvalidOperationException("Missing runtime signature.");
        MystiaStewardCompanion.Core.RecommendationState PopularityState()
        {
            var state = new MystiaStewardCompanion.Core.RecommendationState { PopularityTagsAvailable = true };
            state.PopularFoodTags = new[] { "甜", "素" };
            state.PopularHateFoodTags = new[] { "肉" };
            state.PopularBeverageTags = new[] { "水果" };
            state.PopularHateBeverageTags = new[] { "高酒精" };
            return state;
        }
        string[] PopularitySignatures(MystiaStewardCompanion.Core.RecommendationState state) => new[] {
            (string)stateMethod.Invoke(null, new object[] { state })!,
            (string)method.Invoke(null, new object[] { new MystiaStewardCompanion.LocalApi.LocalApiSnapshot {
                RecommendationState = MystiaStewardCompanion.LocalApi.RecommendationStateSnapshot.From(state, true),
            } })!,
        };
        var originalPopularity = PopularitySignatures(PopularityState());
        foreach (var mutate in new Action<MystiaStewardCompanion.Core.RecommendationState>[] {
            state => state.PopularityTagsAvailable = false,
            state => state.PopularFoodTags = new[] { "甜" },
            state => state.PopularHateFoodTags = new[] { "肉", "咸" },
            state => state.PopularBeverageTags = new[] { "水果", "低酒精" },
            state => state.PopularHateBeverageTags = new[] { "高酒精", "苦" },
        }) {
            var state = PopularityState(); mutate(state);
            if (PopularitySignatures(state).Where((value, index) => value == originalPopularity[index]).Any())
                throw new InvalidOperationException("完整流行规则变化被运行态或快照签名吞掉。");
        }
        var reordered = PopularityState();
        reordered.PopularFoodTags = new[] { "素", "甜", "甜" };
        if (!PopularitySignatures(reordered).SequenceEqual(originalPopularity))
            throw new InvalidOperationException("相同流行标签集合的排列/重复造成无谓签名变化。");
        var boundaryA = new MystiaStewardCompanion.Core.RecommendationState {
            PopularityTagsAvailable = true, PopularFoodTags = new[] { "甜" },
        };
        var boundaryB = new MystiaStewardCompanion.Core.RecommendationState {
            PopularityTagsAvailable = true, PopularHateFoodTags = new[] { "甜" },
        };
        if (PopularitySignatures(boundaryA).Where((value, index) => value == PopularitySignatures(boundaryB)[index]).Any())
            throw new InvalidOperationException("同名标签跨喜恶集合移动未改变评分签名。");
    }

    internal static bool Contains(int id) => id is 9902 or 9903 or 9904;

    internal static RuntimeInventoryEditResult Set(string type, int id, int quantity, int? expectedQuantity = null)
    {
        if (!Contains(id)) throw new ArgumentOutOfRangeException(nameof(id));
        var current = id == 9902 ? -1 : id == 9904 ? 99 : 3;
        return RuntimeInventoryMutation.SetQuantity(type, id, quantity, () => current,
            delta => current += delta, expectedQuantity);
    }

    internal static RuntimeInventoryBulkEditResult SetAll(string type, IReadOnlyList<int> ids, int quantity)
    {
        var results = ids.Select(id => Set(type, id, quantity)).ToArray();
        return new RuntimeInventoryBulkEditResult
        {
            ItemType = type, RequestedQuantity = quantity, Total = results.Length,
            Changed = results.Count(result => result.Error == null && result.Changed),
            Unchanged = results.Count(result => result.Error == null && !result.Changed),
            Failed = results.Count(result => result.Error != null),
            Errors = results.Where(result => result.Error != null)
                .Select(result => $"#{result.ItemId}: {result.Error}").ToList(),
        };
    }
}
