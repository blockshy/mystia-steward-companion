using System.Reflection;
using System.Runtime.CompilerServices;
using MystiaStewardCompanion.Core;
using UnityEngine;
using static MystiaStewardCompanion.Save.RuntimeReflectionUtility;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在主线程采集稀客名单和订单，使用已缓存的静态目录投影名称与标签。
/// 正式订单仅接受生命周期捕获来源；服务面板和 HUD 的反射结果只用于诊断。
/// </summary>
internal sealed class NightBusinessReflectionProvider
{
    private static readonly TimeSpan RuntimeCapturedOrderMaxAge = TimeSpan.FromHours(6);

    private const string GuestGroupControllerTypeName = "NightScene.GuestManagementUtility.GuestGroupController";
    private const string GuestsManagerTypeName = "NightScene.GuestManagementUtility.GuestsManager";
    private const string OrderControllerTypeName = "Night.UI.HUD.Ordering.OrderController";
    private const string OrderingElementTypeName = "NightScene.UI.GuestManagementUtility.OrderingElement";
    private const string WorkSceneServePannelTypeName = "NightScene.UI.GuestManagementUtility.WorkSceneServePannel";
    private const string IzakayaConfigureTypeName = "GameData.RunTime.NightSceneUtility.IzakayaConfigure";
    private const int MaxCandidateDiagnostics = 80;
    private static readonly (string MemberName, string Source)[] ManagerControllerSources =
    {
        ("AllPresentedGuestGroupController", "Presented"),
        // Native get_AllGuestInDeskController 仅返回 AllGuestsControllersInDesk.Values。
        // 直接读取下面的具体字典，避免把 IL2CPP IEnumerable 当作有整数索引的集合。
        ("AllGuestsControllersInDesk", "DeskMap"),
        ("CanPlayerRepellGuest", "Repellable"),
        ("ManualDesksDic", "ManualDesk"),
    };

    private readonly DataRepository _repository;
    private readonly RuntimeMappedGuestCatalogSnapshot? _mappedGuestSnapshot;
    private readonly RuntimeStaticDataSnapshot? _staticDataSnapshot;
    private readonly bool _diagnosticsEnabled;
    private readonly string _sceneName;
    private List<NightBusinessCandidateDiagnostic>? _candidateDiagnostics;
    private readonly HashSet<string> _guestReadFailures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _performanceMs = new(StringComparer.Ordinal);
    private readonly RuntimeSnapshotReadCache _readCache = new();
    // 只跨帧保留目录投影的纯值。活动稀客名单、财务、特殊角色与送达状态仍在本轮读取，
    // 不把尚无完整事件覆盖的动态原生字段放进静态镜像。
    private static readonly ConditionalWeakTable<DataRepository, RareFactMirrorScope> FactMirrors = new();
    private readonly RuntimeOrderFactMirror<RareStaticFacts> _facts;
    /// <summary>仅返回托管映射计数；稀客的名单、资金与送达现场读取不计入StaticReads。</summary>
    internal static RuntimeOrderFactMirrorDiagnostics GetFactDiagnostics(DataRepository repository) =>
        FactMirrors.TryGetValue(repository, out var scope) ? scope.Diagnostics : default;
    private readonly HashSet<RuntimeOrderFactKey> _liveFactKeys = new();
    private long _factLease, _factGeneration, _factEpoch, _captureVersion;
    private bool _factReadStarted, _loading;

    public IReadOnlyDictionary<string, double> PerformanceMs => _performanceMs;

    public NightBusinessReflectionProvider(
        DataRepository repository,
        bool diagnosticsEnabled = false,
        string sceneName = "",
        RuntimeMappedGuestCatalogSnapshot? mappedGuestSnapshot = null,
        RuntimeStaticDataSnapshot? staticDataSnapshot = null)
    {
        _repository = repository;
        _facts = FactMirrors.GetValue(repository, static _ => new RareFactMirrorScope()).Acquire(mappedGuestSnapshot, staticDataSnapshot);
        _mappedGuestSnapshot = mappedGuestSnapshot;
        _staticDataSnapshot = staticDataSnapshot;
        _diagnosticsEnabled = diagnosticsEnabled;
        _sceneName = sceneName;
    }

    /// <summary>
    /// 开始一次采集，分别维护名单和订单的完整性；部分来源失败仍可返回已确认数据及错误原因。
    /// 帧内读取缓存每次清空，不以旧帧身份或展示条目补造当前活动控制器。
    /// </summary>
    public NightBusinessContext LoadContext(bool reconcileFacts = false)
    {
        // 同一实例同步重入会覆盖帧内租约字段；在清空本轮状态前撤销并拒绝。正常控制器
        // 使用新实例，各实例之间仍由目录镜像的共享租约保证较早调用栈不能覆盖较新事实。
        if (_loading)
        {
            _facts.Invalidate();
            throw new InvalidOperationException("稀客事实采集发生同步重入，已撤销本轮镜像。");
        }
        _loading = true;
        try { return LoadContextCore(reconcileFacts); }
        finally { _loading = false; }
    }

    private NightBusinessContext LoadContextCore(bool reconcileFacts)
    {
        _performanceMs.Clear();
        _readCache.Clear();
        _liveFactKeys.Clear();
        _factReadStarted = false;
        _guestReadFailures.Clear();
        var guests = new List<NightBusinessGuest>();
        var orders = new List<NightBusinessOrder>();
        var reflectionOrders = new List<NightBusinessOrder>();
        var errors = new List<string>();
        var sourceStats = new List<string>();
        _candidateDiagnostics = _diagnosticsEnabled ? new List<NightBusinessCandidateDiagnostic>() : null;
        sourceStats.Add(_mappedGuestSnapshot == null
            ? "MappedGuests=cached-missing"
            : $"MappedGuests={_mappedGuestSnapshot.ResolvedCount}/{_mappedGuestSnapshot.Entries.Count}; {_mappedGuestSnapshot.Status}");
        sourceStats.Add(_staticDataSnapshot == null
            ? "StaticData=cached-missing"
            : $"StaticData={_staticDataSnapshot.Status}");
        if (_mappedGuestSnapshot != null && _staticDataSnapshot != null)
        {
            Measure("diagnostics.staticData", () => WriteRuntimeStaticDataDiagnostics(_mappedGuestSnapshot, _staticDataSnapshot));
        }

        var runtimeCaptureReadSucceeded = false;
        IReadOnlyList<CapturedRuntimeSpecialOrder> runtimeOrders = Array.Empty<CapturedRuntimeSpecialOrder>();
        try
        {
            runtimeOrders = Measure("runtimeCapture.snapshot", () => SpecialOrderRuntimeCapture.Snapshot(RuntimeCapturedOrderMaxAge));
            _factGeneration = RuntimeNightBusinessLifecycle.Snapshot.Generation;
            _factEpoch = SpecialOrderRuntimeCapture.FactEpoch;
            _captureVersion = SpecialOrderRuntimeCapture.ChangeVersion;
            _factLease = _facts.Begin(_factGeneration, _factEpoch, reconcileFacts || _diagnosticsEnabled);
            _factReadStarted = true;
            runtimeCaptureReadSucceeded = true;
            sourceStats.Add($"RuntimeCaptureCache={runtimeOrders.Count}");
        }
        catch (Exception ex)
        {
            sourceStats.Add("RuntimeCapture=err");
            errors.Add($"runtime capture: {ex.Message}");
        }

        var runtimeCaptureReady = SpecialOrderRuntimeCapture.IsBusinessReady;
        sourceStats.Add(runtimeCaptureReady ? "OrderReadMode=RuntimeCapture" : "OrderReadMode=Unavailable");

        // 服务面板只用于既有订单诊断，名单只来自真正的控制器集合，不能由订单补造。
        if (_diagnosticsEnabled)
        {
            try
            {
                var servePanelContexts = Measure("rare.servePanel.contexts", () => ReadServePanelContexts().ToList());
                sourceStats.Add($"ServePanel={servePanelContexts.Count}");
                reflectionOrders.AddRange(Measure("rare.servePanel.orders", () => ReadServePanelOrders(servePanelContexts).ToList()));
            }
            catch (Exception ex)
            {
                sourceStats.Add("ServePanel=err");
                errors.Add($"serve panel: {ex.Message}");
            }
        }

        if (_diagnosticsEnabled)
        {
            try
            {
                var orderControllerOrders = Measure("rare.orderController", () => ReadOrderControllerOrders().ToList());
                sourceStats.Add($"OrderController={orderControllerOrders.Count}");
                reflectionOrders.AddRange(orderControllerOrders);
            }
            catch (Exception ex)
            {
                sourceStats.Add("OrderController=err");
                errors.Add($"order controller: {ex.Message}");
            }

            try
            {
                var hudOrders = Measure("rare.hud", () => ReadHudOrders().ToList());
                sourceStats.Add($"HUD={hudOrders.Count}");
                reflectionOrders.AddRange(hudOrders);
            }
            catch (Exception ex)
            {
                sourceStats.Add("HUD=err");
                errors.Add($"HUD orders: {ex.Message}");
            }
        }

        var managerStatus = Measure("manager.status", ReadManagerStatus);
        var queueStatus = Measure("queue.status", ReadQueueStatus);

        foreach (var source in ManagerControllerSources)
        {
            try
            {
                var controllers = Measure($"controllers.{source.Source}", () => ReadManagerControllers(source.MemberName).ToList());
                sourceStats.Add($"{source.Source}={controllers.Count}");
                guests.AddRange(Measure($"rare.guests.{source.Source}", () => ReadRareGuests(controllers, source.Source).ToList()));
            }
            catch (Exception ex)
            {
                sourceStats.Add($"{source.Source}=err");
                _guestReadFailures.Add($"{source.Source}: collection unavailable ({ex.Message})");
            }
        }

        try
        {
            var queuedControllers = Measure("controllers.Queue", () => ReadQueuedControllers().ToList());
            sourceStats.Add($"Queue={queuedControllers.Count}");
            guests.AddRange(Measure("rare.guests.Queue", () => ReadRareGuests(queuedControllers, "Queue").ToList()));
        }
        catch (Exception ex)
        {
            sourceStats.Add("Queue=err");
            _guestReadFailures.Add($"Queue: collection unavailable ({ex.Message})");
        }

        // 部分来源仍可提供已确认客人；不完整状态与原因单独发布，不能以空数组表示无人。
        errors.AddRange(_guestReadFailures);
        sourceStats.Add($"ActiveRareGuestsReadComplete={_guestReadFailures.Count == 0}");
        var activeGuests = Measure("deduplicate.guests", () => DeduplicateGuests(guests));
        var rawLiveOrders = reflectionOrders.ToList();
        var acceptedRuntimeOrders = new List<NightBusinessOrder>();
        if (runtimeCaptureReady)
        {
            acceptedRuntimeOrders = Measure(
                "runtimeCapture.accept",
                () => ReadRuntimeCapturedOrders(runtimeOrders, activeGuests).ToList());
            sourceStats.Add($"RuntimeCapture={acceptedRuntimeOrders.Count}/{runtimeOrders.Count}");
            sourceStats.Add($"RuntimeBinding=confirmed:{acceptedRuntimeOrders.Count},invalid:{runtimeOrders.Count - acceptedRuntimeOrders.Count}");
            sourceStats.Add($"RuntimeCaptureStatus={SpecialOrderRuntimeCapture.Status}");
            sourceStats.Add($"UiPinning={RuntimeUiPinningService.Status}");
            orders.AddRange(acceptedRuntimeOrders);
            sourceStats.Add("ReflectionFallback=disabled");
        }
        else
        {
            sourceStats.Add($"RuntimeBinding=not-ready; ignored={runtimeOrders.Count}");
            sourceStats.Add($"RuntimeCaptureStatus={SpecialOrderRuntimeCapture.Status}");
            sourceStats.Add($"UiPinning={RuntimeUiPinningService.Status}");
            sourceStats.Add("ReflectionFallback=disabled");
            errors.Add("稀客订单生命周期 Hook 尚未完整就绪，本轮读取已停止。");
        }

        // 去重导致数量缩减也不能报告订单完整，避免用被合并的捕获项证明旧订单已消失。
        var activeOrders = Measure("deduplicate.orders", () => DeduplicateOrders(orders));
        var placeIdentity = Measure("place.identity", ReadCurrentPlaceIdentity);
        var place = placeIdentity.Place;
        var placeLabel = placeIdentity.Label;
        var recentRuntimeParseFailures = !_diagnosticsEnabled
            ? Array.Empty<string>()
            : Measure("runtimeCapture.failures", () => SpecialOrderRuntimeCapture.RecentParseFailuresSnapshot(TimeSpan.FromMinutes(5)));
        Measure("diagnostics.nightBusiness", () => WriteDiagnostics(
            managerStatus,
            queueStatus,
            sourceStats,
            errors,
            guests,
            rawLiveOrders,
            acceptedRuntimeOrders,
            activeGuests,
            activeOrders,
            _candidateDiagnostics ?? new List<NightBusinessCandidateDiagnostic>(),
            recentRuntimeParseFailures,
            place,
            placeLabel));
        _candidateDiagnostics = null;

        if (_factReadStarted && (!IsFactReadCurrent() || !_facts.IsCurrent(_factLease)))
        {
            _facts.Invalidate();
            throw new InvalidOperationException("稀客订单事实采集期间生命周期或事件修订发生变化。");
        }
        if (runtimeCaptureReady && runtimeCaptureReadSucceeded && acceptedRuntimeOrders.Count == runtimeOrders.Count)
            _facts.Retain(_factLease, _liveFactKeys);
        else _facts.Invalidate();

        return new NightBusinessContext
        {
            Place = place,
            PlaceLabel = placeLabel,
            ActiveRareGuests = activeGuests,
            ActiveRareGuestsReadComplete = _guestReadFailures.Count == 0,
            // 无法读取或存在被拒绝的捕获时保留已有颜色身份；仅本轮完整结果可证明订单消失。
            // 名单/诊断辅助来源的失败不影响独立的订单完整性判断。
            OrdersReadComplete = runtimeCaptureReady && runtimeCaptureReadSucceeded
                && acceptedRuntimeOrders.Count == runtimeOrders.Count && activeOrders.Count == acceptedRuntimeOrders.Count,
            Orders = activeOrders,
            Source = $"Night scene live orders; {managerStatus}; {queueStatus}; {string.Join("; ", sourceStats)}; guests={activeGuests.Count}; orders={activeOrders.Count}",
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

    private void Measure(string key, Action action)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            action();
        }
        finally
        {
            _performanceMs[key] = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
        }
    }

    private void WriteRuntimeStaticDataDiagnostics(
        RuntimeMappedGuestCatalogSnapshot mappedGuestSnapshot,
        RuntimeStaticDataSnapshot staticDataSnapshot)
    {
        if (!_diagnosticsEnabled) return;

        try
        {
            var mappedSection = RuntimeStaticDataDiagnosticFormatter.FormatMappedSpecialGuests(mappedGuestSnapshot);
            if (mappedSection != null)
            {
                AggregateModLogService.AppendSection(mappedSection.Channel, mappedSection.Title, mappedSection.Content);
            }

            foreach (var section in RuntimeStaticDataDiagnosticFormatter.FormatStaticData(staticDataSnapshot))
            {
                AggregateModLogService.AppendSection(section.Channel, section.Title, section.Content);
            }
        }
        catch
        {
            // Static-data diagnostics must never affect runtime reads.
        }
    }

    private void WriteDiagnostics(
        string managerStatus,
        string queueStatus,
        IReadOnlyList<string> sourceStats,
        IReadOnlyList<string> errors,
        IReadOnlyList<NightBusinessGuest> rawGuests,
        IReadOnlyList<NightBusinessOrder> rawLiveOrders,
        IReadOnlyList<NightBusinessOrder> acceptedRuntimeOrders,
        IReadOnlyList<NightBusinessGuest> activeGuests,
        IReadOnlyList<NightBusinessOrder> finalOrders,
        IReadOnlyList<NightBusinessCandidateDiagnostic> candidates,
        IReadOnlyList<string> recentRuntimeParseFailures,
        string? place,
        string? placeLabel)
    {
        if (!_diagnosticsEnabled) return;

        try
        {
            var snapshot = new NightBusinessDiagnosticSnapshot
            {
                CapturedAtUtc = DateTime.UtcNow,
                SceneName = _sceneName,
                Place = place,
                PlaceLabel = placeLabel,
                ManagerStatus = managerStatus,
                QueueStatus = queueStatus,
                SourceStats = sourceStats.ToList(),
                Errors = errors.ToList(),
                RawGuests = rawGuests.ToList(),
                RawLiveOrders = rawLiveOrders.ToList(),
                AcceptedRuntimeOrders = acceptedRuntimeOrders.ToList(),
                ActiveGuests = activeGuests.ToList(),
                FinalOrders = finalOrders.ToList(),
                Candidates = candidates.ToList(),
                RecentRuntimeParseFailures = recentRuntimeParseFailures.ToList(),
            };
            AggregateModLogService.AppendSection(
                "night-business",
                "Night Business Diagnostic",
                NightBusinessDiagnosticFormatter.Format(snapshot));
        }
        catch
        {
            // Diagnostics must never affect gameplay or recommendation refreshes.
        }
    }

    private IEnumerable<NightBusinessOrder> ReadOrderControllerOrders()
    {
        var orderControllerType = FindType(OrderControllerTypeName);
        if (orderControllerType == null) yield break;

        foreach (var order in EnumerateObjects(InvokeStaticMethod(orderControllerType, "GetShowInUIOrders")))
        {
            var parsed = ReadOrder(order, null, "OrderController");
            if (parsed != null) yield return parsed;
        }

        var controller = GetSingletonInstance(orderControllerType) ?? FindUnityObject(orderControllerType);
        if (controller == null) yield break;

        foreach (var element in EnumerateObjects(GetMemberValue(controller, "m_Orders")))
        {
            var order = GetMemberValue(element, "ActiveOrder");
            var parsed = ReadOrder(order, null, "OrderControllerElement");
            if (parsed != null) yield return parsed;
        }
    }

    private IEnumerable<NightBusinessOrder> ReadHudOrders()
    {
        var orderingElementType = FindType(OrderingElementTypeName);
        if (orderingElementType == null) yield break;

        foreach (var element in FindUnityObjects(orderingElementType))
        {
            var order = GetMemberValue(element, "ActiveOrder");
            var parsed = ReadOrder(order, null, "HUD");
            if (parsed != null) yield return parsed;
        }
    }

    private IEnumerable<(object? Order, object? Controller)> ReadServePanelContexts()
    {
        var servePanelType = FindType(WorkSceneServePannelTypeName);
        if (servePanelType == null) yield break;

        foreach (var panel in FindUnityObjects(servePanelType))
        {
            var context = GetMemberValue(panel, "OpenContext");
            var order = GetMemberValue(panel, "operatingOrder") ?? GetMemberValue(context, "operatingOrder");
            var controller = GetMemberValue(panel, "currentGuestController") ?? GetMemberValue(context, "currentGuestController");
            if (order != null || controller != null) yield return (order, controller);
        }
    }

    private IEnumerable<NightBusinessOrder> ReadServePanelOrders(IEnumerable<(object? Order, object? Controller)> contexts)
    {
        foreach (var context in contexts)
        {
            var parsed = ReadOrder(context.Order, context.Controller, "ServePanel");
            if (parsed != null) yield return parsed;
        }
    }

    /// <summary>根据管理成员的已知集合种类严格读取；管理器缺失或集合不可读均作为未知名单失败。</summary>
    private IReadOnlyList<object?> ReadManagerControllers(string memberName)
    {
        var manager = FindGuestsManager();
        if (manager == null) throw new InvalidOperationException("GuestsManager unavailable");
        return RuntimeRareGuestReader.ReadControllers(GetMemberValue(manager, memberName),
            memberName == "AllPresentedGuestGroupController"
                ? RuntimeGuestControllerCollection.PresentedSet
                : RuntimeGuestControllerCollection.DeskDictionary);
    }

    private IReadOnlyList<object?> ReadQueuedControllers()
    {
        var guestGroupControllerType = FindType(GuestGroupControllerTypeName);
        if (guestGroupControllerType == null) throw new InvalidOperationException("GuestGroupController type unavailable");
        return RuntimeRareGuestReader.ReadControllers(
            GetStaticMemberValue(guestGroupControllerType, "QueuedGuestControllers"),
            RuntimeGuestControllerCollection.QueueList);
    }

    private IEnumerable<NightBusinessGuest> ReadRareGuests(IEnumerable<object?> controllers, string source)
    {
        foreach (var controller in controllers)
        {
            // 同一个原生控制器经常同时位于多个管理集合。常规采集只读一次其身份与
            // 资金字段，并保留每个来源的 Source；失败不缓存，后续来源仍独立报告错误。
            // 手动完整诊断需要逐来源候选证据，因此保留原来的逐项读取路径。
            RuntimeReflectionUtility.TryReadNativeObjectPointer(controller, out var pointer);
            var guest = _diagnosticsEnabled
                ? ReadRareGuest(controller, source)
                : _readCache.ReadRareGuest(pointer, source, () => ReadRareGuest(controller, source));
            if (guest != null) yield return guest;
        }
    }

    /// <summary>
    /// 先确认控制器客人种类，再读取身份与资金；明确的普客被正常排除，未知种类则降级名单完整性。
    /// 资金等可选字段不可读时保留 null，不据此把已确认稀客从名单删除。
    /// </summary>
    private NightBusinessGuest? ReadRareGuest(object? controller, string source)
    {
        var kind = RuntimeRareGuestReader.Resolve(controller, out var readableController, out var guest, out var reason);
        // 枚举分类不能向编译器表达两个 out 对象的非空关系；同时显式守住实际读取边界。
        if (kind != RuntimeRareGuestKind.Special || guest == null || readableController == null)
        {
            if (kind != RuntimeRareGuestKind.Normal) _guestReadFailures.Add($"{source}: {reason}");
            RecordCandidate("GuestController", source, accepted: false, reason, () => DescribeControllerCandidate(controller));
            return null;
        }

        controller = readableController;
        var guestId = ReadGuestId(guest);
        var identity = ResolveRareCustomerIdentity(guest);
        if (!guestId.HasValue && identity == null)
        {
            _guestReadFailures.Add($"{source}: confirmed special guest identity unavailable");
            return null;
        }

        var result = new NightBusinessGuest
        {
            DeskCode = ToInt(GetMemberValue(controller, "DeskCode")),
            GuestId = identity?.Id ?? guestId,
            GuestName = identity?.Name ?? ReadGuestName(guest, guestId),
            Source = source,
            Fund = ReadNullableIntMember(controller, "GetFund"),
            BaseFundCarry = ReadNullableIntMember(controller, "BaseFundCarry"),
            MaxFundCarry = ReadNullableIntMember(controller, "MaxFundCarry"),
            ExtraFundByBuff = ReadNullableIntMember(controller, "ExtraFundByBuff"),
            WillPayMoney = ReadNullableBoolMember(controller, "WillPayMoney"),
        };
        RecordCandidate("GuestController", source, accepted: true, "accepted rare guest", () => DescribeControllerCandidate(controller));
        return result;
    }

    /// <summary>
    /// 解析诊断来源的稀客订单，要求具体订单类型、原始标签 ID 及运行时标签映射均可确认。
    /// 此方法生成的诊断 DTO 不会替代正式捕获列表；自动化字段仍须受活动生命周期约束。
    /// </summary>
    private NightBusinessOrder? ReadOrder(object? order, object? controller, string source)
    {
        if (order == null)
        {
            RecordCandidate("Order", source, accepted: false, "order is null", () => DescribeControllerCandidate(controller));
            return null;
        }

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved)
        {
            RecordCandidate("Order", source, accepted: false, resolution.Reason, () => DescribeOrderCandidate(order, controller));
            return null;
        }

        if (resolution.Kind != RuntimeOrderKind.Special || resolution.ReadableOrder == null)
        {
            RecordCandidate("Order", source, accepted: false, "exact concrete type is not SpecialOrder", () => DescribeOrderCandidate(order, controller));
            return null;
        }

        var readableOrder = resolution.ReadableOrder;
        var classification = SpecialBusinessOrderClassifier.Classify(readableOrder, controller, source);
        var classifiedSpecialBusinessOrder = !string.IsNullOrWhiteSpace(classification.Role)
            && !string.Equals(classification.Role, SpecialBusinessOrderRoles.WackyTarget, StringComparison.Ordinal);

        var now = DateTime.UtcNow;

        var specialGuest = GetMemberValue(readableOrder, "SpecialGuests")
            ?? GetMemberValue(controller, "SpecialGuest");
        var orderingGuest = GetMemberValue(controller, "OrderingGuest");
        if (specialGuest == null && classifiedSpecialBusinessOrder && orderingGuest != null)
        {
            specialGuest = orderingGuest;
        }

        if (specialGuest == null
            && (IsSpecialGuestObject(orderingGuest)
                || ResolveOrderingGuestRareCustomerIdentity(orderingGuest, allowIdOnly: true) != null))
        {
            specialGuest = orderingGuest;
        }

        if (specialGuest == null)
        {
            RecordCandidate("Order", source, accepted: false, "SpecialGuests/SpecialGuest/OrderingGuest missing", () => DescribeOrderCandidate(readableOrder, controller));
            return null;
        }

        var guestId = ReadGuestId(specialGuest);
        var identity = IsSpecialGuestObject(specialGuest)
            ? ResolveRareCustomerIdentity(specialGuest)
            : ResolveOrderingGuestRareCustomerIdentity(specialGuest, classifiedSpecialBusinessOrder);
        var foodTagId = ToNullableInt(GetMemberValue(readableOrder, "RequestFoodTag"));
        var beverageTagId = ToNullableInt(GetMemberValue(readableOrder, "RequestBeverageTag"));
        if (!foodTagId.HasValue || !beverageTagId.HasValue)
        {
            RecordCandidate(
                "Order",
                source,
                accepted: false,
                $"exact raw RequestFoodTag/RequestBeverageTag identity is incomplete: food={foodTagId?.ToString() ?? "missing"}; beverage={beverageTagId?.ToString() ?? "missing"}",
                () => DescribeOrderCandidate(readableOrder, controller));
            return null;
        }
        var foodTag = ResolveTagTextFromMap(foodTagId.Value, useFoodTagMap: true);
        var beverageTag = ResolveTagTextFromMap(beverageTagId.Value, useFoodTagMap: false);
        if (string.IsNullOrWhiteSpace(foodTag) || string.IsNullOrWhiteSpace(beverageTag))
        {
            RecordCandidate(
                "Order",
                source,
                accepted: false,
                $"runtime Tag map missing raw identity: food={foodTagId.Value}; beverage={beverageTagId.Value}; foodMapped={!string.IsNullOrWhiteSpace(foodTag)}; beverageMapped={!string.IsNullOrWhiteSpace(beverageTag)}",
                () => DescribeOrderCandidate(readableOrder, controller));
            return null;
        }

        var deskCode = ToNullableInt(GetMemberValue(readableOrder, "DeskCode"))
            ?? ToNullableInt(GetMemberValue(controller, "DeskCode"))
            ?? -1;
        var lifecycleAvailable = TryReadActiveOrderLifecycle(
            readableOrder,
            controller,
            RuntimeOrderKind.Special,
            out var orderLifecycleSequence);
        var servedFood = RuntimeServedOrderItem.Read(readableOrder, food: true);
        var servedBeverage = RuntimeServedOrderItem.Read(readableOrder, food: false);
        var result = new NightBusinessOrder
        {
            OrderLifecycleSequence = lifecycleAvailable ? orderLifecycleSequence : -1,
            DeskCode = deskCode,
            GuestId = identity?.Id ?? guestId,
            RuntimeGuestId = guestId,
            GuestName = identity?.Name ?? ReadGuestName(specialGuest, guestId),
            SpecialBusinessRole = classification.Role,
            SpecialBusinessRoleLabel = classification.RoleLabel,
            AutomationAllowed = classification.AutomationAllowed && lifecycleAvailable,
            AutomationBlockReason = !classification.AutomationAllowed
                ? classification.AutomationBlockReason
                : lifecycleAvailable
                    ? ""
                    : "订单缺少活动生命周期身份，暂不执行自动化。",
            FoodTagId = foodTagId,
            FoodTag = foodTag,
            BeverageTagId = beverageTagId,
            BeverageTag = beverageTag,
            Source = source,
            FirstSeenAtUtc = now,
            LastSeenAtUtc = now,
            IsFreeOrder = ReadOrderFreeState(readableOrder),
            Fund = ReadNullableIntMember(controller, "GetFund"),
            BaseFundCarry = ReadNullableIntMember(controller, "BaseFundCarry"),
            MaxFundCarry = ReadNullableIntMember(controller, "MaxFundCarry"),
            ExtraFundByBuff = ReadNullableIntMember(controller, "ExtraFundByBuff"),
            WillPayMoney = ReadNullableBoolMember(controller, "WillPayMoney"),
            RemainingOrderCount = ReadNullableIntMember(controller, "RemainOrderCount"),
            FreeOrderCount = ReadNullableIntMember(controller, "FreeOrderCount"),
            HasReorderOverride = RuntimeGuestReorderFacts.HasOverride(controller),
            NextQueuedFreeOrder = RuntimeGuestReorderFacts.NextQueuedFreeOrder(controller),
            HasServedFood = servedFood.Handled, HasServedBeverage = servedBeverage.Handled,
            ServedFoodId = servedFood.Id, ServedFoodTagIds = servedFood.Tags, ServedFoodCookerId = servedFood.CookerId,
            ServedFoodHasReorderPoison = servedFood.HasReorderPoison,
            ServedBeverageId = servedBeverage.Id, ServedBeverageTagIds = servedBeverage.Tags,
            PatienceRemainingRatio = lifecycleAvailable
                ? RuntimeOrderPatienceReader.Read(readableOrder, controller, RuntimeOrderKind.Special, orderLifecycleSequence) : null,
        };
        RecordCandidate("Order", source, accepted: true, "accepted special order", () => DescribeOrderCandidate(readableOrder, controller));
        return result;
    }

    private CurrentPlaceIdentity ReadCurrentPlaceIdentity()
    {
        var izakayaData = ReadIzakayaData();
        var label = GetMemberValue(izakayaData, "DaySceneMapLabel")?.ToString();
        if (string.IsNullOrWhiteSpace(label)) return new CurrentPlaceIdentity(null, label);

        var name = GetMemberValue(izakayaData, "DaySceneMapName")?.ToString();
        return new CurrentPlaceIdentity(
            NormalizePlace(name) ?? NormalizePlace(label),
            label);
    }

    private static object? ReadIzakayaData()
    {
        var type = FindType(IzakayaConfigureTypeName);
        if (type == null) return null;

        var configure = GetSingletonInstance(type);
        return GetMemberValue(configure, "IzakayaData");
    }

    private static object? FindGuestsManager()
    {
        var guestsManagerType = FindType(GuestsManagerTypeName);
        if (guestsManagerType == null) return null;
        return GetSingletonInstance(guestsManagerType) ?? FindUnityObject(guestsManagerType);
    }

    private readonly record struct CurrentPlaceIdentity(string? Place, string? Label);

    private static string ReadManagerStatus()
    {
        var guestsManagerType = FindType(GuestsManagerTypeName);
        if (guestsManagerType == null) return "manager=type-missing";

        var manager = GetSingletonInstance(guestsManagerType) ?? FindUnityObject(guestsManagerType);
        return manager == null ? "manager=missing" : "manager=ok";
    }

    private static string ReadQueueStatus()
    {
        var guestGroupControllerType = FindType(GuestGroupControllerTypeName);
        if (guestGroupControllerType == null) return "queue=type-missing";

        var queued = GetStaticMemberValue(guestGroupControllerType, "QueuedGuestControllers");
        return queued == null ? "queue=missing" : $"queue={CountObjects(queued)}";
    }

    /// <summary>
    /// 逐项复核捕获订单的活动生命周期并映射原始标签 ID；身份过期或标签未知的项不发布。
    /// 外层以接受数量核对捕获数量，因此跳过项会保留“不完整”，不会被解释为已确认消失。
    /// </summary>
    private IEnumerable<NightBusinessOrder> ReadRuntimeCapturedOrders(
        IReadOnlyList<CapturedRuntimeSpecialOrder> capturedOrders,
        IReadOnlyList<NightBusinessGuest> activeGuests)
    {
        foreach (var captured in capturedOrders)
        {
            if (captured.OrderObject == null
                || captured.ControllerObject == null
                || string.IsNullOrWhiteSpace(captured.RuntimeKey))
            {
                continue;
            }

            // 名单匹配仅补充展示与资金信息；是否仍为同一活动订单由下方精确生命周期复核决定。
            var activeGuest = FindActiveGuestForCapturedOrder(captured, activeGuests);
            if (!TryReadActiveOrderLifecycle(
                    captured.OrderObject,
                    captured.ControllerObject,
                    RuntimeOrderKind.Special,
                    out var activeLifecycleSequence)
                || activeLifecycleSequence != captured.OrderLifecycleSequence)
            {
                RecordCandidate(
                    "RuntimeCapture",
                    captured.CaptureSource,
                    accepted: false,
                    $"captured order lifecycle is inactive or replaced: captured={captured.OrderLifecycleSequence}; active={activeLifecycleSequence}",
                    () => DescribeOrderCandidate(captured.OrderObject, captured.ControllerObject));
                continue;
            }

            var classification = SpecialBusinessOrderClassifier.Classify(captured.OrderObject, captured.ControllerObject);
            TryReadNativeObjectPointer(captured.OrderObject, out var orderPointer);
            TryReadNativeObjectPointer(captured.ControllerObject, out var controllerPointer);
            var key = new RuntimeOrderFactKey(_factGeneration, activeLifecycleSequence, orderPointer, controllerPointer);
            if (!_facts.TryGet(_factLease, key, captured.FactRevision, out var facts) || facts == null)
            {
                _facts.NoteStaticRead();
                var identity = ResolveRareCustomerIdentity(captured.GuestId, captured.GuestName);
                facts = new RareStaticFacts(identity?.Id, identity?.Name,
                    ResolveTagTextFromMap(captured.FoodTagId, useFoodTagMap: true),
                    ResolveTagTextFromMap(captured.BeverageTagId, useFoodTagMap: false));
                // 未知目录/标签可能只是暂时未就绪，不缓存失败值，以便下一次事件恢复时重读。
                if (facts.IdentityId.HasValue && facts.FoodTag.Length > 0 && facts.BeverageTag.Length > 0
                    && IsFactReadCurrent()) _facts.Put(_factLease, key, captured.FactRevision, facts);
            }
            if (key.IsValid) _liveFactKeys.Add(key);
            var guestId = facts.IdentityId ?? captured.GuestId ?? activeGuest?.GuestId;
            var fallbackGuestName = !string.IsNullOrWhiteSpace(captured.GuestName)
                ? captured.GuestName
                : activeGuest?.GuestName ?? "";
            var foodTag = facts.FoodTag;
            var beverageTag = facts.BeverageTag;
            if (string.IsNullOrWhiteSpace(foodTag) || string.IsNullOrWhiteSpace(beverageTag))
            {
                RecordCandidate(
                    "RuntimeCapture",
                    captured.CaptureSource,
                    accepted: false,
                    $"runtime Tag map missing captured raw identity: food={captured.FoodTagId}; beverage={captured.BeverageTagId}; foodMapped={!string.IsNullOrWhiteSpace(foodTag)}; beverageMapped={!string.IsNullOrWhiteSpace(beverageTag)}",
                    () => DescribeOrderCandidate(captured.OrderObject, captured.ControllerObject));
                continue;
            }
            var servedFood = RuntimeServedOrderItem.Read(captured.OrderObject, food: true, captured.IsFulfilled);
            var servedBeverage = RuntimeServedOrderItem.Read(captured.OrderObject, food: false, captured.IsFulfilled);
            var order = new NightBusinessOrder
            {
                OrderLifecycleSequence = captured.OrderLifecycleSequence,
                DeskCode = captured.DeskCode,
                GuestId = guestId,
                RuntimeGuestId = captured.GuestId,
                GuestName = facts.IdentityName ?? ResolveRareGuestName(guestId, fallbackGuestName),
                SpecialBusinessRole = classification.Role,
                SpecialBusinessRoleLabel = classification.RoleLabel,
                AutomationAllowed = classification.AutomationAllowed,
                AutomationBlockReason = classification.AutomationBlockReason,
                FoodTagId = captured.FoodTagId,
                FoodTag = foodTag,
                BeverageTagId = captured.BeverageTagId,
                BeverageTag = beverageTag,
                Source = string.IsNullOrWhiteSpace(captured.CaptureSource) ? "RuntimeCapture" : $"RuntimeCapture:{captured.CaptureSource}",
                FirstSeenAtUtc = captured.FirstCapturedAt,
                LastSeenAtUtc = captured.CapturedAt,
                IsFreeOrder = captured.IsFreeOrder,
                Fund = activeGuest?.Fund ?? ReadNullableIntMember(captured.ControllerObject, "GetFund"),
                BaseFundCarry = activeGuest?.BaseFundCarry ?? ReadNullableIntMember(captured.ControllerObject, "BaseFundCarry"),
                MaxFundCarry = activeGuest?.MaxFundCarry ?? ReadNullableIntMember(captured.ControllerObject, "MaxFundCarry"),
                ExtraFundByBuff = activeGuest?.ExtraFundByBuff ?? ReadNullableIntMember(captured.ControllerObject, "ExtraFundByBuff"),
                WillPayMoney = activeGuest?.WillPayMoney ?? ReadNullableBoolMember(captured.ControllerObject, "WillPayMoney"),
                RemainingOrderCount = ReadNullableIntMember(captured.ControllerObject, "RemainOrderCount"),
                FreeOrderCount = ReadNullableIntMember(captured.ControllerObject, "FreeOrderCount"),
                HasReorderOverride = RuntimeGuestReorderFacts.HasOverride(captured.ControllerObject),
                NextQueuedFreeOrder = RuntimeGuestReorderFacts.NextQueuedFreeOrder(captured.ControllerObject),
                HasServedFood = servedFood.Handled, HasServedBeverage = servedBeverage.Handled,
                ServedFoodId = servedFood.Id, ServedFoodTagIds = servedFood.Tags, ServedFoodCookerId = servedFood.CookerId,
                ServedFoodHasReorderPoison = servedFood.HasReorderPoison,
                ServedBeverageId = servedBeverage.Id, ServedBeverageTagIds = servedBeverage.Tags,
                PatienceRemainingRatio = RuntimeOrderPatienceReader.Read(captured.OrderObject, captured.ControllerObject,
                    RuntimeOrderKind.Special, captured.OrderLifecycleSequence),
            };

            yield return order;
        }
    }

    private bool IsFactReadCurrent()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        return lifecycle.IsActive && lifecycle.Generation == _factGeneration
            && SpecialOrderRuntimeCapture.FactEpoch == _factEpoch
            && SpecialOrderRuntimeCapture.ChangeVersion == _captureVersion;
    }

    /// <summary>只有不可变标量；不会把DataRepository条目或游戏包装暴露到跨帧缓存。</summary>
    private sealed record RareStaticFacts(int? IdentityId, string? IdentityName, string FoodTag, string BeverageTag);

    /// <summary>
    /// 目录实例之外，运行时标签映射和稀客映射也可能独立换代。这里只记住纯托管快照的
    /// 精确引用身份，任一替换都撤销镜像；不以易碰撞的哈希或时间戳替代目录版本。
    /// </summary>
    private sealed class RareFactMirrorScope
    {
        private readonly RuntimeOrderFactMirror<RareStaticFacts> _mirror = new(32);
        public RuntimeOrderFactMirrorDiagnostics Diagnostics => _mirror.Diagnostics;
        private RuntimeMappedGuestCatalogSnapshot? _mapped;
        private RuntimeStaticDataSnapshot? _static;
        public RuntimeOrderFactMirror<RareStaticFacts> Acquire(RuntimeMappedGuestCatalogSnapshot? mapped, RuntimeStaticDataSnapshot? data)
        {
            if (!ReferenceEquals(_mapped, mapped) || !ReferenceEquals(_static, data)) _mirror.Invalidate();
            _mapped = mapped;
            _static = data;
            return _mirror;
        }
    }

    /// <summary>
    /// 在兼容桌号内优先按已知 ID/名称寻找展示信息，最后仅接受该桌唯一客人。
    /// 这是信息关联策略，不是执行目标绑定；未知桌号也不能单独支持按桌回退。
    /// </summary>
    private NightBusinessGuest? FindActiveGuestForCapturedOrder(
        CapturedRuntimeSpecialOrder captured,
        IReadOnlyList<NightBusinessGuest> activeGuests)
    {
        var capturedIdentity = ResolveRareCustomerIdentity(captured.GuestId, captured.GuestName);
        foreach (var guest in activeGuests)
        {
            if (!IsCompatibleDesk(captured.DeskCode, guest.DeskCode)) continue;

            if (capturedIdentity != null && guest.GuestId.HasValue && capturedIdentity.Id == guest.GuestId.Value)
            {
                return guest;
            }

            if (captured.GuestId.HasValue && guest.GuestId.HasValue && captured.GuestId.Value == guest.GuestId.Value)
            {
                return guest;
            }

            if (capturedIdentity != null
                && string.Equals(capturedIdentity.Name, guest.GuestName, StringComparison.Ordinal))
            {
                return guest;
            }

            if (!string.IsNullOrWhiteSpace(captured.GuestName)
                && string.Equals(captured.GuestName, guest.GuestName, StringComparison.Ordinal))
            {
                return guest;
            }
        }

        if (captured.DeskCode < 0) return null;

        var deskGuests = activeGuests
            .Where(guest => guest.DeskCode == captured.DeskCode)
            .GroupBy(guest => $"{guest.GuestId}:{guest.GuestName}", StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(2)
            .ToList();
        return deskGuests.Count == 1 ? deskGuests[0] : null;
    }

    private string ResolveRareGuestName(int? guestId, string fallback)
    {
        return ResolveRareCustomerIdentity(guestId, fallback)?.Name ?? fallback;
    }

    /// <summary>按营业代次、订单种类及两端原生指针查询活动序号，并复核营业代次未在读取期间改变。</summary>
    private static bool TryReadActiveOrderLifecycle(
        object? order,
        object? controller,
        RuntimeOrderKind orderKind,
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
                orderKind,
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

    private static bool IsCompatibleDesk(int orderDeskCode, int guestDeskCode)
    {
        if (orderDeskCode < 0) return true;
        return guestDeskCode >= 0 && orderDeskCode == guestDeskCode;
    }

    /// <summary>
    /// 按生命周期、桌号、运行时客人和原始标签身份去重；同键选择展示信息更完整的候选。
    /// 合并观察时间与免费标志不改变原始身份，也不授予新的自动化权限。
    /// </summary>
    private static List<NightBusinessOrder> DeduplicateOrders(IEnumerable<NightBusinessOrder> orders)
    {
        var bySlot = new Dictionary<string, NightBusinessOrder>(StringComparer.Ordinal);

        foreach (var order in orders)
        {
            var key = $"{order.OrderLifecycleSequence}:{order.DeskCode}:{order.RuntimeGuestId?.ToString() ?? "missing"}:{order.FoodTagId?.ToString() ?? "missing"}:{order.BeverageTagId?.ToString() ?? "missing"}";
            if (!bySlot.TryGetValue(key, out var existing))
            {
                bySlot[key] = order;
                continue;
            }

            var selected = GetOrderCompletenessScore(order) > GetOrderCompletenessScore(existing) ? order : existing;
            var isFreeOrder = order.IsFreeOrder || existing.IsFreeOrder;
            bySlot[key] = CopyOrderWithSeenTimes(
                selected,
                MinSeenAt(existing.FirstSeenAtUtc, order.FirstSeenAtUtc),
                MaxSeenAt(existing.LastSeenAtUtc, order.LastSeenAtUtc),
                isFreeOrder,
                fallbackOrder: ReferenceEquals(selected, order) ? existing : order);
        }

        return bySlot.Values
            .Select(WithTraceId)
            .OrderBy(order => order.FirstSeenAtUtc ?? DateTime.MaxValue)
            .ThenBy(order => order.LastSeenAtUtc ?? DateTime.MaxValue)
            .ThenBy(order => order.DeskCode)
            .ThenBy(order => order.GuestName)
            .ToList();
    }

    private static NightBusinessOrder WithTraceId(NightBusinessOrder order)
    {
        if (!string.IsNullOrWhiteSpace(order.TraceId)) return order;
        return CopyOrderWithSeenTimes(
            order,
            order.FirstSeenAtUtc,
            order.LastSeenAtUtc,
            order.IsFreeOrder,
            RuntimeOrderTraceIdService.GetRareTraceId(order));
    }

    private static NightBusinessOrder CopyOrderWithSeenTimes(
        NightBusinessOrder order,
        DateTime? firstSeenAtUtc,
        DateTime? lastSeenAtUtc,
        bool isFreeOrder,
        string? traceId = null,
        NightBusinessOrder? fallbackOrder = null)
    {
        return new NightBusinessOrder
        {
            TraceId = string.IsNullOrWhiteSpace(traceId) ? order.TraceId : traceId,
            OrderLifecycleSequence = order.OrderLifecycleSequence > 0
                ? order.OrderLifecycleSequence
                : fallbackOrder?.OrderLifecycleSequence ?? -1,
            DeskCode = order.DeskCode,
            GuestId = order.GuestId,
            RuntimeGuestId = order.RuntimeGuestId ?? fallbackOrder?.RuntimeGuestId,
            GuestName = order.GuestName,
            SpecialBusinessRole = order.SpecialBusinessRole,
            SpecialBusinessRoleLabel = order.SpecialBusinessRoleLabel,
            AutomationAllowed = order.AutomationAllowed,
            AutomationBlockReason = order.AutomationBlockReason,
            FoodTagId = order.FoodTagId,
            FoodTag = order.FoodTag,
            BeverageTagId = order.BeverageTagId,
            BeverageTag = order.BeverageTag,
            Source = order.Source,
            FirstSeenAtUtc = firstSeenAtUtc,
            LastSeenAtUtc = lastSeenAtUtc,
            IsFreeOrder = isFreeOrder,
            Fund = order.Fund ?? fallbackOrder?.Fund,
            BaseFundCarry = order.BaseFundCarry ?? fallbackOrder?.BaseFundCarry,
            MaxFundCarry = order.MaxFundCarry ?? fallbackOrder?.MaxFundCarry,
            ExtraFundByBuff = order.ExtraFundByBuff ?? fallbackOrder?.ExtraFundByBuff,
            WillPayMoney = order.WillPayMoney ?? fallbackOrder?.WillPayMoney,
            RemainingOrderCount = order.RemainingOrderCount ?? fallbackOrder?.RemainingOrderCount,
            // 续单覆盖与免费余单是可立即改变的运行态。若重复来源冲突（含一侧读失败），
            // 不借另一条成功记录将“本桌是否仍须概率判定”硬判为真或假。
            FreeOrderCount = fallbackOrder == null || fallbackOrder.FreeOrderCount == order.FreeOrderCount ? order.FreeOrderCount : null,
            HasReorderOverride = fallbackOrder == null || fallbackOrder.HasReorderOverride == order.HasReorderOverride
                ? order.HasReorderOverride : null,
            NextQueuedFreeOrder = fallbackOrder == null || fallbackOrder.NextQueuedFreeOrder == order.NextQueuedFreeOrder
                ? order.NextQueuedFreeOrder : null,
            HasServedFood = order.HasServedFood,
            HasServedBeverage = order.HasServedBeverage,
            ServedFoodId = order.ServedFoodId, ServedFoodTagIds = order.ServedFoodTagIds, ServedFoodCookerId = order.ServedFoodCookerId,
            ServedFoodHasReorderPoison = fallbackOrder == null || fallbackOrder.ServedFoodHasReorderPoison == order.ServedFoodHasReorderPoison
                ? order.ServedFoodHasReorderPoison : null,
            ServedBeverageId = order.ServedBeverageId, ServedBeverageTagIds = order.ServedBeverageTagIds,
            // 仅保留本次已核实来源；失败不从较旧候选或同桌客人回填耐心。
            PatienceRemainingRatio = order.PatienceRemainingRatio,
        };
    }

    private static DateTime? MinSeenAt(DateTime? left, DateTime? right)
    {
        if (!left.HasValue) return right;
        if (!right.HasValue) return left;
        return left.Value <= right.Value ? left : right;
    }

    private static DateTime? MaxSeenAt(DateTime? left, DateTime? right)
    {
        if (!left.HasValue) return right;
        if (!right.HasValue) return left;
        return left.Value >= right.Value ? left : right;
    }

    // 仅决定重复展示项的取舍；此分数不是读取完整性证明，也不是业务推荐评分。
    private static int GetOrderCompletenessScore(NightBusinessOrder order)
    {
        var score = 0;
        if (!string.IsNullOrWhiteSpace(order.FoodTag)) score += 8;
        if (!string.IsNullOrWhiteSpace(order.BeverageTag)) score += 8;
        if (order.FoodTagId.HasValue) score += 2;
        if (order.BeverageTagId.HasValue) score += 2;
        if (order.HasServedFood) score += 1;
        if (order.HasServedBeverage) score += 1;
        if (string.Equals(order.Source, "OrderController", StringComparison.Ordinal)) score += 2;
        if (string.Equals(order.Source, "ServePanel", StringComparison.Ordinal)) score += 1;
        return score;
    }

    private static bool ReadOrderFreeState(object order)
    {
        var value = GetMemberValue(order, "FreeOrder");
        if (value is bool boolValue) return boolValue;
        return false;
    }

    /// <summary>按桌号与显示身份合并重复名单项，保留资金信息较丰富的整项，而非跨来源拼接字段。</summary>
    private static List<NightBusinessGuest> DeduplicateGuests(IEnumerable<NightBusinessGuest> guests)
    {
        var result = new List<NightBusinessGuest>();
        var indexByKey = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var guest in guests)
        {
            var key = $"{guest.DeskCode}:{guest.GuestId}:{guest.GuestName}";
            if (!indexByKey.TryGetValue(key, out var index))
            {
                indexByKey[key] = result.Count;
                result.Add(guest);
                continue;
            }

            if (GetGuestRuntimeInfoScore(guest) > GetGuestRuntimeInfoScore(result[index]))
            {
                result[index] = guest;
            }
        }

        return result
            .OrderBy(guest => guest.DeskCode)
            .ThenBy(guest => guest.GuestName)
            .ToList();
    }

    private static int GetGuestRuntimeInfoScore(NightBusinessGuest guest)
    {
        var score = 0;
        if (guest.Fund.HasValue) score += 8;
        if (guest.MaxFundCarry.HasValue) score += 4;
        if (guest.BaseFundCarry.HasValue) score += 2;
        if (guest.ExtraFundByBuff.HasValue) score += 1;
        if (guest.WillPayMoney.HasValue) score += 1;
        return score;
    }

    private bool IsRareGuestController(object? controller, bool allowOrderingGuestId = false)
    {
        if (controller == null) return false;
        if (GetMemberValue(controller, "SpecialGuest") != null) return true;

        var guest = GetMemberValue(controller, "OrderingGuest");
        return IsSpecialGuestObject(guest) || ResolveOrderingGuestRareCustomerIdentity(guest, allowOrderingGuestId) != null;
    }

    /// <summary>
    /// 普通包装器优先使用来源客人 ID 或字符串身份映射；纯数字 ID 回退须由明确上下文允许。
    /// 避免默认把不同客人种类中重号的数字 ID 当成稀客身份。
    /// </summary>
    private RareCustomerIdentity? ResolveOrderingGuestRareCustomerIdentity(object? guest, bool allowIdOnly = false)
    {
        if (guest == null) return null;
        if (IsSpecialGuestObject(guest)) return ResolveRareCustomerIdentity(guest);

        var guestId = ReadGuestId(guest);
        var stringId = ReadGuestStringId(guest);
        var sourceGuestId = ReadSourceGuestId(guest);

        if (sourceGuestId.HasValue)
        {
            return ResolveRareCustomerIdentity(sourceGuestId, stringId);
        }

        if (!string.IsNullOrWhiteSpace(stringId))
        {
            return ResolveRareCustomerIdentity(null, stringId);
        }

        if (allowIdOnly && guestId.HasValue)
        {
            return ResolveRareCustomerIdentity(guestId, stringId);
        }

        return null;
    }

    private static bool IsSpecialGuestObject(object? guest)
    {
        if (guest == null) return false;
        var typeName = guest.GetType().FullName ?? guest.GetType().Name;
        return typeName.IndexOf("SpecialGuest", StringComparison.Ordinal) >= 0;
    }

    private RareCustomerIdentity? ResolveRareCustomerIdentity(object? guest)
    {
        if (guest == null) return null;
        return ResolveRareCustomerIdentityFromFields(guest);
    }

    private RareCustomerIdentity? ResolveRareCustomerIdentity(int? guestId, string? runtimeStringId)
    {
        return ResolveCachedMappedGuestIdentity(guestId, runtimeStringId);
    }

    // 只消费本次注入的映射快照，不在热点路径重新扫描目录；缺少本地稀客映射时保留未知。
    private RareCustomerIdentity? ResolveCachedMappedGuestIdentity(int? guestId, string? runtimeStringId)
    {
        if (_mappedGuestSnapshot == null) return null;

        RuntimeMappedGuestEntry? entry = null;
        if (guestId.HasValue)
        {
            _mappedGuestSnapshot.ByRuntimeId.TryGetValue(guestId.Value, out entry);
        }

        if (entry == null && !string.IsNullOrWhiteSpace(runtimeStringId))
        {
            _mappedGuestSnapshot.ByRuntimeStringId.TryGetValue(runtimeStringId.Trim(), out entry);
        }

        if (entry == null) return null;

        if (entry.LocalRareCustomerId.HasValue && !string.IsNullOrWhiteSpace(entry.LocalRareCustomerName))
        {
            return new RareCustomerIdentity(entry.LocalRareCustomerId.Value, entry.LocalRareCustomerName);
        }

        return null;
    }

    private RareCustomerIdentity? ResolveRareCustomerIdentityFromFields(object? guest)
    {
        if (guest == null) return null;

        var guestId = ReadGuestId(guest);
        var stringId = ReadGuestStringId(guest);
        var sourceGuestId = ReadSourceGuestId(guest);

        return ResolveRareCustomerIdentity(guestId, stringId)
            ?? ResolveRareCustomerIdentity(sourceGuestId, stringId);
    }

    private static int? ReadGuestId(object? guest)
    {
        return ToNullableInt(GetMemberValue(guest, "Id") ?? GetMemberValue(guest, "ID"));
    }

    private static string? ReadGuestStringId(object? guest)
    {
        return GetMemberValue(guest, "StringId")?.ToString()
            ?? GetMemberValue(guest, "StrID")?.ToString();
    }

    private static int? ReadSourceGuestId(object? guest)
    {
        return ToNullableInt(GetMemberValue(guest, "SourceGuestID") ?? GetMemberValue(guest, "SourceGuestId"));
    }

    /// <summary>仅在启用诊断且未达到上限时构建候选详情，避免常规采集承担额外反射开销。</summary>
    private void RecordCandidate(string kind, string source, bool accepted, string reason, Func<string>? detailsFactory)
    {
        if (_candidateDiagnostics == null) return;
        if (_candidateDiagnostics.Count >= MaxCandidateDiagnostics) return;

        var details = detailsFactory?.Invoke() ?? "";
        _candidateDiagnostics.Add(new NightBusinessCandidateDiagnostic
        {
            Kind = kind,
            Source = source,
            Accepted = accepted,
            Reason = reason,
            Details = TrimDiagnostic(details, 1200),
        });
    }

    private string DescribeControllerCandidate(object? controller)
    {
        if (controller == null) return "controller=null";

        var specialGuest = GetMemberValue(controller, "SpecialGuest");
        var orderingGuest = GetMemberValue(controller, "OrderingGuest");
        var parts = new List<string>
        {
            $"controllerType={ShortType(controller)}",
            $"desk={ShortValue(GetMemberValue(controller, "DeskCode"))}",
            $"spawnType={ShortValue(GetMemberValue(controller, "GuestControllerSpawnType"))}",
            $"isHerself={ShortValue(GetMemberValue(controller, "IsHerself"))}",
            $"isControlled={ShortValue(GetMemberValue(controller, "IsControlled"))}",
            $"specialGuest=[{DescribeGuestObject(specialGuest)}]",
            $"orderingGuest=[{DescribeGuestObject(orderingGuest)}]",
        };

        return string.Join("; ", parts);
    }

    private string DescribeOrderCandidate(object? order, object? controller)
    {
        if (order == null) return $"order=null; controller=[{DescribeControllerCandidate(controller)}]";

        var isNormalOrder = IsNormalOrderCandidate(order);
        var orderGuest = GetMemberValue(order, "Guest");
        var specialGuest = GetMemberValue(order, "SpecialGuests")
            ?? GetMemberValue(controller, "SpecialGuest")
            ?? (isNormalOrder ? null : GetMemberValue(controller, "OrderingGuest"));
        var orderingGuest = GetMemberValue(controller, "OrderingGuest");
        var requestFood = GetMemberValue(order, "RequestFood");
        var requestBeverage = GetMemberValue(order, "RequestBeverage");
        var parts = new List<string>
        {
            $"orderType={ShortType(order)}",
            $"orderEnumType={ShortValue(GetMemberValue(order, "Type"))}",
            $"desk={ShortValue(GetMemberValue(order, "DeskCode") ?? GetMemberValue(controller, "DeskCode"))}",
            $"requestFoodTag={ShortValue(GetMemberValue(order, "RequestFoodTag"))}",
            $"requestBeverageTag={ShortValue(GetMemberValue(order, "RequestBeverageTag"))}",
            $"foodRequest={ShortValue(GetMemberValue(order, "foodRequest"))}",
            $"beverageRequest={ShortValue(GetMemberValue(order, "beverageRequest"))}",
            $"requestFood=[{DescribeSellableObject(requestFood)}]",
            $"requestBeverage=[{DescribeSellableObject(requestBeverage)}]",
            $"guest=[{DescribeGuestObject(orderGuest ?? orderingGuest, includeMapping: !isNormalOrder)}]",
            $"specialGuest=[{DescribeGuestObject(specialGuest)}]",
            $"controller=[{DescribeControllerCandidate(controller)}]",
        };

        return string.Join("; ", parts);
    }

    private static bool IsNormalOrderCandidate(object? order)
    {
        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        return resolution.Resolved && resolution.Kind == RuntimeOrderKind.Normal;
    }

    private string DescribeGuestObject(object? guest, bool includeMapping = true)
    {
        if (guest == null) return "null";

        var id = ReadGuestId(guest);
        var stringId = ReadGuestStringId(guest);
        var sourceGuestId = ReadSourceGuestId(guest);
        var identity = IsSpecialGuestObject(guest)
            ? ResolveRareCustomerIdentity(guest)
            : ResolveOrderingGuestRareCustomerIdentity(guest);
        var knownName = identity?.Name ?? ResolveNormalCustomerName(id) ?? "";

        var parts = new List<string>
        {
            $"type={ShortType(guest)}",
            $"id={id?.ToString() ?? ""}",
            $"known={knownName}",
            $"stringId={TrimDiagnostic(stringId ?? "", 80)}",
            $"sourceGuestId={sourceGuestId?.ToString() ?? ""}",
        };

        if (includeMapping && id.HasValue && IsSpecialGuestObject(guest))
        {
            parts.Add($"mapping=[{DescribeSpecialGuestMapping(id.Value)}]");
        }

        return string.Join(",", parts);
    }

    private string DescribeSellableObject(object? sellable)
    {
        if (sellable == null) return "null";

        var id = ToNullableInt(GetMemberValue(sellable, "id")
            ?? GetMemberValue(sellable, "Id")
            ?? GetMemberValue(sellable, "ID")
            ?? GetMemberValue(sellable, "foodID")
            ?? GetMemberValue(sellable, "FoodID"));
        var name = GetMemberValue(sellable, "Name")?.ToString()
            ?? GetMemberValue(sellable, "name")?.ToString();
        return string.Join(",",
            $"type={ShortType(sellable)}",
            $"id={id?.ToString() ?? ""}",
            $"name={TrimDiagnostic(name ?? "", 80)}");
    }

    private string? ResolveNormalCustomerName(int? id)
    {
        if (!id.HasValue) return null;
        return _repository.NormalCustomers.FirstOrDefault(customer => customer.Id == id.Value)?.Name;
    }

    private string DescribeSpecialGuestMapping(int id)
    {
        if (_mappedGuestSnapshot == null) return "identity snapshot unavailable";
        if (!_mappedGuestSnapshot.ByRuntimeId.TryGetValue(id, out var entry)) return "identity missing";

        return string.Join(",",
            $"runtimeId={entry.RuntimeId?.ToString() ?? ""}",
            $"runtimeStringId={TrimDiagnostic(entry.RuntimeStringId, 80)}",
            $"sourceGuestId={entry.SourceGuestId?.ToString() ?? ""}",
            $"sourceStringId={TrimDiagnostic(entry.SourceStringId, 80)}",
            $"localGuestId={entry.LocalRareCustomerId?.ToString() ?? ""}",
            $"aliasSource={entry.AliasSource}");
    }

    private static string ShortType(object? value)
    {
        return value?.GetType().FullName ?? "null";
    }

    private static string ShortValue(object? value)
    {
        return TrimDiagnostic(FormatDiagnosticValue(value), 100);
    }

    private static string FormatDiagnosticValue(object? value)
    {
        if (value == null) return "null";
        if (value is string stringValue) return stringValue;

        var type = value.GetType();
        if (type.IsEnum || type.IsPrimitive || value is decimal) return value.ToString() ?? "";

        try
        {
            if (value is IConvertible convertible) return convertible.ToInt32(null).ToString();
        }
        catch
        {
            // Fall through to the type name.
        }

        return type.FullName ?? type.Name;
    }

    private static string TrimDiagnostic(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        return value[..Math.Max(0, maxLength - 3)] + "...";
    }

    private bool TryResolveTagTextFromMap(int tagId, bool useFoodTagMap, out string tagText)
    {
        var key = tagId.ToString();
        var tagMap = useFoodTagMap
            ? _repository.FoodTagIdMap
            : _repository.BeverageTagIdMap;
        if (tagMap.TryGetValue(key, out var mapped))
        {
            tagText = NormalizeTagText(mapped) ?? mapped;
            return true;
        }

        tagText = "";
        return false;
    }

    private string ResolveTagTextFromMap(int tagId, bool useFoodTagMap)
    {
        return TryResolveTagTextFromMap(tagId, useFoodTagMap, out var mapped) ? mapped : "";
    }

    private static string? NormalizeTagText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var trimmed = value.Trim();
        if (trimmed.Length == 0) return null;
        if (string.Equals(trimmed, "Null", StringComparison.OrdinalIgnoreCase)) return null;
        if (string.Equals(trimmed, "None", StringComparison.OrdinalIgnoreCase)) return null;
        if (trimmed.StartsWith("#", StringComparison.Ordinal)) return null;

        var normalized = FoodTags.NormalizeName(trimmed);
        return string.IsNullOrWhiteSpace(normalized) ? trimmed : normalized;
    }

    private static string ReadGuestName(object specialGuest, int? guestId)
    {
        var stringId = GetMemberValue(specialGuest, "StringId")?.ToString();
        if (!string.IsNullOrWhiteSpace(stringId)) return stringId;
        return guestId.HasValue ? $"Guest {guestId.Value}" : "Special guest";
    }

    private static string? NormalizePlace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        foreach (var place in PlaceNames.All)
        {
            if (string.Equals(value, place, StringComparison.OrdinalIgnoreCase)) return place;
            if (value.IndexOf(place, StringComparison.OrdinalIgnoreCase) >= 0) return place;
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

    private static int? ReadNullableIntMember(object? instance, string name)
    {
        return ToNullableInt(
            GetMemberValue(instance, name)
            ?? RuntimeReflectionUtility.InvokeMethod(instance, $"get_{name}")
            ?? RuntimeReflectionUtility.InvokeMethod(instance, name));
    }

    private static bool? ReadNullableBoolMember(object? instance, string name)
    {
        var value = GetMemberValue(instance, name)
            ?? RuntimeReflectionUtility.InvokeMethod(instance, $"get_{name}")
            ?? RuntimeReflectionUtility.InvokeMethod(instance, name);
        if (value == null) return null;
        if (value is bool boolValue) return boolValue;
        if (bool.TryParse(value.ToString(), out var parsed)) return parsed;
        return null;
    }

}
