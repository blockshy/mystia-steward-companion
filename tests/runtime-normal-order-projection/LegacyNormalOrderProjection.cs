using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

// 2026-11-07 开工快照的独立归并参照：保留原 LINQ 路径，不调用新投影生成 expected。
// 仅纯托管展示 DTO；用于验证优化不改变未知值、冲突身份及稳定顺序语义。
internal static class LegacyNormalOrderProjection
{
    internal static NormalBusinessOrder MergeOrderGroup(IEnumerable<NormalBusinessOrder> group)
    {
        var orders = group.ToList();
        var first = orders.First();
        var guestName = orders
            .Select(order => order.GuestName)
            .FirstOrDefault(IsSpecificNormalGuestName) ?? first.GuestName;
        var specialBusinessRoleSource = ResolveSpecialBusinessRoleSource(orders);
        var lifecycleSequences = orders
            .Select(order => order.OrderLifecycleSequence)
            .Where(sequence => sequence > 0)
            .Distinct()
            .Take(2)
            .ToArray();
        var orderLifecycleSequence = lifecycleSequences.Length == 1 ? lifecycleSequences[0] : -1;
        var patienceValues = orders.Select(order => order.PatienceRemainingRatio).Where(value => value.HasValue).Distinct().Take(2).ToArray();
        var guestImage = RuntimeGuestImageIdentityReader.Merge(orders.Select(order =>
            new RuntimeGuestImageIdentity(order.GuestImageKind, order.GuestImageId, order.GuestName)));
        return new NormalBusinessOrder
        {
            TraceId = first.TraceId,
            OrderKey = first.OrderKey,
            OrderLifecycleSequence = orderLifecycleSequence,
            DeskCode = first.DeskCode,
            GuestId = orders
                .Select(order => order.GuestId)
                .FirstOrDefault(value => value.HasValue),
            RuntimeGuestId = specialBusinessRoleSource?.RuntimeGuestId,
            GuestImageKind = guestImage.Kind,
            GuestImageId = guestImage.Id,
            GuestName = guestName,
            SpecialBusinessRole = specialBusinessRoleSource?.SpecialBusinessRole ?? "",
            SpecialBusinessRoleLabel = specialBusinessRoleSource?.SpecialBusinessRoleLabel ?? "",
            FoodPreferenceTags = orders
                .SelectMany(order => order.FoodPreferenceTags)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            BeveragePreferenceTags = orders
                .SelectMany(order => order.BeveragePreferenceTags)
                .Distinct(StringComparer.Ordinal)
                .ToList(),
            Fund = orders.Select(order => order.Fund).FirstOrDefault(value => value.HasValue),
            BaseFundCarry = orders.Select(order => order.BaseFundCarry).FirstOrDefault(value => value.HasValue),
            MaxFundCarry = orders.Select(order => order.MaxFundCarry).FirstOrDefault(value => value.HasValue),
            ExtraFundByBuff = orders.Select(order => order.ExtraFundByBuff).FirstOrDefault(value => value.HasValue),
            WillPayMoney = orders.Select(order => order.WillPayMoney).FirstOrDefault(value => value.HasValue),
            RemainingOrderCount = orders.Select(order => order.RemainingOrderCount).FirstOrDefault(value => value.HasValue),
            FreeOrderCount = orders.All(order => order.FreeOrderCount == first.FreeOrderCount) ? first.FreeOrderCount : null,
            HasReorderOverride = orders.All(order => order.HasReorderOverride == first.HasReorderOverride) ? first.HasReorderOverride : null,
            NextQueuedFreeOrder = orders.All(order => order.NextQueuedFreeOrder == first.NextQueuedFreeOrder) ? first.NextQueuedFreeOrder : null,
            ServedFoodHasReorderPoison = orders.All(order => order.ServedFoodHasReorderPoison == first.ServedFoodHasReorderPoison) ? first.ServedFoodHasReorderPoison : null,
            ServedBeverageId = orders.All(order => order.ServedBeverageId == first.ServedBeverageId) ? first.ServedBeverageId : null,
            FoodId = first.FoodId,
            FoodName = first.FoodName,
            BeverageId = first.BeverageId,
            BeverageName = first.BeverageName,
            HasServedFood = orders.Any(order => order.HasServedFood),
            HasServedBeverage = orders.Any(order => order.HasServedBeverage),
            ReadyToEvaluate = orders.Any(order => order.ReadyToEvaluate),
            HasEvaluated = orders.Any(order => order.HasEvaluated),
            // 多来源同一精确生命周期仅接受唯一已读数值；冲突不取最小值，避免误触发低耐心策略。
            PatienceRemainingRatio = orderLifecycleSequence > 0 && patienceValues.Length == 1 ? patienceValues[0] : null,
            ControllerAvailable = orders.Any(order => order.ControllerAvailable),
            CanAutomate = orderLifecycleSequence > 0 && orders.Any(order => order.CanAutomate),
            ActionBlockReason = orderLifecycleSequence > 0
                ? ResolveActionBlockReason(orders)
                : "订单活动生命周期身份缺失或冲突，暂不执行自动化。",
            FirstSeenAtUtc = first.FirstSeenAtUtc,
            Source = string.Join("/", orders.Select(order => order.Source).Where(source => !string.IsNullOrWhiteSpace(source)).Distinct(StringComparer.Ordinal)),
        };
    }

    private static NormalBusinessOrder? ResolveSpecialBusinessRoleSource(IReadOnlyList<NormalBusinessOrder> orders)
    {
        return orders
            .Where(order => !string.IsNullOrWhiteSpace(order.SpecialBusinessRole))
            .OrderByDescending(order => order.ControllerAvailable && order.CanAutomate)
            .ThenByDescending(order => order.ControllerAvailable)
            .FirstOrDefault();
    }

    private static bool IsSpecificNormalGuestName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var text = value.Trim();
        return !string.Equals(text, "普客", StringComparison.Ordinal)
            && !string.Equals(text, "普通客", StringComparison.Ordinal)
            && !string.Equals(text, "Normal guest", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(text, "NormalGuest", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveActionBlockReason(IReadOnlyList<NormalBusinessOrder> orders)
    {
        if (orders.Any(order => order.CanAutomate)) return "";

        var reason = orders
            .Select(order => order.ActionBlockReason)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        return string.IsNullOrWhiteSpace(reason)
            ? "订单仍在 HUD 中，但未读取到可执行客人控制器。"
            : reason;
    }

}
