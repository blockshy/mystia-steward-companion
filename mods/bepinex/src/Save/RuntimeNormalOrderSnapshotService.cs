using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在主线程将普客订单捕获记录和可视订单投影为托管快照。
/// 生命周期捕获决定完整性及自动化身份，可视来源仅补充展示，不能据此证明全部活动订单已被读取。
/// </summary>
public sealed class RuntimeNormalOrderSnapshotService
{
    private const string OrderControllerTypeName = "Night.UI.HUD.Ordering.OrderController";
    private const string OrderingElementTypeName = "NightScene.UI.GuestManagementUtility.OrderingElement";
    private static readonly TimeSpan RuntimeCapturedOrderMaxAge = TimeSpan.FromHours(6);
    private static readonly object FirstSeenLock = new();
    private static readonly RuntimeNormalOrderProjection FirstSeenProjection = new();
    // 成员候选为固定协议元数据，不随订单创建数组；数组私有且只读使用，绝不保存游戏实例。
    private static readonly string[] FoodRequestMembers = { "foodRequest", "FoodRequest", "requestFoodId", "RequestFoodId", "RequestFoodID" };
    private static readonly string[] BeverageRequestMembers = { "beverageRequest", "BeverageRequest", "requestBevId", "RequestBevId", "requestBeverageId", "RequestBeverageId", "RequestBeverageID" };
    private static readonly string[] SellableIdMembers = { "Id", "ID", "id", "foodID", "FoodID" };
    private static readonly string[] GuestIdMembers = { "Id", "ID", "id", "CharacterID", "characterID" };
    private static readonly string[] TextMembers = { "Name", "name", "DisplayName", "displayName", "StringId", "stringId", "Text", "text", "Value", "value", "Title", "title" };

    private readonly IReadOnlyDictionary<int, Recipe> _recipesById;
    private readonly IReadOnlyDictionary<int, Beverage> _beveragesById;
    private readonly IReadOnlyDictionary<int, NormalCustomer> _normalCustomersById;
    private readonly IReadOnlyDictionary<int, string> _normalGuestImageNames;
    private readonly IReadOnlyDictionary<int, string> _rareGuestImageNames;
    private readonly Dictionary<string, double> _performanceMs = new(StringComparer.Ordinal);
    private readonly RuntimeSnapshotReadCache _readCache = new();
    // 仅属于本次主线程采集；不会由可见 HUD 列表或旧缓存推断完整性。
    private bool _runtimeOrdersReadComplete;

    public RuntimeNormalOrderSnapshotService(DataRepository repository)
    {
        // 仓库随目录刷新整体替换；索引只属于该仓库，不按可变目录 ID 全局缓存。
        _recipesById = repository.RecipesById;
        _beveragesById = repository.BeveragesById;
        _normalCustomersById = repository.NormalCustomersById;
        // 唯一身份索引在仓库构造时生成；采集服务周期性重建也只复用纯托管索引。
        _normalGuestImageNames = repository.NormalGuestImageNamesById;
        _rareGuestImageNames = repository.RareGuestImageNamesById;
    }

    public IReadOnlyDictionary<string, double> PerformanceMs => _performanceMs;

    /// <summary>
    /// 开始一次独立采集并清空帧内缓存；各来源失败单独记录，保留其他来源可用的展示数据。
    /// 返回值中的 OrdersReadComplete 与单项 CanAutomate 分别表达集合完整性和订单执行前提。
    /// </summary>
    public NormalBusinessContext Load()
    {
        _performanceMs.Clear();
        _readCache.Clear();
        _runtimeOrdersReadComplete = false;
        var errors = new List<string>();
        var source = new List<string>();
        var runtimeCapturedOrders = new List<NormalBusinessOrder>();

        try
        {
            runtimeCapturedOrders = Measure("runtimeCapture", () => ReadRuntimeCapturedOrders().ToList());
            source.Add($"RuntimeCapture={runtimeCapturedOrders.Count}");
            source.Add($"RuntimeCaptureStatus={NormalOrderRuntimeCapture.Status}");
        }
        catch (Exception ex)
        {
            // ToList 失败时本次捕获结果不会提交；同步丢弃部分成功键，避免后续可视
            // 来源被错误当成“已经保留”而跳过。其它读取失败仍由各来源独立报告。
            _readCache.Clear();
            _runtimeOrdersReadComplete = false;
            source.Add("RuntimeCapture=err");
            errors.Add($"RuntimeCapture: {ex.Message}");
        }
        var runtimeCaptureReady = NormalOrderRuntimeCapture.IsBusinessReady;
        _readCache.NormalCaptureIsAuthoritative = runtimeCaptureReady;
        _runtimeOrdersReadComplete &= runtimeCaptureReady;
        source.Add($"RuntimeCaptureReady={runtimeCaptureReady}");

        var visibleOrders = new List<NormalBusinessOrder>();

        try
        {
            var orderControllerOrders = Measure("orderController", () => ReadOrderControllerOrders().ToList());
            source.Add($"OrderController={orderControllerOrders.Count(order => order.Source == "OrderController")}");
            source.Add($"OrderControllerElement={orderControllerOrders.Count(order => order.Source == "OrderControllerElement")}");
            visibleOrders.AddRange(orderControllerOrders);
        }
        catch (Exception ex)
        {
            source.Add("OrderController=err");
            errors.Add($"order controller: {ex.Message}");
        }

        try
        {
            var hudOrders = Measure("hud", () => ReadHudOrders().ToList());
            source.Add($"HUD={hudOrders.Count}");
            visibleOrders.AddRange(hudOrders);
        }
        catch (Exception ex)
        {
            source.Add("HUD=err");
            errors.Add($"HUD: {ex.Message}");
        }

        // Hook 就绪后优先保留捕获记录；未匹配的可视项仍显示，但不会获得捕获路径的控制器权限。
        if (runtimeCaptureReady)
        {
            source.Add("normalOrderMode=authoritativeCapture");
            var capturedNativeKeys = runtimeCapturedOrders
                .Select(order => order.OrderKey)
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .ToHashSet(StringComparer.Ordinal);
            var unboundVisibleOrders = visibleOrders
                .Where(order => string.IsNullOrWhiteSpace(order.OrderKey)
                    || !capturedNativeKeys.Contains(order.OrderKey));
            return BuildContext(runtimeCapturedOrders.Concat(unboundVisibleOrders), source, errors);
        }

        source.Add("normalOrderMode=visibleFailClosed");
        errors.Add("普客订单生命周期 Hook 尚未完整就绪，当前仅显示 HUD 订单且禁止自动化。");
        return BuildContext(visibleOrders, source, errors);
    }

    /// <summary>按生命周期分组并稳定展示；来源数量或展示去重结果不参与提升完整性标志。</summary>
    private NormalBusinessContext BuildContext(IEnumerable<NormalBusinessOrder> orders, List<string> source, List<string> errors)
    {
        var deduplicated = Measure("deduplicate", () => ApplyFirstSeenOrder(orders)
                .OrderBy(order => order.FirstSeenAtUtc ?? DateTime.MaxValue)
                .ThenBy(order => order.DeskCode)
                .ThenBy(order => order.GuestName, StringComparer.Ordinal)
                .ToList());
        source.Add($"normalOrders={deduplicated.Count}");
        source.Add("normalOrderSort=firstSeen");

        return new NormalBusinessContext
        {
            OrdersReadComplete = _runtimeOrdersReadComplete,
            Orders = deduplicated,
            Source = string.Join("; ", source),
            Error = errors.Count == 0 ? null : string.Join("; ", errors),
        };
    }

    private T Measure<T>(string key, Func<T> action)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return action();
        }
        finally
        {
            _performanceMs[key] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
        }
    }

    /// <summary>
    /// 首次观察状态只由该主线程入口持有；纯托管投影按经营代次隔离，
    /// 测试使用自己的投影实例，不污染真实订单生命周期或首次观察表。
    /// </summary>
    private static IReadOnlyList<NormalBusinessOrder> ApplyFirstSeenOrder(IEnumerable<NormalBusinessOrder> orders)
    {
        lock (FirstSeenLock)
        {
            var projected = FirstSeenProjection.Project(orders, RuntimeNightBusinessLifecycle.Generation, DateTime.UtcNow);
            for (var index = 0; index < projected.Count; index++)
            {
                var order = projected[index];
                if (string.IsNullOrWhiteSpace(order.TraceId))
                    projected[index] = CopyWithFirstSeen(order, order.FirstSeenAtUtc!.Value);
            }
            return projected;
        }
    }

    // 保留独立合并入口，便于多来源耐心/身份回归直接验证生产语义。
    private static NormalBusinessOrder MergeOrderGroup(IEnumerable<NormalBusinessOrder> group)
        => RuntimeNormalOrderProjection.Merge(group);

    // 已有 TraceId 保持稳定；仅在缺失时使用带首次观察信息的托管投影生成关联标识。
    private static NormalBusinessOrder CopyWithFirstSeen(NormalBusinessOrder order, DateTime firstSeenAtUtc)
    {
        // Trace 只读取这些标识字段；不复制偏好列表和其他展示字段来构造临时 Trace 输入。
        var traceOrder = new NormalBusinessOrder
        {
            OrderKey = order.OrderKey,
            OrderLifecycleSequence = order.OrderLifecycleSequence,
            FirstSeenAtUtc = firstSeenAtUtc,
            DeskCode = order.DeskCode,
            GuestName = order.GuestName,
            FoodId = order.FoodId,
            FoodName = order.FoodName,
            BeverageId = order.BeverageId,
            BeverageName = order.BeverageName,
        };

        return new NormalBusinessOrder
        {
            TraceId = string.IsNullOrWhiteSpace(order.TraceId)
                ? RuntimeOrderTraceIdService.GetNormalTraceId(traceOrder)
                : order.TraceId,
            OrderKey = order.OrderKey,
            OrderLifecycleSequence = order.OrderLifecycleSequence,
            DeskCode = order.DeskCode,
            GuestId = order.GuestId,
            RuntimeGuestId = order.RuntimeGuestId,
            GuestImageKind = order.GuestImageKind,
            GuestImageId = order.GuestImageId,
            GuestName = order.GuestName,
            SpecialBusinessRole = order.SpecialBusinessRole,
            SpecialBusinessRoleLabel = order.SpecialBusinessRoleLabel,
            FoodPreferenceTags = order.FoodPreferenceTags.ToList(),
            BeveragePreferenceTags = order.BeveragePreferenceTags.ToList(),
            Fund = order.Fund,
            BaseFundCarry = order.BaseFundCarry,
            MaxFundCarry = order.MaxFundCarry,
            ExtraFundByBuff = order.ExtraFundByBuff,
            WillPayMoney = order.WillPayMoney,
            RemainingOrderCount = order.RemainingOrderCount,
            FoodId = order.FoodId,
            FoodName = order.FoodName,
            BeverageId = order.BeverageId,
            BeverageName = order.BeverageName,
            HasServedFood = order.HasServedFood,
            HasServedBeverage = order.HasServedBeverage,
            ReadyToEvaluate = order.ReadyToEvaluate,
            HasEvaluated = order.HasEvaluated,
            PatienceRemainingRatio = order.PatienceRemainingRatio,
            ControllerAvailable = order.ControllerAvailable,
            CanAutomate = order.CanAutomate,
            ActionBlockReason = order.ActionBlockReason,
            FirstSeenAtUtc = firstSeenAtUtc,
            Source = order.Source,
        };
    }

    /// <summary>读取控制器暴露的可视订单及元素；兼容性枚举结果不用于证明活动集合完整。</summary>
    private IEnumerable<NormalBusinessOrder> ReadOrderControllerOrders()
    {
        var orderControllerType = RuntimeReflectionUtility.FindType(OrderControllerTypeName);
        if (orderControllerType == null) yield break;

        foreach (var order in RuntimeReflectionUtility.EnumerateObjects(RuntimeReflectionUtility.InvokeStaticMethod(orderControllerType, "GetShowInUIOrders")))
        {
            var parsed = ReadVisibleNormalOrder(order, "OrderController");
            if (parsed != null) yield return parsed;
        }

        var controller = RuntimeReflectionUtility.GetSingletonInstance(orderControllerType)
            ?? RuntimeReflectionUtility.FindUnityObject(orderControllerType);
        if (controller == null) yield break;

        foreach (var element in RuntimeReflectionUtility.EnumerateObjects(RuntimeReflectionUtility.GetMemberValue(controller, "m_Orders")))
        {
            var order = RuntimeReflectionUtility.GetMemberValue(RuntimeReflectionUtility.NormalizeKeyValueValue(element), "ActiveOrder");
            var parsed = ReadVisibleNormalOrder(order, "OrderControllerElement");
            if (parsed != null) yield return parsed;
        }
    }

    private IEnumerable<NormalBusinessOrder> ReadHudOrders()
    {
        var orderingElementType = RuntimeReflectionUtility.FindType(OrderingElementTypeName);
        if (orderingElementType == null) yield break;

        foreach (var element in RuntimeReflectionUtility.FindUnityObjects(orderingElementType))
        {
            var order = RuntimeReflectionUtility.GetMemberValue(element, "ActiveOrder");
            var parsed = ReadVisibleNormalOrder(order, "HUD");
            if (parsed != null) yield return parsed;
        }
    }

    /// <summary>
    /// 三个可视来源均没有可执行控制器，先按精确原生指针复用本次已读 DTO。全量可视
    /// 来源仍照常枚举，未绑定、未知指针或读取失败的订单不会被当成已处理而丢弃。
    /// 带控制器和生命周期的捕获路径始终直接读取，不经过可视缓存提升执行权限。
    /// </summary>
    private NormalBusinessOrder? ReadVisibleNormalOrder(object? order, string source)
    {
        RuntimeReflectionUtility.TryReadNativeObjectPointer(order, out var pointer);
        return _readCache.ReadVisibleNormal(pointer, source, () => ReadNormalOrder(order, null, source));
    }

    /// <summary>
    /// 读取保留时限内的捕获项，并要求解析后的活动生命周期仍与捕获序号一致。
    /// 任一项解析失败会降级整批完整性，但其他成功项仍可作为展示数据返回。
    /// </summary>
    private IEnumerable<NormalBusinessOrder> ReadRuntimeCapturedOrders()
    {
        // 完整枚举成功后此位才可提交；Load 捕获异常时会再次清除。
        _runtimeOrdersReadComplete = true;
        foreach (var captured in NormalOrderRuntimeCapture.Snapshot(RuntimeCapturedOrderMaxAge))
        {
            var parsed = ReadNormalOrder(
                captured.OrderObject,
                captured.ControllerObject,
                $"RuntimeCapture:{captured.CaptureSource}",
                captured.OrderLifecycleSequence);
            if (parsed == null)
            {
                _runtimeOrdersReadComplete = false;
                continue;
            }
            if (RuntimeReflectionUtility.TryReadNativeObjectPointer(captured.OrderObject, out var pointer))
            {
                _readCache.RememberCapturedNormal(pointer);
            }
            yield return parsed;
        }
    }

    /// <summary>
    /// 先确认普通订单形状并尝试解析活动生命周期；捕获来源必须匹配预期序号，可视来源缺少序号时仅保留展示。
    /// 控制器存在本身不足以允许自动化，还须通过特殊营业分类及活动生命周期检查。
    /// </summary>
    private NormalBusinessOrder? ReadNormalOrder(
        object? order,
        object? controller,
        string source,
        long expectedLifecycleSequence = -1)
    {
        RuntimeOrderTypeResolution resolution;
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.type"))
            resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved
            || resolution.Kind != RuntimeOrderKind.Normal
            || resolution.ReadableOrder == null)
        {
            return null;
        }

        var readableOrder = resolution.ReadableOrder;
        bool lifecycleAvailable;
        long orderLifecycleSequence;
        SpecialBusinessOrderClassification classification;
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.identity"))
        {
            lifecycleAvailable = TryReadActiveOrderLifecycle(readableOrder, controller, out orderLifecycleSequence);
            if (expectedLifecycleSequence > 0
                && (!lifecycleAvailable || orderLifecycleSequence != expectedLifecycleSequence)) return null;
            classification = SpecialBusinessOrderClassifier.Classify(readableOrder, controller, source);
        }
        object? requestFood, requestBeverage;
        int foodId, beverageId;
        Recipe? recipe;
        Beverage? beverage;
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.request"))
        {
            requestFood = SafeGet(readableOrder, "RequestFood") ?? SafeInvoke(readableOrder, "get_RequestFood");
            requestBeverage = SafeGet(readableOrder, "RequestBeverage") ?? SafeInvoke(readableOrder, "get_RequestBeverage");
            foodId = ReadSellableId(requestFood, ReadFirstMember(readableOrder, FoodRequestMembers));
            beverageId = ReadSellableId(requestBeverage, ReadFirstMember(readableOrder, BeverageRequestMembers));
            recipe = ResolveRecipeByFoodId(foodId);
            _beveragesById.TryGetValue(beverageId, out beverage);
        }
        object? guest, orderingGuest;
        int? guestId;
        RuntimeGuestImageIdentity guestImage;
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.guest"))
        {
            guest = SafeGet(readableOrder, "Guest") ?? SafeInvoke(readableOrder, "get_Guest");
            orderingGuest = SafeGet(controller, "OrderingGuest");
            guestId = ReadGuestId(guest) ?? ReadGuestId(orderingGuest);
            guestImage = RuntimeGuestImageIdentityReader.Resolve(guest, orderingGuest,
                _normalGuestImageNames, _rareGuestImageNames, RuntimeReflectionUtility.TryCastRuntimeObject,
                RuntimeReflectionUtility.GetMemberValue);
        }
        // 普通订单只描述点单形状，不能把同数字 ID 的稀客偏好误读为普客客群偏好。
        var normalCustomer = RuntimeGuestImageIdentityReader.ResolveNormalCustomer(guestImage, _normalCustomersById);
        var orderKey = BuildRuntimeOrderKey(readableOrder);
        var deskCode = RuntimeReflectionUtility.ToInt(SafeGet(readableOrder, "DeskCode"), -1);
        var guestName = (guestImage.Kind.Length > 0 ? guestImage.Name : null)
            ?? ReadTextLikeValue(guest)
            ?? ReadTextLikeValue(orderingGuest)
            ?? classification.RoleLabel
            ?? "";

        // 固定阶段名只计数值；关闭诊断时 scope 不读时钟，不为每个字段输出日志。
        using var stateScope = RuntimePerformanceDiagnostics.MeasureStage("capture.normal.state");
        // 六个财务字段共用本次调用的来源顺序；数组不进入字段或跨帧缓存。
        var financeSources = new[] { controller, orderingGuest, guest };
        return new NormalBusinessOrder
        {
            OrderKey = orderKey,
            OrderLifecycleSequence = lifecycleAvailable ? orderLifecycleSequence : -1,
            DeskCode = deskCode,
            GuestId = guestId,
            RuntimeGuestId = classification.RuntimeGuestId,
            GuestImageKind = guestImage.Kind,
            GuestImageId = guestImage.Id,
            GuestName = guestName,
            SpecialBusinessRole = classification.Role ?? "",
            SpecialBusinessRoleLabel = classification.RoleLabel ?? "",
            FoodPreferenceTags = normalCustomer?.PositiveTags.ToList() ?? new List<string>(),
            BeveragePreferenceTags = normalCustomer?.BeverageTags.ToList() ?? new List<string>(),
            Fund = ReadNullableIntMember("GetFund", financeSources),
            BaseFundCarry = ReadNullableIntMember("BaseFundCarry", financeSources),
            MaxFundCarry = ReadNullableIntMember("MaxFundCarry", financeSources),
            ExtraFundByBuff = ReadNullableIntMember("ExtraFundByBuff", financeSources),
            WillPayMoney = ReadNullableBoolMember("WillPayMoney", financeSources),
            RemainingOrderCount = ReadNullableIntMember("RemainOrderCount", financeSources),
            FoodId = foodId,
            FoodName = recipe?.Name ?? ReadTextLikeValue(requestFood) ?? "",
            BeverageId = beverageId,
            BeverageName = beverage?.Name ?? ReadTextLikeValue(requestBeverage) ?? "",
            HasServedFood = SafeGet(readableOrder, "ServFood") != null || SafeGet(readableOrder, "ServedFoodInAir") != null,
            HasServedBeverage = SafeGet(readableOrder, "ServBeverage") != null || SafeGet(readableOrder, "ServedBeverageInAir") != null,
            ReadyToEvaluate = RuntimeReflectionUtility.ToBool(SafeGet(readableOrder, "IsFullfilled")),
            HasEvaluated = RuntimeReflectionUtility.ToBool(SafeGet(controller, "HasEvaluated") ?? SafeInvoke(controller, "get_HasEvaluated")),
            PatienceRemainingRatio = lifecycleAvailable
                ? RuntimeOrderPatienceReader.Read(readableOrder, controller, RuntimeOrderKind.Normal, orderLifecycleSequence) : null,
            ControllerAvailable = controller != null,
            CanAutomate = controller != null && classification.AutomationAllowed && lifecycleAvailable,
            ActionBlockReason = !classification.AutomationAllowed
                ? classification.AutomationBlockReason
                : controller == null
                    ? "订单仍在 HUD 中，但未读取到可执行客人控制器。"
                    : lifecycleAvailable
                        ? ""
                        : "订单缺少活动生命周期身份，暂不执行自动化。",
            Source = source,
        };
    }

    // 不采用托管哈希伪装成原生键；地址不可读时保留空键，交由上层按未绑定项处理。
    private static string BuildRuntimeOrderKey(object order)
    {
        return RuntimeReflectionUtility.TryReadNativeObjectPointer(order, out var pointer)
            ? $"ptr:{pointer:x}"
            : "";
    }

    /// <summary>
    /// 用营业代次、订单指针和控制器指针获取活动序号，并复核查询期间营业代次未变化。
    /// 不创建新生命周期，也不凭指针非零认定订单仍然有效。
    /// </summary>
    private static bool TryReadActiveOrderLifecycle(
        object? order,
        object? controller,
        out long lifecycleSequence)
    {
        lifecycleSequence = 0;
        var lifecycleBefore = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleBefore.IsActive
            || lifecycleBefore.Generation <= 0
            || order == null
            || controller == null
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(order, out var orderPointer)
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(controller, out var controllerPointer)
            || !RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                lifecycleBefore.Generation,
                RuntimeOrderKind.Normal,
                orderPointer,
                controllerPointer,
                out lifecycleSequence))
        {
            lifecycleSequence = 0;
            return false;
        }

        var lifecycleAfter = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleAfter.IsActive || lifecycleAfter.Generation != lifecycleBefore.Generation)
        {
            lifecycleSequence = 0;
            return false;
        }

        return lifecycleSequence > 0;
    }

    private static int ReadSellableId(object? sellable, object? fallback)
    {
        foreach (var member in SellableIdMembers)
        {
            var value = SafeGet(sellable, member) ?? SafeInvoke(sellable, $"get_{member}");
            var parsed = RuntimeReflectionUtility.ToInt(value, int.MinValue);
            if (parsed != int.MinValue) return parsed;
        }

        return RuntimeReflectionUtility.ToInt(fallback, -1);
    }

    private static object? ReadFirstMember(object? value, params string[] members)
    {
        foreach (var member in members)
        {
            var result = SafeGet(value, member);
            if (result != null) return result;

            result = SafeInvoke(value, $"get_{member}");
            if (result != null) return result;
        }

        return null;
    }

    private static object? SafeGet(object? value, string member)
    {
        try
        {
            return RuntimeReflectionUtility.GetMemberValue(value, member);
        }
        catch
        {
            return null;
        }
    }

    private static string? ReadTextLikeValue(object? value)
    {
        if (value == null) return null;
        value = RuntimeReflectionUtility.NormalizeKeyValueValue(value);
        if (value == null) return null;

        foreach (var member in TextMembers)
        {
            var memberValue = SafeGet(value, member);
            var text = NormalizeText(memberValue);
            if (text != null) return text;
        }

        try
        {
            return NormalizeText(value);
        }
        catch
        {
            // 文本转换失败仅表示名称未知，不中断整张订单的其他字段采集。
        }

        return null;
    }

    private static object? SafeInvoke(object? value, string method)
    {
        try
        {
            return RuntimeReflectionUtility.InvokeMethod(value, method);
        }
        catch
        {
            return null;
        }
    }

    private static int? ReadNullableIntMember(string name, params object?[] instances)
    {
        foreach (var instance in instances)
        {
            var value = ToNullableInt(SafeGet(instance, name) ?? SafeInvoke(instance, $"get_{name}") ?? SafeInvoke(instance, name));
            if (value.HasValue) return value;
        }

        return null;
    }

    // 与宽松布尔读取不同，所有候选均不可读时保留 null，避免把未知付款状态显示为明确否定。
    private static bool? ReadNullableBoolMember(string name, params object?[] instances)
    {
        foreach (var instance in instances)
        {
            var value = SafeGet(instance, name) ?? SafeInvoke(instance, $"get_{name}") ?? SafeInvoke(instance, name);
            if (value == null) continue;
            if (value is bool boolValue) return boolValue;
            if (bool.TryParse(value.ToString(), out var parsed)) return parsed;
        }

        return null;
    }

    private static int? ToNullableInt(object? value)
    {
        if (value == null) return null;
        if (value is int intValue) return intValue;
        if (value is long longValue) return (int)longValue;
        if (value is short shortValue) return shortValue;
        return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }

    private Recipe? ResolveRecipeByFoodId(int foodId)
    {
        return _recipesById.TryGetValue(foodId, out var byId) ? byId : null;
    }

    private static int? ReadGuestId(object? guest)
    {
        foreach (var member in GuestIdMembers)
        {
            var value = SafeGet(guest, member);
            var parsed = RuntimeReflectionUtility.ToInt(value, int.MinValue);
            if (parsed != int.MinValue) return parsed;

            value = SafeInvoke(guest, $"get_{member}");
            parsed = RuntimeReflectionUtility.ToInt(value, int.MinValue);
            if (parsed != int.MinValue) return parsed;
        }

        return null;
    }

    // 拒绝默认类型名式文本，避免将包装器名称误当作顾客或商品的本地化名称。
    private static string? NormalizeText(object? value)
    {
        if (value == null) return null;

        string? text;
        try
        {
            text = value.ToString();
        }
        catch
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text)) return null;

        text = text.Trim();
        if (LooksLikeRuntimeTypeName(text, value.GetType())) return null;
        return text;
    }

    private static bool LooksLikeRuntimeTypeName(string text, Type valueType)
    {
        var typeName = valueType.Name;
        var fullName = valueType.FullName;
        if (!string.IsNullOrWhiteSpace(fullName) && text.StartsWith(fullName, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrWhiteSpace(typeName) && string.Equals(text, typeName, StringComparison.Ordinal)) return true;
        if (text.Contains("GameData.CoreLanguage.LanguageBase", StringComparison.Ordinal)) return true;
        if (string.Equals(text, "LanguageBase", StringComparison.Ordinal)) return true;
        if (text.StartsWith("Il2Cpp", StringComparison.Ordinal)) return true;
        return text.Contains('.') && text.IndexOf("GameData.", StringComparison.Ordinal) >= 0;
    }
}
