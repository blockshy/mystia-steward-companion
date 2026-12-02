using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 经营事实的纯托管复制边界。事件刷新从尚未应用配置覆盖的完整基线建立独立候选状态，
/// 只更新已经重新读取的域；不触达Unity、反射读取器或原生包装，不授予任何执行许可。
/// 显式列出模型字段，新增字段须同时更新复制及反射覆盖测试，避免静默沿用默认值。
/// </summary>
internal static class RuntimeRecommendationStateFacts
{
    internal static RecommendationState Clone(RecommendationState source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var result = new RecommendationState
        {
            // 全部集合在构造时已复制、冻结，增量基线可安全共享这个独立的纯值对象。
            NightCookingRules = source.NightCookingRules,
            StoredDarkCuisineCount = source.StoredDarkCuisineCount,
            BeverageUnlockReadReady = source.BeverageUnlockReadReady,
            PlacedCookerSnapshotComplete = source.PlacedCookerSnapshotComplete,
            PlacedCookerControllerCount = source.PlacedCookerControllerCount,
            PlacedCookerEmptyControllerCount = source.PlacedCookerEmptyControllerCount,
            PlacedCookerLockedControllerCount = source.PlacedCookerLockedControllerCount,
            PlacedCookerReadFailureCount = source.PlacedCookerReadFailureCount,
            PlacedCookerStatus = source.PlacedCookerStatus,
            PopularFoodTag = source.PopularFoodTag,
            PopularHateFoodTag = source.PopularHateFoodTag,
            PopularityTagsAvailable = source.PopularityTagsAvailable,
            // IReadOnlyList只约束读取接口，来源可能实际是List或数组，必须复制底层容器。
            PopularFoodTags = Array.AsReadOnly(source.PopularFoodTags.ToArray()),
            PopularHateFoodTags = Array.AsReadOnly(source.PopularHateFoodTags.ToArray()),
            PopularBeverageTags = Array.AsReadOnly(source.PopularBeverageTags.ToArray()),
            PopularHateBeverageTags = Array.AsReadOnly(source.PopularHateBeverageTags.ToArray()),
            FamousShopEnabled = source.FamousShopEnabled,
        };
        result.AvailableRecipeIds.UnionWith(source.AvailableRecipeIds);
        result.AvailableBeverageIds.UnionWith(source.AvailableBeverageIds);
        result.UnlockedBeverageIds.UnionWith(source.UnlockedBeverageIds);
        result.AvailableIngredientIds.UnionWith(source.AvailableIngredientIds);
        result.PlacedCookerTypeIds.UnionWith(source.PlacedCookerTypeIds);
        foreach (var pair in source.OwnedIngredientQty) result.OwnedIngredientQty.Add(pair.Key, pair.Value);
        foreach (var pair in source.OwnedBeverageQty) result.OwnedBeverageQty.Add(pair.Key, pair.Value);
        foreach (var cooker in source.PlacedCookers) result.PlacedCookers.Add(CloneCooker(cooker));
        return result;
    }

    /// <summary>
    /// 只替换库存数量及与之对应的可用编号，不改变配方解锁、图鉴、流行规则、厨具及其
    /// 完整性标记。-1沿用原生无限库存语义，0不进入数量字典或可用集合；既有过期项全部移除。
    /// 两个域先完整冻结和校验，错误输入不能使目标停在一半新、一半旧的状态，也允许输入
    /// 只读包装恰好引用目标旧字典而不因Clear丢失源数据。版本/线程许可仍由调用者票据确认。
    /// </summary>
    internal static void ApplyInventory(RecommendationState target, RuntimeInventoryFacts facts)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(facts);
        var ingredients = FreezeQuantities(facts.Ingredients);
        var beverages = FreezeQuantities(facts.Beverages);
        target.OwnedIngredientQty.Clear(); target.AvailableIngredientIds.Clear();
        target.OwnedBeverageQty.Clear(); target.AvailableBeverageIds.Clear();
        foreach (var pair in ingredients)
        { target.OwnedIngredientQty.Add(pair.Key, pair.Value); target.AvailableIngredientIds.Add(pair.Key); }
        foreach (var pair in beverages)
        { target.OwnedBeverageQty.Add(pair.Key, pair.Value); target.AvailableBeverageIds.Add(pair.Key); }
    }

    private static KeyValuePair<int, int>[] FreezeQuantities(IReadOnlyDictionary<int, int> quantities)
    {
        ArgumentNullException.ThrowIfNull(quantities);
        var result = new List<KeyValuePair<int, int>>(quantities.Count);
        foreach (var pair in quantities)
        {
            if (pair.Key < 0 || pair.Value < -1)
                throw new InvalidOperationException($"库存事实包含无效编号或数量：id={pair.Key}; quantity={pair.Value}。");
            if (pair.Value != 0) result.Add(pair);
        }
        return result.ToArray();
    }

    private static PlacedCookerInfo CloneCooker(PlacedCookerInfo source) => new()
    {
        ControllerIndex = source.ControllerIndex,
        GridPosition = new CookerGridPosition { X = source.GridPosition.X, Y = source.GridPosition.Y, Z = source.GridPosition.Z },
        ControllerIdentity = source.ControllerIdentity,
        TypeIds = new List<int>(source.TypeIds),
        TypeNames = new List<string>(source.TypeNames),
        Name = source.Name,
        CookerId = source.CookerId,
        NativeEffect = source.NativeEffect,
        DisplayName = source.DisplayName,
        Effect = source.Effect,
        MetadataStatus = source.MetadataStatus,
        ChallengeLocked = source.ChallengeLocked,
        CouldOpen = source.CouldOpen,
        AutomationAvailable = source.AutomationAvailable,
        AutomationAvailability = source.AutomationAvailability,
        UnavailableReason = source.UnavailableReason,
        AutomationAvailabilityDiagnostic = source.AutomationAvailabilityDiagnostic,
        Source = source.Source,
    };
}
