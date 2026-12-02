using MystiaStewardCompanion.Core;
using System.Runtime.CompilerServices;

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
    // 镜像按实际目录实例分区；目录被替换后旧镜像随弱键释放，不跨目录沿用名称或偏好。
    private static readonly ConditionalWeakTable<DataRepository, RuntimeOrderFactMirror<NormalStaticFacts>> FactMirrors = new();
    private readonly RuntimeOrderFactMirror<NormalStaticFacts> _facts;
    /// <summary>只读取已有镜像计数，不创建服务、不接触游戏对象，供低频性能窗口聚合。</summary>
    internal static RuntimeOrderFactMirrorDiagnostics GetFactDiagnostics(DataRepository repository) =>
        FactMirrors.TryGetValue(repository, out var mirror) ? mirror.Diagnostics : default;
    private readonly HashSet<RuntimeOrderFactKey> _liveFactKeys = new();
    private long _factLease, _factGeneration, _factEpoch, _captureVersion;
    private bool _reconcileFacts, _factReadStarted, _loading;
    // 仅属于本次主线程采集；不会由可见 HUD 列表或旧缓存推断完整性。
    private bool _runtimeOrdersReadComplete;

    public RuntimeNormalOrderSnapshotService(DataRepository repository)
    {
        _facts = FactMirrors.GetValue(repository, static _ => new RuntimeOrderFactMirror<NormalStaticFacts>(64));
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
    public NormalBusinessContext Load(bool reconcileFacts = false)
    {
        // 同一实例同步重入会覆盖帧内租约字段，必须在修改采集状态前拒绝；即使原生getter
        // 吞掉异常，镜像租约失效也会使外层采集拒绝发布混合帧。不同实例由共享租约处理。
        if (_loading)
        {
            _facts.Invalidate();
            throw new InvalidOperationException("普客事实采集发生同步重入，已撤销本轮镜像。");
        }
        _loading = true;
        try { return LoadCore(reconcileFacts); }
        finally { _loading = false; }
    }

    private NormalBusinessContext LoadCore(bool reconcileFacts)
    {
        _performanceMs.Clear();
        _readCache.Clear();
        _liveFactKeys.Clear();
        _factReadStarted = false;
        _reconcileFacts = reconcileFacts;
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
            // 捕获入口已经按原生键跳过与权威行重复的 HUD 项。首单通常只剩捕获列表；
            // 此时没有可见行需要过滤，直接交给首见投影，避免先构造空的筛选和串接迭代器。
            if (visibleOrders.Count == 0) return BuildContext(runtimeCapturedOrders, source, errors);
            if (runtimeCapturedOrders.Count == 0) return BuildContext(visibleOrders, source, errors);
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
        // 快照构建可能经过会同步触发原生事件的getter。返回前再次验证采集边界；事件中的
        // 清理、替换、换代或另一轮重入读取，不能使本调用栈恢复已经失效的静态事实。
        if (_factReadStarted && (!IsFactReadCurrent() || !_facts.IsCurrent(_factLease)))
        {
            _facts.Invalidate();
            throw new InvalidOperationException("普通订单事实采集期间生命周期或事件修订发生变化。");
        }
        if (_runtimeOrdersReadComplete) _facts.Retain(_factLease, _liveFactKeys);
        else _facts.Invalidate();
        List<NormalBusinessOrder> deduplicated;
        var started = System.Diagnostics.Stopwatch.StartNew();
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.firstSeen"))
        {
            try
            {
                deduplicated = ApplyFirstSeenOrder(orders);
                // 零行和单行的顺序已唯一；多行仍使用原有稳定排序，保留全部相同键的来源顺序。
                if (deduplicated.Count > 1) deduplicated = SortForDisplay(deduplicated);
            }
            finally { _performanceMs["deduplicate"] = Math.Round(started.Elapsed.TotalMilliseconds, 2); }
        }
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
    private static List<NormalBusinessOrder> ApplyFirstSeenOrder(IEnumerable<NormalBusinessOrder> orders)
    {
        lock (FirstSeenLock)
        {
            List<NormalBusinessOrder> projected;
            using (RuntimePerformanceDiagnostics.MeasureFrameDetail("capture.normal.project"))
                projected = FirstSeenProjection.Project(orders, RuntimeNightBusinessLifecycle.Generation, DateTime.UtcNow);
            // Project 的归并结果已经含有正确的首见时间、最终名称及生命周期；用同一行构造
            // 稳定键，保留顺序分配编号。只在确有需要时复制这一行，已带编号的结果直接复用。
            using (RuntimePerformanceDiagnostics.MeasureFrameDetail("capture.normal.trace"))
            {
                for (var index = 0; index < projected.Count; index++)
                {
                    var order = projected[index];
                    if (string.IsNullOrWhiteSpace(order.TraceId))
                        projected[index] = order.WithProjectedTraceId(RuntimeOrderTraceIdService.GetNormalTraceId(order));
                }
            }
            return projected;
        }
    }

    /// <summary>只在投影后确有多笔独立订单时构造排序器，首笔订单无需首次执行三层排序。</summary>
    private static List<NormalBusinessOrder> SortForDisplay(List<NormalBusinessOrder> orders) =>
        orders.OrderBy(order => order.FirstSeenAtUtc ?? DateTime.MaxValue)
            .ThenBy(order => order.DeskCode)
            .ThenBy(order => order.GuestName, StringComparer.Ordinal)
            .ToList();

    // 保留独立合并入口，便于多来源耐心/身份回归直接验证生产语义。
    private static NormalBusinessOrder MergeOrderGroup(IEnumerable<NormalBusinessOrder> group)
        => RuntimeNormalOrderProjection.Merge(group);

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
        var capturedOrders = NormalOrderRuntimeCapture.Snapshot(RuntimeCapturedOrderMaxAge);
        _factGeneration = RuntimeNightBusinessLifecycle.Snapshot.Generation;
        _factEpoch = NormalOrderRuntimeCapture.FactEpoch;
        _captureVersion = NormalOrderRuntimeCapture.ChangeVersion;
        _factLease = _facts.Begin(_factGeneration, _factEpoch, _reconcileFacts);
        _factReadStarted = true;
        // 完整枚举成功后此位才可提交；Load 捕获异常时会再次清除。
        _runtimeOrdersReadComplete = true;
        foreach (var captured in capturedOrders)
        {
            var parsed = ReadNormalOrder(
                captured.OrderObject,
                captured.ControllerObject,
                $"RuntimeCapture:{captured.CaptureSource}",
                captured.OrderLifecycleSequence,
                captured.FactRevision);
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
        long expectedLifecycleSequence = -1,
        long factRevision = 0)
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
        object? guest, orderingGuest;
        using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.guest"))
        {
            // 资金读取仍可能回退到这两个来源，因此每次都取当前包装，只在本调用栈使用。
            guest = SafeGet(readableOrder, "Guest") ?? SafeInvoke(readableOrder, "get_Guest");
            orderingGuest = SafeGet(controller, "OrderingGuest");
        }
        RuntimeReflectionUtility.TryReadNativeObjectPointer(readableOrder, out var orderPointer);
        RuntimeReflectionUtility.TryReadNativeObjectPointer(controller, out var controllerPointer);
        var factKey = new RuntimeOrderFactKey(_factGeneration, orderLifecycleSequence, orderPointer, controllerPointer);
        var cacheable = expectedLifecycleSequence > 0 && lifecycleAvailable && factRevision > 0 && factKey.IsValid;
        NormalStaticFacts? facts = null;
        if (cacheable) _facts.TryGet(_factLease, factKey, factRevision, out facts);
        if (facts == null)
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("capture.normal.request"))
                facts = ReadStaticFacts(readableOrder, guest, orderingGuest);
            // 若一个原生getter同步改变事件版本，当前数据可由外层撤回，但不能进入跨帧镜像。
            if (cacheable && facts.FoodId >= 0 && facts.BeverageId >= 0 && facts.GuestImageId.HasValue
                && facts.GuestImageKind.Length > 0 && facts.FoodName.Length > 0 && facts.BeverageName.Length > 0
                && IsFactReadCurrent())
                _facts.Put(_factLease, factKey, factRevision, facts);
        }
        if (cacheable) _liveFactKeys.Add(factKey);

        // 固定阶段名只计数值；关闭诊断时 scope 不读时钟，不为每个字段输出日志。
        using var stateScope = RuntimePerformanceDiagnostics.MeasureStage("capture.normal.state");
        // 依次采样财务与余单字段、送达/评价和耐心。组间顺序与原生读取顺序相同，避免同步
        // 回调或换单时观察到不同状态。使用固定 getter 名，兼容读取不必按订单拼接字符串。
        int? fund, baseFund, maxFund, extraFund, remaining, freeCount;
        bool? willPay, freeOrder;
        using (RuntimePerformanceDiagnostics.MeasureFrameDetail("capture.normal.finance"))
        {
            // FreeOrder 属于本笔 NormalOrder 继承的 OrderBase。仅接受当前已定型实例的原生
            // bool 属性；不从同桌控制器、原点菜、客人预算或 getter 失败时的默认 false 推断。
            freeOrder = SafeGet(readableOrder, "FreeOrder") as bool?;
            var financeSources = new[] { controller, orderingGuest, guest };
            fund = ReadNullableIntMember("GetFund", "get_GetFund", financeSources);
            baseFund = ReadNullableIntMember("BaseFundCarry", "get_BaseFundCarry", financeSources);
            maxFund = ReadNullableIntMember("MaxFundCarry", "get_MaxFundCarry", financeSources);
            extraFund = ReadNullableIntMember("ExtraFundByBuff", "get_ExtraFundByBuff", financeSources);
            willPay = ReadNullableBoolMember("WillPayMoney", "get_WillPayMoney", financeSources);
            remaining = ReadNullableIntMember("RemainOrderCount", "get_RemainOrderCount", financeSources);
            freeCount = ReadNullableIntMember("FreeOrderCount", "get_FreeOrderCount", financeSources);
        }
        bool servedFood, servedBeverage, ready, evaluated;
        bool? servedFoodPoison;
        int? servedBeverageId;
        using (RuntimePerformanceDiagnostics.MeasureFrameDetail("capture.normal.service"))
        {
            // 复用同次落桌观察，不以飞行中的商品或固定点单的目标编号替代实际供给。
            var tableFood = SafeGet(readableOrder, "ServFood");
            servedFood = tableFood != null || SafeGet(readableOrder, "ServedFoodInAir") != null;
            var tableBev = SafeGet(readableOrder, "ServBeverage");
            servedBeverage = tableBev != null || SafeGet(readableOrder, "ServedBeverageInAir") != null;
            servedFoodPoison = RuntimeServedOrderItem.ReadDeliveredFoodPoison(tableFood);
            servedBeverageId = RuntimeServedOrderItem.ReadDeliveredId(tableBev, false);
            ready = RuntimeReflectionUtility.ToBool(SafeGet(readableOrder, "IsFullfilled"));
            evaluated = RuntimeReflectionUtility.ToBool(SafeGet(controller, "HasEvaluated") ?? SafeInvoke(controller, "get_HasEvaluated"));
        }
        double? patience;
        using (RuntimePerformanceDiagnostics.MeasureFrameDetail("capture.normal.wait"))
            patience = lifecycleAvailable
                ? RuntimeOrderPatienceReader.Read(readableOrder, controller, RuntimeOrderKind.Normal, orderLifecycleSequence) : null;
        return new NormalBusinessOrder
        {
            OrderKey = facts.OrderKey,
            OrderLifecycleSequence = lifecycleAvailable ? orderLifecycleSequence : -1,
            DeskCode = facts.DeskCode,
            GuestId = facts.GuestId,
            RuntimeGuestId = classification.RuntimeGuestId,
            GuestImageKind = facts.GuestImageKind,
            GuestImageId = facts.GuestImageId,
            GuestName = facts.GuestName ?? classification.RoleLabel ?? "",
            SpecialBusinessRole = classification.Role ?? "",
            SpecialBusinessRoleLabel = classification.RoleLabel ?? "",
            FoodPreferenceTags = facts.FoodPreferenceTags.ToList(),
            BeveragePreferenceTags = facts.BeveragePreferenceTags.ToList(),
            IsFreeOrder = freeOrder,
            Fund = fund,
            BaseFundCarry = baseFund,
            MaxFundCarry = maxFund,
            ExtraFundByBuff = extraFund,
            WillPayMoney = willPay,
            RemainingOrderCount = remaining,
            FreeOrderCount = freeCount,
            HasReorderOverride = RuntimeGuestReorderFacts.HasOverride(controller),
            NextQueuedFreeOrder = RuntimeGuestReorderFacts.NextQueuedFreeOrder(controller),
            FoodId = facts.FoodId,
            FoodName = facts.FoodName,
            BeverageId = facts.BeverageId,
            BeverageName = facts.BeverageName,
            HasServedFood = servedFood,
            HasServedBeverage = servedBeverage,
            ServedFoodHasReorderPoison = servedFoodPoison,
            ServedBeverageId = servedBeverageId,
            ReadyToEvaluate = ready,
            HasEvaluated = evaluated,
            PatienceRemainingRatio = patience,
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

    /// <summary>
    /// 只投影同生命周期内稳定的点单/目录/图片身份。原生包装全部是参数局部值；缓存只持有
    /// 下方私有记录的标量和私有数组，向外发布时复制偏好列表，避免消费者修改镜像。
    /// </summary>
    private NormalStaticFacts ReadStaticFacts(object readableOrder, object? guest, object? orderingGuest)
    {
        _facts.NoteStaticRead();
        var requestFood = SafeGet(readableOrder, "RequestFood") ?? SafeInvoke(readableOrder, "get_RequestFood");
        var requestBeverage = SafeGet(readableOrder, "RequestBeverage") ?? SafeInvoke(readableOrder, "get_RequestBeverage");
        var foodId = ReadSellableId(requestFood, ReadFirstMember(readableOrder, FoodRequestMembers));
        var beverageId = ReadSellableId(requestBeverage, ReadFirstMember(readableOrder, BeverageRequestMembers));
        var recipe = ResolveRecipeByFoodId(foodId);
        _beveragesById.TryGetValue(beverageId, out var beverage);
        var guestId = ReadGuestId(guest) ?? ReadGuestId(orderingGuest);
        var image = RuntimeGuestImageIdentityReader.Resolve(guest, orderingGuest,
            _normalGuestImageNames, _rareGuestImageNames, RuntimeReflectionUtility.TryCastRuntimeObject,
            RuntimeReflectionUtility.GetMemberValue);
        var customer = RuntimeGuestImageIdentityReader.ResolveNormalCustomer(image, _normalCustomersById);
        var name = (image.Kind.Length > 0 ? image.Name : null) ?? ReadTextLikeValue(guest) ?? ReadTextLikeValue(orderingGuest);
        return new NormalStaticFacts(BuildRuntimeOrderKey(readableOrder),
            RuntimeReflectionUtility.ToInt(SafeGet(readableOrder, "DeskCode"), -1), guestId, image.Kind, image.Id, name,
            customer?.PositiveTags.ToArray() ?? Array.Empty<string>(), customer?.BeverageTags.ToArray() ?? Array.Empty<string>(),
            foodId, recipe?.Name ?? ReadTextLikeValue(requestFood) ?? "", beverageId, beverage?.Name ?? ReadTextLikeValue(requestBeverage) ?? "");
    }

    private bool IsFactReadCurrent()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        return lifecycle.IsActive && lifecycle.Generation == _factGeneration
            && NormalOrderRuntimeCapture.FactEpoch == _factEpoch
            && NormalOrderRuntimeCapture.ChangeVersion == _captureVersion;
    }

    private sealed record NormalStaticFacts(string OrderKey, int DeskCode, int? GuestId,
        string GuestImageKind, int? GuestImageId, string? GuestName,
        string[] FoodPreferenceTags, string[] BeveragePreferenceTags,
        int FoodId, string FoodName, int BeverageId, string BeverageName);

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

    private static int? ReadNullableIntMember(string name, string getter, object?[] instances)
    {
        foreach (var instance in instances)
        {
            if (instance == null) continue;
            var value = ToNullableInt(SafeGet(instance, name) ?? SafeInvoke(instance, getter) ?? SafeInvoke(instance, name));
            if (value.HasValue) return value;
        }

        return null;
    }

    // 与宽松布尔读取不同，所有候选均不可读时保留 null，避免把未知付款状态显示为明确否定。
    private static bool? ReadNullableBoolMember(string name, string getter, object?[] instances)
    {
        foreach (var instance in instances)
        {
            if (instance == null) continue;
            var value = SafeGet(instance, name) ?? SafeInvoke(instance, getter) ?? SafeInvoke(instance, name);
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
