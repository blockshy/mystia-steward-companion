using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 普客多来源快照的纯托管归并。只持有当前经营的首次观察时间，不持有游戏对象或执行许可；
/// 调用方负责主线程读取与同步。测试可创建独立实例，不必向生产捕获表写入虚假订单。
/// </summary>
internal sealed class RuntimeNormalOrderProjection
{
    private readonly Dictionary<string, DateTime> _firstSeen = new(StringComparer.Ordinal);
    private long _generation = long.MinValue;

    /// <summary>
    /// 一次建组、每组一次汇总。字典只负责查找，显式顺序表保留首次出现顺序，供后续稳定排序使用。
    /// 经营换代立即清空旧观察；离开本批的键也立即淘汰，地址复用不能继承上一单时间。
    /// </summary>
    internal List<NormalBusinessOrder> Project(IEnumerable<NormalBusinessOrder> orders, long generation, DateTime now)
    {
        if (_generation != generation)
        {
            _firstSeen.Clear();
            _generation = generation;
        }
        if (orders is IReadOnlyList<NormalBusinessOrder> rows && rows.Count <= 1)
        {
            // 零行也要推进离场语义；随后同一地址再出现时，必须重新记录首次观察时间。
            if (rows.Count == 0)
            {
                _firstSeen.Clear();
                return new List<NormalBusinessOrder>();
            }

            // 该批确实只有一个来源，免建分组字典与键顺序表。先取旧时间，再淘汰其它键；
            // 多单退为一单时，幸存订单保留时间，已离开订单不能在复用地址后继承旧时间。
            var key = BuildOrderKey(rows[0]);
            var alreadySeen = _firstSeen.TryGetValue(key, out var firstSeen);
            if (!alreadySeen || _firstSeen.Count > 1)
            {
                _firstSeen.Clear();
                if (!alreadySeen) firstSeen = now;
                _firstSeen.Add(key, firstSeen);
            }
            // 单来源同样需要归一化无效身份、去重标签并独占输出列表，沿用完整归并规则。
            return new List<NormalBusinessOrder>(1) { Merge(rows, firstSeen) };
        }
        var groups = new Dictionary<string, List<NormalBusinessOrder>>(StringComparer.Ordinal);
        var keys = new List<string>();
        foreach (var order in orders)
        {
            var key = BuildOrderKey(order);
            if (!groups.TryGetValue(key, out var group))
            {
                group = new List<NormalBusinessOrder>(1);
                groups.Add(key, group);
                keys.Add(key);
            }
            group.Add(order);
        }
        // 枚举期间不修改字典；只为实际离场键建立临时列表，空场会清掉全部旧记录。
        List<string>? removed = null;
        foreach (var key in _firstSeen.Keys)
            if (!groups.ContainsKey(key)) (removed ??= new()).Add(key);
        if (removed != null) foreach (var key in removed) _firstSeen.Remove(key);

        var result = new List<NormalBusinessOrder>(keys.Count);
        foreach (var key in keys)
        {
            if (!_firstSeen.TryGetValue(key, out var firstSeen))
                _firstSeen.Add(key, firstSeen = now);
            result.Add(Merge(groups[key], firstSeen));
        }
        return result;
    }

    private static string BuildOrderKey(NormalBusinessOrder order)
    {
        var raw = !string.IsNullOrWhiteSpace(order.OrderKey)
            ? order.OrderKey : $"{order.DeskCode}|{order.FoodId}|{order.BeverageId}";
        return order.OrderLifecycleSequence > 0
            ? $"{raw}|lifecycle:{order.OrderLifecycleSequence}" : $"{raw}|unbound";
    }

    /// <summary>
    /// 金额取首个已知值，标志做逻辑或，标签按首次出现顺序去重。耐心和图片身份必须唯一；
    /// 正生命周期冲突撤销自动化。特殊角色按“可控且可自动化、可控、其他”稳定选择，
    /// 不使用桌号、名称或图片身份补造执行权限。
    /// </summary>
    internal static NormalBusinessOrder Merge(IEnumerable<NormalBusinessOrder> orders, DateTime? firstSeen = null)
    {
        NormalBusinessOrder? first = null, role = null;
        string? specificName = null, firstReason = null;
        var roleRank = -1;
        long lifecycle = -1;
        bool lifecycleConflict = false, patienceConflict = false, imageConflict = false;
        double? patience = null;
        string imageKind = "";
        int? imageId = null, guestId = null, fund = null, baseFund = null, maxFund = null, extraFund = null, remaining = null;
        bool freeCountConflict = false, reorderOverrideConflict = false, queuedFreeConflict = false;
        bool servedPoisonConflict = false, servedBeverageConflict = false;
        bool? willPay = null, freeOrder = null;
        var freeOrderConflict = false;
        bool food = false, beverage = false, ready = false, evaluated = false, controller = false, automate = false;
        var foodTags = new List<string>();
        var beverageTags = new List<string>();
        var sources = new List<string>();
        HashSet<string>? foodSet = null, beverageSet = null, sourceSet = null;
        foreach (var order in orders)
        {
            first ??= order;
            if (specificName == null && IsSpecificName(order.GuestName)) specificName = order.GuestName;
            if (!string.IsNullOrWhiteSpace(order.SpecialBusinessRole))
            {
                var rank = order.ControllerAvailable ? (order.CanAutomate ? 2 : 1) : 0;
                if (rank > roleRank) { role = order; roleRank = rank; }
            }
            if (order.OrderLifecycleSequence > 0)
            {
                if (lifecycle > 0 && lifecycle != order.OrderLifecycleSequence) lifecycleConflict = true;
                else lifecycle = order.OrderLifecycleSequence;
            }
            if (order.PatienceRemainingRatio is { } value)
            {
                // Nullable<double>.Distinct 使用 Equals；NaN 必须保留同样的相等语义。
                if (patience.HasValue && !patience.Value.Equals(value)) patienceConflict = true;
                else patience = value;
            }
            if (order.GuestImageKind is "normal-group" or "rare-guest" && order.GuestImageId >= 0)
            {
                if (imageId.HasValue && (imageKind != order.GuestImageKind || imageId != order.GuestImageId)) imageConflict = true;
                else { imageKind = order.GuestImageKind; imageId = order.GuestImageId; }
            }
            guestId ??= order.GuestId;
            // 只合并来源已核实的原生订单。同桌同菜的无键展示行不能给另一份订单提供免单凭据，
            // 同一份订单的来源若明确矛盾，则保留未知，等待下一份一致快照。
            if (!string.IsNullOrWhiteSpace(order.OrderKey) && order.IsFreeOrder is bool observedFree)
            {
                if (order.OrderKey != first.OrderKey || freeOrder.HasValue && freeOrder != observedFree) freeOrderConflict = true;
                else freeOrder = observedFree;
            }
            fund ??= order.Fund;
            baseFund ??= order.BaseFundCarry;
            maxFund ??= order.MaxFundCarry;
            extraFund ??= order.ExtraFundByBuff;
            willPay ??= order.WillPayMoney;
            remaining ??= order.RemainingOrderCount;
            // 实时续单状态需同批观测一致；明确失败的 null 不能被较早的“没有覆盖”所掩盖。
            freeCountConflict |= order.FreeOrderCount != first.FreeOrderCount;
            reorderOverrideConflict |= order.HasReorderOverride != first.HasReorderOverride;
            queuedFreeConflict |= order.NextQueuedFreeOrder != first.NextQueuedFreeOrder;
            servedPoisonConflict |= order.ServedFoodHasReorderPoison != first.ServedFoodHasReorderPoison;
            servedBeverageConflict |= order.ServedBeverageId != first.ServedBeverageId;
            food |= order.HasServedFood;
            beverage |= order.HasServedBeverage;
            ready |= order.ReadyToEvaluate;
            evaluated |= order.HasEvaluated;
            controller |= order.ControllerAvailable;
            automate |= order.CanAutomate;
            if (firstReason == null && !string.IsNullOrWhiteSpace(order.ActionBlockReason)) firstReason = order.ActionBlockReason;
            foreach (var tag in order.FoodPreferenceTags) AddUnique(foodTags, ref foodSet, tag);
            foreach (var tag in order.BeveragePreferenceTags) AddUnique(beverageTags, ref beverageSet, tag);
            if (!string.IsNullOrWhiteSpace(order.Source)) AddUnique(sources, ref sourceSet, order.Source);
        }
        if (first == null) throw new InvalidOperationException("不能合并空订单分组。");
        if (lifecycleConflict) lifecycle = -1;
        return new NormalBusinessOrder
        {
            TraceId = first.TraceId,
            OrderKey = first.OrderKey,
            OrderLifecycleSequence = lifecycle,
            DeskCode = first.DeskCode,
            GuestId = guestId,
            RuntimeGuestId = role?.RuntimeGuestId,
            GuestImageKind = imageConflict ? "" : imageKind,
            GuestImageId = imageConflict ? null : imageId,
            GuestName = specificName ?? first.GuestName,
            SpecialBusinessRole = role?.SpecialBusinessRole ?? "",
            SpecialBusinessRoleLabel = role?.SpecialBusinessRoleLabel ?? "",
            FoodPreferenceTags = foodTags,
            BeveragePreferenceTags = beverageTags,
            IsFreeOrder = lifecycleConflict || freeOrderConflict ? null : freeOrder,
            Fund = fund,
            BaseFundCarry = baseFund,
            MaxFundCarry = maxFund,
            ExtraFundByBuff = extraFund,
            WillPayMoney = willPay,
            RemainingOrderCount = remaining,
            FreeOrderCount = freeCountConflict ? null : first.FreeOrderCount,
            HasReorderOverride = reorderOverrideConflict ? null : first.HasReorderOverride,
            NextQueuedFreeOrder = queuedFreeConflict ? null : first.NextQueuedFreeOrder,
            ServedFoodHasReorderPoison = servedPoisonConflict ? null : first.ServedFoodHasReorderPoison,
            ServedBeverageId = servedBeverageConflict ? null : first.ServedBeverageId,
            FoodId = first.FoodId,
            FoodName = first.FoodName,
            BeverageId = first.BeverageId,
            BeverageName = first.BeverageName,
            HasServedFood = food,
            HasServedBeverage = beverage,
            ReadyToEvaluate = ready,
            HasEvaluated = evaluated,
            PatienceRemainingRatio = lifecycle > 0 && !patienceConflict ? patience : null,
            ControllerAvailable = controller,
            CanAutomate = lifecycle > 0 && automate,
            ActionBlockReason = lifecycle <= 0 ? "订单活动生命周期身份缺失或冲突，暂不执行自动化。"
                : automate ? "" : firstReason ?? "订单仍在 HUD 中，但未读取到可执行客人控制器。",
            FirstSeenAtUtc = firstSeen ?? first.FirstSeenAtUtc,
            Source = sources.Count == 1 ? sources[0] : string.Join("/", sources),
        };
    }

    /// <summary>
    /// 首笔普客一般只有少量偏好标签和一个来源。长度很小时直接按字符串的序数相等性查找；
    /// 长列表只创建一次辅助集合，避免大量来源归并退化为平方级比较。输出始终按首次出现顺序独立保存。
    /// </summary>
    private static void AddUnique(List<string> ordered, ref HashSet<string>? seen, string value)
    {
        if (seen == null && ordered.Count >= 8) seen = new HashSet<string>(ordered, StringComparer.Ordinal);
        if (seen != null ? seen.Add(value) : !ordered.Contains(value)) ordered.Add(value);
    }

    private static bool IsSpecificName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var name = value.Trim();
        return name != "普客" && name != "普通客"
            && !name.Equals("Normal guest", StringComparison.OrdinalIgnoreCase)
            && !name.Equals("NormalGuest", StringComparison.OrdinalIgnoreCase);
    }
}
