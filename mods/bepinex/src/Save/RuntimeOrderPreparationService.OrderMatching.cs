using System.Collections;
using System.Reflection;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MystiaStewardCompanion.LocalApi;

namespace MystiaStewardCompanion.Save;

internal static partial class RuntimeOrderPreparationService
{
    // 查找用途决定是否允许已满足订单，以及是否必须补齐手动评价绑定；不能复用配送门禁代替结算门禁。
    private enum RuntimeOrderLookupPurpose
    {
        Delivery,
        Completion,
        NativeEvaluation,
        YuumaSettlement,
    }

    /// <summary>优先从采集记录重新校验稀客订单；只有恋 Boss 或幽幽子第三阶段评价允许进入实时控制器回退路径。</summary>
    /// <remarks>返回对象仅供当前主线程调用使用。未匹配时保留诊断，不从相同菜品或客人显示名猜测目标。</remarks>
    private static RuntimeOrderMatch FindRuntimeOrder(
        OrderPreparationRequest request,
        RuntimeOrderLookupPurpose purpose = RuntimeOrderLookupPurpose.Delivery)
    {
        var manager = GetSingletonInstance(GuestsManagerTypeName);
        if (manager == null)
        {
            return new RuntimeOrderMatch
            {
                Diagnostic = "GuestsManager singleton unavailable",
            };
        }

        var requiresLiveKoishiBoss = RequiresLiveWackyKoishiBossController(request);
        var requiresLiveYuyukoPhase3Boss = purpose == RuntimeOrderLookupPurpose.NativeEvaluation
            && RequiresLiveYuyukoPhase3BossController(request);
        var captured = requiresLiveKoishiBoss
            ? new RuntimeOrderMatch { Diagnostic = BuildWackyKoishiCaptureSkippedDiagnostic("capturedSkipped") }
            : FindCapturedRuntimeOrder(request, manager, purpose);
        if (!requiresLiveKoishiBoss && captured.Order != null && captured.Controller != null)
        {
            if (!requiresLiveYuyukoPhase3Boss)
            {
                AppendWackyBossRuntimeDiagnostic("rare-captured-match", request, captured, "accept", captured.Diagnostic);
                AppendYuyukoRuntimeDiagnostic("rare-captured-match", request, captured, "accept", captured.Diagnostic);
                return captured;
            }

            if (IsMatchingYuyukoPhase3EvaluationOrder(
                    captured.Order,
                    captured.Controller,
                    request,
                    out var capturedYuyukoDiagnostic))
            {
                var capturedMatch = new RuntimeOrderMatch
                {
                    Manager = captured.Manager,
                    Controller = captured.Controller,
                    Order = captured.Order,
                    OrderLifecycleSequence = captured.OrderLifecycleSequence,
                    ManualOrder = captured.ManualOrder,
                    ManualEvaluationCallback = captured.ManualEvaluationCallback,
                    YuyukoManualBindingResolved = captured.YuyukoManualBindingResolved,
                    YuyukoManualBindingCaptured = captured.YuyukoManualBindingCaptured,
                    Diagnostic = $"{captured.Diagnostic}; yuyukoPhase3Capture=validated; {capturedYuyukoDiagnostic}",
                };
                AppendYuyukoRuntimeDiagnostic(
                    "yuyuko-captured-evaluation-candidate",
                    request,
                    capturedMatch,
                    "accept",
                    capturedMatch.Diagnostic);
                return capturedMatch;
            }

            AppendYuyukoRuntimeDiagnostic(
                "yuyuko-captured-evaluation-candidate",
                request,
                captured,
                "reject",
                capturedYuyukoDiagnostic);
            captured = new RuntimeOrderMatch
            {
                Diagnostic = $"{captured.Diagnostic}; yuyukoPhase3CaptureRejected={capturedYuyukoDiagnostic}",
            };
        }

        if (!requiresLiveKoishiBoss && !requiresLiveYuyukoPhase3Boss)
        {
            return new RuntimeOrderMatch
            {
                Diagnostic = $"exact capture unavailable; captured=({captured.Diagnostic})",
            };
        }

        var scannedControllers = 0;
        var scannedOrders = 0;
        var liveRejections = new List<string>();
        foreach (var controller in EnumerateGuestControllers(manager))
        {
            scannedControllers++;
            if (controller == null) continue;
            foreach (var enumeratedOrder in EnumerateControllerOrders(controller))
            {
                scannedOrders++;
                if (!TryResolveRuntimeOrder(
                        enumeratedOrder,
                        RuntimeOrderKind.Special,
                        out var order,
                        out var typeRejectReason))
                {
                    if (liveRejections.Count < 4) liveRejections.Add(typeRejectReason);
                    continue;
                }
                try
                {
                    if (requiresLiveYuyukoPhase3Boss)
                    {
                        if (!IsMatchingYuyukoPhase3EvaluationOrder(order, controller, request, out var yuyukoRejectReason))
                        {
                            if (liveRejections.Count < 4) liveRejections.Add(yuyukoRejectReason);
                            AppendYuyukoRuntimeDiagnostic(
                                "yuyuko-live-evaluation-candidate",
                                request,
                                new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = order },
                                "reject",
                                yuyukoRejectReason);
                            continue;
                        }

                        AppendYuyukoRuntimeDiagnostic(
                            "yuyuko-live-evaluation-candidate",
                            request,
                            new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = order },
                            "accept",
                            yuyukoRejectReason);
                    }
                    else if (!IsMatchingSpecialOrder(order, controller, request, purpose, out var specialRejectReason))
                    {
                        if (liveRejections.Count < 4) liveRejections.Add(specialRejectReason);
                        AppendYuyukoRuntimeDiagnostic(
                            "rare-live-candidate-rejected",
                            request,
                            new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = order },
                            "reject",
                            specialRejectReason);
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                if (requiresLiveKoishiBoss
                    && !IsExecutableWackyKoishiBossRuntimeOrder(controller, order, out var rejectReason))
                {
                    AppendWackyBossRuntimeDiagnostic(
                        "rare-live-candidate-rejected",
                        request,
                        new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = order },
                        "reject",
                        rejectReason);
                    continue;
                }

                var manualBindingCaptured = false;
                object? manualEvaluationCallback = null;
                var manualContextDiagnostic = "manual-binding=not-required";
                if (requiresLiveYuyukoPhase3Boss
                    && !TryResolveCapturedYuyukoPhase3ManualEvaluationBinding(
                        order,
                        controller,
                        out manualBindingCaptured,
                        out manualEvaluationCallback,
                        out manualContextDiagnostic))
                {
                    if (liveRejections.Count < 4) liveRejections.Add(manualContextDiagnostic);
                    AppendYuyukoRuntimeDiagnostic(
                        "yuyuko-live-evaluation-candidate",
                        request,
                        new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = order },
                        "reject",
                        manualContextDiagnostic);
                    continue;
                }

                if (!TryCaptureRuntimeOrderLifecycle(
                        order,
                        controller,
                        out var orderLifecycleSequence,
                        out var lifecycleDiagnostic))
                {
                    if (liveRejections.Count < 4) liveRejections.Add(lifecycleDiagnostic);
                    continue;
                }

                if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                        request.OrderLifecycleSequence,
                        orderLifecycleSequence))
                {
                    var lifecycleRejectReason = "request lifecycle does not match live order: "
                        + $"requested={request.OrderLifecycleSequence}; live={orderLifecycleSequence}";
                    if (liveRejections.Count < 4) liveRejections.Add(lifecycleRejectReason);
                    continue;
                }

                var match = new RuntimeOrderMatch
                {
                    Manager = manager,
                    Controller = controller,
                    Order = order,
                    OrderLifecycleSequence = orderLifecycleSequence,
                    ManualOrder = requiresLiveYuyukoPhase3Boss && manualBindingCaptured,
                    ManualEvaluationCallback = requiresLiveYuyukoPhase3Boss && manualBindingCaptured
                        ? manualEvaluationCallback
                        : null,
                    YuyukoManualBindingResolved = requiresLiveYuyukoPhase3Boss,
                    YuyukoManualBindingCaptured = requiresLiveYuyukoPhase3Boss && manualBindingCaptured,
                    Diagnostic = IsWackyKoishiBossRequest(request)
                        ? $"{DescribeWackyKoishiExecutionMode(request)}, liveController=ok, scannedControllers={scannedControllers}, scannedOrders={scannedOrders}, {manualContextDiagnostic}"
                        : requiresLiveYuyukoPhase3Boss
                            ? $"yuyuko phase3 liveController=ok, purpose={purpose}, evaluationContract={ResolveYuyukoPhase3EvaluationContract(request)}, scannedControllers={scannedControllers}, scannedOrders={scannedOrders}, {manualContextDiagnostic}"
                        : $"requestIdentity=({FormatRequestOrderIdentity(request)}), liveIdentity=matched, scannedControllers={scannedControllers}, scannedOrders={scannedOrders}, {manualContextDiagnostic}",
                };
                AppendWackyBossRuntimeDiagnostic("rare-live-match", request, match, "accept", match.Diagnostic);
                AppendYuyukoRuntimeDiagnostic("rare-live-match", request, match, "accept", match.Diagnostic);
                return match;
            }
        }

        return new RuntimeOrderMatch
        {
            Diagnostic = $"requestIdentity=({FormatRequestOrderIdentity(request)}), captured={captured.Diagnostic}, scannedControllers={scannedControllers}, scannedOrders={scannedOrders}, liveRejected=[{string.Join("; ", liveRejections)}]",
        };
    }

    /// <summary>以采集身份查找普通订单；一般请求缺少有效采集即失败，恋 Boss 才继续检查控制器及订单 UI。</summary>
    private static RuntimeOrderMatch FindRuntimeNormalOrder(
        OrderPreparationRequest request,
        RuntimeOrderLookupPurpose purpose = RuntimeOrderLookupPurpose.Delivery)
    {
        var manager = GetSingletonInstance(GuestsManagerTypeName);
        if (manager == null) return new RuntimeOrderMatch();

        var requiresLiveKoishiBoss = RequiresLiveWackyKoishiBossController(request);
        var captured = FindCapturedRuntimeNormalOrder(request, manager, purpose);
        if (captured.Order != null && captured.Controller != null)
        {
            if (!requiresLiveKoishiBoss
                || IsExecutableWackyKoishiBossRuntimeOrder(captured.Controller, captured.Order, out var capturedRejectReason))
            {
                AppendWackyBossRuntimeDiagnostic("normal-captured-match", request, captured, "accept", captured.Diagnostic);
                return captured;
            }

            AppendWackyBossRuntimeDiagnostic(
                "normal-captured-candidate-rejected",
                request,
                captured,
                "reject",
                capturedRejectReason);
        }

        if (!requiresLiveKoishiBoss)
        {
            return new RuntimeOrderMatch
            {
                Diagnostic = $"exact normal capture unavailable; captured=({captured.Diagnostic})",
            };
        }

        var scannedControllers = 0;
        var scannedControllerOrders = 0;
        foreach (var controller in EnumerateGuestControllers(manager))
        {
            scannedControllers++;
            if (controller == null) continue;
            foreach (var order in EnumerateControllerOrders(controller))
            {
                scannedControllerOrders++;
                if (!TryResolveRuntimeOrder(
                        order,
                        RuntimeOrderKind.Normal,
                        out var readableOrder,
                        out _))
                {
                    continue;
                }

                try
                {
                    if (!IsMatchingNormalOrder(readableOrder, request, controller)) continue;
                }
                catch
                {
                    continue;
                }

                if (requiresLiveKoishiBoss
                    && !IsExecutableWackyKoishiBossRuntimeOrder(controller, readableOrder, out var rejectReason))
                {
                    AppendWackyBossRuntimeDiagnostic(
                        "normal-live-candidate-rejected",
                        request,
                        new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = readableOrder },
                        "reject",
                        rejectReason);
                    continue;
                }

                if (!TryCaptureRuntimeOrderLifecycle(
                        readableOrder,
                        controller,
                        out var orderLifecycleSequence,
                        out _))
                {
                    continue;
                }

                if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                        request.OrderLifecycleSequence,
                        orderLifecycleSequence))
                {
                    continue;
                }

                var match = new RuntimeOrderMatch
                {
                    Manager = manager,
                    Controller = controller,
                    Order = readableOrder,
                    OrderLifecycleSequence = orderLifecycleSequence,
                    Diagnostic = IsWackyKoishiBossRequest(request)
                        ? $"{DescribeWackyKoishiExecutionMode(request)}, liveController=ok, controllerOrders={scannedControllerOrders}"
                        : $"controllerOrders={scannedControllerOrders}",
                };
                AppendWackyBossRuntimeDiagnostic("normal-live-match", request, match, "accept", match.Diagnostic);
                return match;
            }
        }

        var scannedUiOrders = 0;
        foreach (var order in EnumerateOrderControllerOrders())
        {
            scannedUiOrders++;
            if (!TryResolveRuntimeOrder(
                    order,
                    RuntimeOrderKind.Normal,
                    out var readableOrder,
                    out _)
                || !IsMatchingNormalOrder(readableOrder, request))
            {
                continue;
            }

            var controller = FindControllerForOrder(manager, readableOrder, request);
            if (controller != null && !SpecialBusinessOrderClassifier.Classify(readableOrder, controller).AutomationAllowed)
            {
                continue;
            }

            if (requiresLiveKoishiBoss)
            {
                var candidate = new RuntimeOrderMatch { Manager = manager, Controller = controller, Order = readableOrder };
                if (!IsExecutableWackyKoishiBossRuntimeOrder(controller, readableOrder, out var rejectReason))
                {
                    AppendWackyBossRuntimeDiagnostic(
                        "normal-ui-candidate-rejected",
                        request,
                        candidate,
                        "reject",
                        rejectReason);
                    continue;
                }
            }

            if (controller == null
                || !TryCaptureRuntimeOrderLifecycle(
                    readableOrder,
                    controller,
                    out var orderLifecycleSequence,
                    out _))
            {
                continue;
            }

            if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                    request.OrderLifecycleSequence,
                    orderLifecycleSequence))
            {
                continue;
            }

            var match = new RuntimeOrderMatch
            {
                Manager = manager,
                Controller = controller,
                Order = readableOrder,
                OrderLifecycleSequence = orderLifecycleSequence,
                Diagnostic = $"controllers={scannedControllers}, controllerOrders={scannedControllerOrders}, captured=({captured.Diagnostic}), uiOrders={scannedUiOrders}, uiController={(controller == null ? "missing" : "ok")}",
            };
            AppendWackyBossRuntimeDiagnostic("normal-ui-match", request, match, "accept", match.Diagnostic);
            return match;
        }

        return new RuntimeOrderMatch
        {
            Diagnostic = $"controllers={scannedControllers}, controllerOrders={scannedControllerOrders}, captured=({captured.Diagnostic}), uiOrders={scannedUiOrders}",
        };
    }

    private static IEnumerable<object> EnumerateOrderControllerOrders()
    {
        var orderControllerType = FindType(OrderControllerTypeName);
        if (orderControllerType == null) yield break;

        object? showOrders = null;
        try
        {
            showOrders = InvokeStatic(OrderControllerTypeName, "GetShowInUIOrders", Array.Empty<object?>());
        }
        catch
        {
            // Try active UI elements below.
        }

        foreach (var order in ReadObjectEnumerable(showOrders))
        {
            yield return order;
        }

        object? controller = null;
        try
        {
            controller = GetSingletonInstance(OrderControllerTypeName);
        }
        catch
        {
            // Static instance may not exist before the HUD is built.
        }

        if (controller == null) yield break;

        foreach (var element in ReadObjectEnumerable(ReadMember(controller, "m_Orders")))
        {
            var activeOrder = ReadMember(NormalizeDictionaryItem(element) ?? element, "ActiveOrder");
            if (activeOrder != null) yield return activeOrder;
        }
    }

    private static object? FindControllerForOrder(object manager, object order, OrderPreparationRequest request)
    {
        foreach (var controller in EnumerateGuestControllers(manager))
        {
            if (controller == null) continue;
            foreach (var candidate in EnumerateControllerOrders(controller))
            {
                if (IsSameObject(candidate, order)) return controller;
            }
        }

        foreach (var controller in EnumerateGuestControllers(manager))
        {
            if (controller == null) continue;
            if (ToInt(ReadMember(controller, "DeskCode") ?? TryInvokeInstanceValue(controller, "get_DeskCode"), -999) != request.DeskCode) continue;
            if (EnumerateControllerOrders(controller).Any(candidate => IsMatchingNormalOrder(candidate, request, controller)))
            {
                return controller;
            }
        }

        return null;
    }

    /// <summary>检查订单类型、特殊经营许可及请求中已指定的订单键、桌位与目标编号。</summary>
    /// <remarks>负桌位或目标编号表示该条件未指定；Match 编号优先于配送编号，以支持刷新请求匹配原订单。</remarks>
    private static bool IsMatchingNormalOrder(object order, OrderPreparationRequest request, object? controller = null)
    {
        if (!TryResolveRuntimeOrder(order, RuntimeOrderKind.Normal, out var readableOrder, out _)) return false;
        if (!IsSpecialBusinessOrderAllowedForRequest(readableOrder, controller, request, out _)) return false;
        if (!string.IsNullOrWhiteSpace(request.OrderKey)
            && !string.Equals(BuildRuntimeOrderKey(readableOrder), request.OrderKey, StringComparison.Ordinal))
        {
            return false;
        }

        var deskCode = ToInt(ReadMember(readableOrder, "DeskCode") ?? TryInvokeInstanceValue(readableOrder, "get_DeskCode"), -999);
        if (request.DeskCode >= 0 && deskCode != request.DeskCode) return false;

        var matchFoodId = GetNormalMatchFoodId(request);
        var matchBeverageId = GetNormalMatchBeverageId(request);
        if (matchFoodId >= 0 && ReadNormalFoodId(readableOrder) != matchFoodId) return false;
        if (matchBeverageId >= 0 && ReadNormalBeverageId(readableOrder) != matchBeverageId) return false;
        return true;
    }

    private static int GetNormalMatchFoodId(OrderPreparationRequest request)
    {
        return request.MatchFoodId >= 0 ? request.MatchFoodId : request.FoodId;
    }

    private static int GetNormalMatchBeverageId(OrderPreparationRequest request)
    {
        return request.MatchBeverageId >= 0 ? request.MatchBeverageId : request.BeverageId;
    }

    private static string BuildRuntimeOrderKey(object order)
    {
        return TryReadNativeObjectPointer(order, out var pointer)
            ? $"ptr:{pointer:x}"
            : "";
    }

    private static int ReadNormalFoodId(object order)
    {
        return ReadNormalSellableId(
            ReadMember(order, "RequestFood") ?? TryInvokeInstanceValue(order, "get_RequestFood"),
            ReadMember(order, "foodRequest"));
    }

    private static int ReadNormalBeverageId(object order)
    {
        return ReadNormalSellableId(
            ReadMember(order, "RequestBeverage") ?? TryInvokeInstanceValue(order, "get_RequestBeverage"),
            ReadMember(order, "beverageRequest"));
    }

    private static int ReadNormalSellableId(object? sellable, object? fallback)
    {
        if (sellable != null)
        {
            foreach (var member in new[] { "id", "Id", "ID", "foodID", "FoodID" })
            {
                var parsed = ToInt(ReadMember(sellable, member) ?? TryInvokeInstanceValue(sellable, $"get_{member}"), int.MinValue);
                if (parsed != int.MinValue) return parsed;
            }
        }

        return ToInt(fallback, -1);
    }

    private enum RuntimeObjectIdentityComparison
    {
        Same,
        Different,
        Unknown,
    }

    /// <summary>先比较同一包装器，再比较可读的原生地址；地址读取失败为 Unknown，不能推定相同或已经换单。</summary>
    private static RuntimeObjectIdentityComparison CompareObjectIdentity(object left, object right)
    {
        if (ReferenceEquals(left, right)) return RuntimeObjectIdentityComparison.Same;

        var leftReadable = TryReadNativeObjectPointer(left, out var leftPointer);
        var rightReadable = TryReadNativeObjectPointer(right, out var rightPointer);
        if (!leftReadable || !rightReadable) return RuntimeObjectIdentityComparison.Unknown;

        return leftPointer == rightPointer
            ? RuntimeObjectIdentityComparison.Same
            : RuntimeObjectIdentityComparison.Different;
    }

    private static bool IsSameObject(object left, object right)
    {
        return CompareObjectIdentity(left, right) == RuntimeObjectIdentityComparison.Same;
    }

    /// <summary>按请求生命周期与稀客身份筛选采集记录，再确认仍是控制器当前订单，并按用途补齐手动结算上下文。</summary>
    /// <remarks>采集时间只决定候选顺序，不替代当前归属、完成状态或特殊经营角色校验。</remarks>
    private static RuntimeOrderMatch FindCapturedRuntimeOrder(
        OrderPreparationRequest request,
        object manager,
        RuntimeOrderLookupPurpose purpose)
    {
        if (!SpecialOrderRuntimeCapture.IsBusinessReady)
        {
            return new RuntimeOrderMatch
            {
                Diagnostic = $"special capture not ready: {SpecialOrderRuntimeCapture.Status}",
            };
        }

        IReadOnlyList<CapturedRuntimeSpecialOrder> capturedOrders;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.lookup.rareCandidates"))
            capturedOrders = SpecialOrderRuntimeCapture.SnapshotForLifecycle(request.OrderLifecycleSequence, TimeSpan.FromHours(6));
        var identityCandidates = capturedOrders
            .Select(captured =>
            {
                var matched = TryMatchCapturedOrderIdentity(captured, request, out var rejectReason);
                return new CapturedOrderIdentityEvaluation
                {
                    Order = captured,
                    Matched = matched,
                    RejectReason = rejectReason,
                };
            })
            .ToList();
        var candidates = identityCandidates
            .Where(candidate => candidate.Matched)
            .OrderBy(candidate => candidate.Order.FirstCapturedAt)
            .ThenBy(candidate => candidate.Order.CapturedAt)
            .ToList();
        var liveRejections = new List<string>();

        foreach (var candidate in candidates)
        {
            using var liveTiming = RuntimePerformanceDiagnostics.MeasureStage("action.lookup.rareLive");
            var captured = candidate.Order;
            var requiresYuumaSettlementManualContext = purpose == RuntimeOrderLookupPurpose.YuumaSettlement;
            var requiresYuyukoManualBinding = purpose == RuntimeOrderLookupPurpose.NativeEvaluation
                && RequiresLiveYuyukoPhase3BossController(request);
            if (captured.OrderObject == null || captured.ControllerObject == null)
            {
                liveRejections.Add($"{FormatCapturedOrderIdentity(captured)}: captured order/controller missing");
                continue;
            }

            if (!IsCapturedSpecialOrderLive(captured, request, purpose, out var liveRejectReason))
            {
                liveRejections.Add($"{FormatCapturedOrderIdentity(captured)}: {liveRejectReason}");
                continue;
            }

            var manualOrder = false;
            object? manualEvaluationCallback = null;
            var manualContextDiagnostic = "manual-context=not-required";
            if (requiresYuumaSettlementManualContext
                && !TryResolveSpecialManualContext(
                    captured.OrderObject,
                    captured.ControllerObject,
                    out manualOrder,
                    out manualEvaluationCallback,
                    out manualContextDiagnostic))
            {
                liveRejections.Add($"{FormatCapturedOrderIdentity(captured)}: {manualContextDiagnostic}");
                continue;
            }

            var yuyukoManualBindingCaptured = false;
            object? yuyukoManualEvaluationCallback = null;
            var yuyukoManualBindingDiagnostic = "manual-binding=not-required";
            if (requiresYuyukoManualBinding
                && !TryResolveCapturedYuyukoPhase3ManualEvaluationBinding(
                    captured.OrderObject,
                    captured.ControllerObject,
                    out yuyukoManualBindingCaptured,
                    out yuyukoManualEvaluationCallback,
                    out yuyukoManualBindingDiagnostic))
            {
                liveRejections.Add($"{FormatCapturedOrderIdentity(captured)}: {yuyukoManualBindingDiagnostic}");
                continue;
            }

            return new RuntimeOrderMatch
            {
                Manager = manager,
                Controller = captured.ControllerObject,
                Order = captured.OrderObject,
                OrderLifecycleSequence = captured.OrderLifecycleSequence,
                ManualOrder = requiresYuumaSettlementManualContext
                    ? manualOrder
                    : requiresYuyukoManualBinding && yuyukoManualBindingCaptured,
                ManualEvaluationCallback = requiresYuumaSettlementManualContext
                    ? manualOrder ? manualEvaluationCallback : null
                    : requiresYuyukoManualBinding
                        ? yuyukoManualBindingCaptured ? yuyukoManualEvaluationCallback : null
                        : captured.ManualEvaluationCallback,
                YuyukoManualBindingResolved = requiresYuyukoManualBinding,
                YuyukoManualBindingCaptured = requiresYuyukoManualBinding && yuyukoManualBindingCaptured,
                Diagnostic = $"capturedCandidates={candidates.Count}, identity=({FormatCapturedOrderIdentity(captured)}), source={captured.CaptureSource}, capturedManual={captured.ManualOrder}, currentManual={manualOrder}, {manualContextDiagnostic}, {yuyukoManualBindingDiagnostic}",
            };
        }

        return new RuntimeOrderMatch
        {
            Diagnostic = $"requestIdentity=({FormatRequestOrderIdentity(request)}), capturedCandidates={candidates.Count}, capturedTotal={capturedOrders.Count}, captured=[{FormatCapturedOrderSummary(identityCandidates)}], liveRejected=[{string.Join("; ", liveRejections.Take(4))}]",
        };
    }

    /// <summary>按具体订单类型还原采集到的幽幽子手动评价绑定，区分“确认无绑定”与“绑定无法确认”。</summary>
    /// <remarks>返回 true 且 manualBindingCaptured=false 表示已知没有绑定；返回 false 时禁止据默认值走普通评价路线。</remarks>
    private static bool TryResolveCapturedYuyukoPhase3ManualEvaluationBinding(
        object order,
        object controller,
        out bool manualBindingCaptured,
        out object? manualEvaluationCallback,
        out string diagnostic)
    {
        manualBindingCaptured = false;
        manualEvaluationCallback = null;
        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            diagnostic = $"manual-binding=unresolved, orderType={resolution.Reason}";
            return false;
        }

        return resolution.Kind == RuntimeOrderKind.Special
            ? TryResolveCapturedYuyukoPhase3SpecialManualEvaluationBinding(
                resolution.ReadableOrder,
                controller,
                out manualBindingCaptured,
                out manualEvaluationCallback,
                out diagnostic)
            : TryResolveCapturedYuyukoPhase3NormalManualEvaluationBinding(
                resolution.ReadableOrder,
                controller,
                out manualBindingCaptured,
                out manualEvaluationCallback,
                out diagnostic);
    }

    /// <summary>仅合并同一订单及控制器原生身份的稀客采集；来源标记、绑定观测与回调身份任一冲突即失败。</summary>
    private static bool TryResolveCapturedYuyukoPhase3SpecialManualEvaluationBinding(
        object order,
        object controller,
        out bool manualBindingCaptured,
        out object? manualEvaluationCallback,
        out string diagnostic)
    {
        manualBindingCaptured = false;
        manualEvaluationCallback = null;
        if (!SpecialOrderRuntimeCapture.IsBusinessReady)
        {
            diagnostic = $"manual-binding=capture-not-ready, kind=SpecialOrder, {SpecialOrderRuntimeCapture.Status}";
            return false;
        }

        var capturedOrders = SpecialOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(6));
        var candidates = capturedOrders
            .Where(captured => captured.OrderObject != null
                && captured.ControllerObject != null
                && CompareObjectIdentity(captured.OrderObject, order) == RuntimeObjectIdentityComparison.Same
                && CompareObjectIdentity(captured.ControllerObject, controller) == RuntimeObjectIdentityComparison.Same)
            .OrderByDescending(captured => captured.CapturedAt)
            .ToList();
        if (candidates.Count == 0)
        {
            diagnostic = $"manual-binding=unresolved, kind=SpecialOrder, exactObjectCandidates=0, capturedTotal={capturedOrders.Count}";
            return false;
        }

        var invalid = candidates.FirstOrDefault(candidate =>
            candidate.ManualEvaluationBindingConflict
            || (candidate.ManualEvaluationBindingObserved
                ? candidate.ManualEvaluationBindingCallback == null
                    || !HasCaptureSource(candidate.CaptureSource, "ManualOrderSet")
                : candidate.ManualEvaluationBindingCallback != null
                    || HasCaptureSource(candidate.CaptureSource, "ManualOrderSet")));
        if (invalid != null)
        {
            diagnostic = $"manual-binding=invalid, kind=SpecialOrder, currentManual={invalid.ManualOrder}, observed={invalid.ManualEvaluationBindingObserved}, conflict={invalid.ManualEvaluationBindingConflict}, callback={(invalid.ManualEvaluationBindingCallback == null ? "missing" : "present")}, source={invalid.CaptureSource}";
            return false;
        }

        var manualCandidates = candidates.Where(candidate => candidate.ManualEvaluationBindingObserved).ToList();
        if (manualCandidates.Count > 0 && manualCandidates.Count != candidates.Count)
        {
            diagnostic = $"manual-binding=conflict, kind=SpecialOrder, manualCandidates={manualCandidates.Count}, exactObjectCandidates={candidates.Count}";
            return false;
        }

        if (manualCandidates.Count == 0)
        {
            diagnostic = $"manual-binding=absent, kind=SpecialOrder, exactObjectCandidates={candidates.Count}, source={candidates[0].CaptureSource}";
            return true;
        }

        var callback = manualCandidates[0].ManualEvaluationBindingCallback!;
        if (manualCandidates.Skip(1).Any(candidate =>
                CompareObjectIdentity(candidate.ManualEvaluationBindingCallback!, callback)
                    != RuntimeObjectIdentityComparison.Same))
        {
            diagnostic = $"manual-binding=conflict, kind=SpecialOrder, callbacks={manualCandidates.Count}";
            return false;
        }

        manualBindingCaptured = true;
        manualEvaluationCallback = callback;
        diagnostic = $"manual-binding=captured, kind=SpecialOrder, exactObjectCandidates={candidates.Count}, identity=({FormatCapturedOrderIdentity(manualCandidates[0])}), source={manualCandidates[0].CaptureSource}, callback={YuyukoChallengeEvaluationTracker.DescribeCallback(callback)}";
        return true;
    }

    /// <summary>对普通订单执行相同的绑定一致性检查；不能用最新一条有效记录覆盖同身份下已出现的冲突证据。</summary>
    private static bool TryResolveCapturedYuyukoPhase3NormalManualEvaluationBinding(
        object order,
        object controller,
        out bool manualBindingCaptured,
        out object? manualEvaluationCallback,
        out string diagnostic)
    {
        manualBindingCaptured = false;
        manualEvaluationCallback = null;
        if (!NormalOrderRuntimeCapture.IsBusinessReady)
        {
            diagnostic = $"manual-binding=capture-not-ready, kind=NormalOrder, {NormalOrderRuntimeCapture.Status}";
            return false;
        }

        var capturedOrders = NormalOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(6));
        var candidates = capturedOrders
            .Where(captured => captured.OrderObject != null
                && captured.ControllerObject != null
                && CompareObjectIdentity(captured.OrderObject, order) == RuntimeObjectIdentityComparison.Same
                && CompareObjectIdentity(captured.ControllerObject, controller) == RuntimeObjectIdentityComparison.Same)
            .OrderByDescending(captured => captured.CapturedAt)
            .ToList();
        if (candidates.Count == 0)
        {
            diagnostic = $"manual-binding=unresolved, kind=NormalOrder, exactObjectCandidates=0, capturedTotal={capturedOrders.Count}";
            return false;
        }

        var invalid = candidates.FirstOrDefault(candidate =>
            candidate.ManualEvaluationBindingConflict
            || (candidate.ManualEvaluationBindingObserved
                ? candidate.ManualEvaluationBindingCallback == null
                    || !HasCaptureSource(candidate.CaptureSource, "ManualOrderSet")
                : candidate.ManualEvaluationBindingCallback != null
                    || HasCaptureSource(candidate.CaptureSource, "ManualOrderSet")));
        if (invalid != null)
        {
            diagnostic = $"manual-binding=invalid, kind=NormalOrder, currentManual={invalid.ManualOrder}, observed={invalid.ManualEvaluationBindingObserved}, conflict={invalid.ManualEvaluationBindingConflict}, callback={(invalid.ManualEvaluationBindingCallback == null ? "missing" : "present")}, source={invalid.CaptureSource}";
            return false;
        }

        var manualCandidates = candidates.Where(candidate => candidate.ManualEvaluationBindingObserved).ToList();
        if (manualCandidates.Count > 0 && manualCandidates.Count != candidates.Count)
        {
            diagnostic = $"manual-binding=conflict, kind=NormalOrder, manualCandidates={manualCandidates.Count}, exactObjectCandidates={candidates.Count}";
            return false;
        }

        if (manualCandidates.Count == 0)
        {
            diagnostic = $"manual-binding=absent, kind=NormalOrder, exactObjectCandidates={candidates.Count}, source={candidates[0].CaptureSource}";
            return true;
        }

        var callback = manualCandidates[0].ManualEvaluationBindingCallback!;
        if (manualCandidates.Skip(1).Any(candidate =>
                CompareObjectIdentity(candidate.ManualEvaluationBindingCallback!, callback)
                    != RuntimeObjectIdentityComparison.Same))
        {
            diagnostic = $"manual-binding=conflict, kind=NormalOrder, callbacks={manualCandidates.Count}";
            return false;
        }

        manualBindingCaptured = true;
        manualEvaluationCallback = callback;
        diagnostic = $"manual-binding=captured, kind=NormalOrder, exactObjectCandidates={candidates.Count}, desk={manualCandidates[0].DeskCode + 1}, runtimeKey={manualCandidates[0].RuntimeKey}, source={manualCandidates[0].CaptureSource}, callback={YuyukoChallengeEvaluationTracker.DescribeCallback(callback)}";
        return true;
    }

    /// <summary>先读取订单当前手动标记；只有手动订单才要求同一对象采集中存在设置来源与非空评价回调。</summary>
    private static bool TryResolveSpecialManualContext(
        object order,
        object controller,
        out bool manualOrder,
        out object? manualEvaluationCallback,
        out string diagnostic)
    {
        manualEvaluationCallback = null;
        if (!TryReadExactManualOrder(order, out manualOrder, out var readDiagnostic))
        {
            diagnostic = $"manual=unavailable, {readDiagnostic}";
            return false;
        }

        if (!manualOrder)
        {
            diagnostic = "manual=false, manualCallback=not-required";
            return true;
        }

        if (!SpecialOrderRuntimeCapture.IsBusinessReady)
        {
            diagnostic = $"manual=true, manualCallback=capture-not-ready, {SpecialOrderRuntimeCapture.Status}";
            return false;
        }

        var capturedOrders = SpecialOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(6));
        var candidates = capturedOrders
            .Where(captured => captured.ManualOrder
                && captured.OrderObject != null
                && captured.ControllerObject != null
                && CompareObjectIdentity(captured.OrderObject, order) == RuntimeObjectIdentityComparison.Same
                && CompareObjectIdentity(captured.ControllerObject, controller) == RuntimeObjectIdentityComparison.Same)
            .OrderByDescending(captured => captured.CapturedAt)
            .ToList();
        var callbackCandidate = candidates.FirstOrDefault(candidate =>
            candidate.ManualEvaluationCallback != null
            && HasCaptureSource(candidate.CaptureSource, "ManualOrderSet"));
        if (callbackCandidate == null)
        {
            diagnostic = $"manual=true, manualCallback=missing, exactObjectCandidates={candidates.Count}, capturedTotal={capturedOrders.Count}";
            return false;
        }

        manualEvaluationCallback = callbackCandidate.ManualEvaluationCallback;
        diagnostic = $"manual=true, manualCallback=captured, exactObjectCandidates={candidates.Count}, identity=({FormatCapturedOrderIdentity(callbackCandidate)}), source={callbackCandidate.CaptureSource}, callback={YuyukoChallengeEvaluationTracker.DescribeCallback(manualEvaluationCallback)}";
        return true;
    }

    /// <summary>恢复普通订单的当前手动上下文；非手动状态无需回调，手动状态缺少控制器或采集证据则拒绝。</summary>
    private static bool TryResolveNormalManualContext(
        object order,
        object? controller,
        out bool manualOrder,
        out object? manualEvaluationCallback,
        out string diagnostic)
    {
        manualEvaluationCallback = null;
        if (!TryReadExactManualOrder(order, out manualOrder, out var readDiagnostic))
        {
            diagnostic = $"manual=unavailable, {readDiagnostic}";
            return false;
        }

        if (!manualOrder)
        {
            diagnostic = "manual=false, manualCallback=not-required";
            return true;
        }

        if (controller == null)
        {
            diagnostic = "manual=true, controller=missing, manualCallback=unresolved";
            return false;
        }

        if (!NormalOrderRuntimeCapture.IsBusinessReady)
        {
            diagnostic = $"manual=true, manualCallback=capture-not-ready, {NormalOrderRuntimeCapture.Status}";
            return false;
        }

        var capturedOrders = NormalOrderRuntimeCapture.Snapshot(TimeSpan.FromHours(6));
        var candidates = capturedOrders
            .Where(captured => captured.ManualOrder
                && captured.OrderObject != null
                && captured.ControllerObject != null
                && CompareObjectIdentity(captured.OrderObject, order) == RuntimeObjectIdentityComparison.Same
                && CompareObjectIdentity(captured.ControllerObject, controller) == RuntimeObjectIdentityComparison.Same)
            .OrderByDescending(captured => captured.CapturedAt)
            .ToList();
        var callbackCandidate = candidates.FirstOrDefault(candidate =>
            candidate.ManualEvaluationCallback != null
            && HasCaptureSource(candidate.CaptureSource, "ManualOrderSet"));
        if (callbackCandidate == null)
        {
            diagnostic = $"manual=true, manualCallback=missing, exactObjectCandidates={candidates.Count}, capturedTotal={capturedOrders.Count}";
            return false;
        }

        manualEvaluationCallback = callbackCandidate.ManualEvaluationCallback;
        diagnostic = $"manual=true, manualCallback=captured, exactObjectCandidates={candidates.Count}, source={callbackCandidate.CaptureSource}";
        return true;
    }

    /// <summary>沿继承链读取首个声明的布尔手动标记，拒绝同名非布尔属性；读取失败不能降级为普通订单。</summary>
    private static bool TryReadExactManualOrder(
        object order,
        out bool manualOrder,
        out string diagnostic)
    {
        manualOrder = false;
        const BindingFlags flags = BindingFlags.Public
            | BindingFlags.NonPublic
            | BindingFlags.Instance
            | BindingFlags.DeclaredOnly;

        for (var type = order.GetType(); type != null; type = type.BaseType)
        {
            var property = type.GetProperty("ManualOrder", flags);
            if (property == null) continue;
            if (property.PropertyType != typeof(bool))
            {
                diagnostic = $"OrderBase.ManualOrder type={property.PropertyType.FullName}";
                return false;
            }

            try
            {
                if (property.GetValue(order) is not bool value)
                {
                    diagnostic = "OrderBase.ManualOrder value is not System.Boolean";
                    return false;
                }

                manualOrder = value;
                diagnostic = "OrderBase.ManualOrder=read";
                return true;
            }
            catch (Exception ex)
            {
                diagnostic = $"OrderBase.ManualOrder read failed: {ex.GetBaseException().Message}";
                return false;
            }
        }

        diagnostic = "OrderBase.ManualOrder property missing";
        return false;
    }

    private static bool HasCaptureSource(string captureSource, string expectedSource)
    {
        return captureSource
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(expectedSource, StringComparer.Ordinal);
    }

    /// <summary>先用采集条件为候选排序，再逐项验证当前归属和请求条件；评分本身不产生执行许可。</summary>
    private static RuntimeOrderMatch FindCapturedRuntimeNormalOrder(
        OrderPreparationRequest request,
        object manager,
        RuntimeOrderLookupPurpose purpose)
    {
        if (!NormalOrderRuntimeCapture.IsBusinessReady)
        {
            return new RuntimeOrderMatch
            {
                Diagnostic = $"normal capture not ready: {NormalOrderRuntimeCapture.Status}",
            };
        }

        IReadOnlyList<CapturedRuntimeNormalOrder> capturedOrders;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.lookup.normalCandidates"))
            capturedOrders = NormalOrderRuntimeCapture.SnapshotForLifecycle(request.OrderLifecycleSequence, TimeSpan.FromHours(6));
        // 采集索引按生命周期查询时通常只有一项。先做相同评分，再执行完整现场校验；
        // 空项和单项均无需构造用于多候选排序的闭包、候选列表及 LINQ 泛型比较器。
        int candidateCount = 0;
        RuntimeOrderMatch? match = null;
        if (capturedOrders.Count == 1)
        {
            var captured = capturedOrders[0];
            var score = ScoreCapturedNormalOrder(captured, request);
            if (score > 0)
            {
                candidateCount = 1;
                match = MatchLiveNormalCandidate(captured, request, manager, purpose, score, candidateCount);
            }
        }
        else if (capturedOrders.Count > 1)
        {
            match = FindRankedNormalCandidate(capturedOrders, request, manager, purpose, out candidateCount);
        }

        return match ?? new RuntimeOrderMatch
        {
            Diagnostic = $"normalCapturedCandidates={candidateCount}, normalCapturedTotal={capturedOrders.Count}, normalCaptured=[{FormatCapturedNormalOrderSummary(capturedOrders)}]",
        };
    }

    /// <summary>兼容未指定生命周期或一个生命周期含多项的快照，保留原有稳定排序和逐项失配回退。</summary>
    private static RuntimeOrderMatch? FindRankedNormalCandidate(IReadOnlyList<CapturedRuntimeNormalOrder> capturedOrders,
        OrderPreparationRequest request, object manager, RuntimeOrderLookupPurpose purpose, out int candidateCount)
    {
        var candidates = capturedOrders
            .Select(captured => new
            {
                Order = captured,
                Score = ScoreCapturedNormalOrder(captured, request),
            })
            .Where(candidate => candidate.Score > 0)
            .OrderByDescending(candidate => candidate.Score)
            .ThenBy(candidate => candidate.Order.FirstCapturedAt)
            .ThenBy(candidate => candidate.Order.CapturedAt)
            .ToList();
        candidateCount = candidates.Count;
        foreach (var candidate in candidates)
        {
            var match = MatchLiveNormalCandidate(candidate.Order, request, manager, purpose, candidate.Score, candidateCount);
            if (match != null) return match;
        }
        return null;
    }

    /// <summary>在当前主线程复核同一订单、控制器、客人请求及特殊经营回调。失败后允许尝试下一候选。</summary>
    private static RuntimeOrderMatch? MatchLiveNormalCandidate(CapturedRuntimeNormalOrder captured,
        OrderPreparationRequest request, object manager, RuntimeOrderLookupPurpose purpose, int score, int candidateCount)
    {
        using var liveTiming = RuntimePerformanceDiagnostics.MeasureStage("action.lookup.normalLive");
        if (captured.OrderObject == null || captured.ControllerObject == null) return null;

        var requiresYuumaSettlementManualContext = purpose == RuntimeOrderLookupPurpose.YuumaSettlement;
        var requiresYuyukoManualBinding = purpose == RuntimeOrderLookupPurpose.NativeEvaluation
            && RequiresLiveYuyukoPhase3BossController(request);
        try
        {
            var currentOrder = TryInvokeInstanceValue(captured.ControllerObject, "PeekOrders");
            var ownedByController = currentOrder != null
                && CompareObjectIdentity(currentOrder, captured.OrderObject)
                    == RuntimeObjectIdentityComparison.Same;
            if (!ownedByController) return null;
        }
        catch
        {
            return null;
        }

        try
        {
            if (!IsMatchingNormalOrder(captured.OrderObject, request, captured.ControllerObject)) return null;
        }
        catch
        {
            return null;
        }

        var manualOrder = false;
        object? manualEvaluationCallback = null;
        var manualContextDiagnostic = "manual-context=not-required";
        if (requiresYuumaSettlementManualContext
            && !TryResolveNormalManualContext(
                captured.OrderObject,
                captured.ControllerObject,
                out manualOrder,
                out manualEvaluationCallback,
                out manualContextDiagnostic))
        {
            return null;
        }

        var yuyukoManualBindingCaptured = false;
        object? yuyukoManualEvaluationCallback = null;
        var yuyukoManualBindingDiagnostic = "manual-binding=not-required";
        if (requiresYuyukoManualBinding
            && !TryResolveCapturedYuyukoPhase3ManualEvaluationBinding(
                captured.OrderObject,
                captured.ControllerObject,
                out yuyukoManualBindingCaptured,
                out yuyukoManualEvaluationCallback,
                out yuyukoManualBindingDiagnostic))
        {
            return null;
        }

        return new RuntimeOrderMatch
        {
            Manager = manager,
            Controller = captured.ControllerObject,
            Order = captured.OrderObject,
            OrderLifecycleSequence = captured.OrderLifecycleSequence,
            ManualOrder = requiresYuumaSettlementManualContext
                ? manualOrder
                : requiresYuyukoManualBinding && yuyukoManualBindingCaptured,
            ManualEvaluationCallback = requiresYuumaSettlementManualContext
                ? manualOrder ? manualEvaluationCallback : null
                : requiresYuyukoManualBinding && yuyukoManualBindingCaptured
                    ? yuyukoManualEvaluationCallback
                    : null,
            YuyukoManualBindingResolved = requiresYuyukoManualBinding,
            YuyukoManualBindingCaptured = requiresYuyukoManualBinding && yuyukoManualBindingCaptured,
            Diagnostic = $"normalCapturedCandidates={candidateCount}, score={score}, source={captured.CaptureSource}, capturedManual={captured.ManualOrder}, currentManual={manualOrder}, {manualContextDiagnostic}, {yuyukoManualBindingDiagnostic}",
        };
    }

    /// <summary>生命周期不符直接排除，其余已知条件累计权重并要求最低分；该分数仅用于候选筛选与排序。</summary>
    private static int ScoreCapturedNormalOrder(CapturedRuntimeNormalOrder captured, OrderPreparationRequest request)
    {
        if (captured.OrderObject == null
            || captured.ControllerObject == null
            || !RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                request.OrderLifecycleSequence,
                captured.OrderLifecycleSequence))
        {
            return 0;
        }

        var score = 0;
        if (!string.IsNullOrWhiteSpace(request.OrderKey) && !string.IsNullOrWhiteSpace(captured.RuntimeKey))
        {
            score += string.Equals(request.OrderKey, captured.RuntimeKey, StringComparison.Ordinal) ? 32 : -12;
        }

        if (request.DeskCode >= 0 && captured.DeskCode >= 0)
        {
            score += request.DeskCode == captured.DeskCode ? 12 : -8;
        }

        var matchFoodId = GetNormalMatchFoodId(request);
        var matchBeverageId = GetNormalMatchBeverageId(request);
        if (matchFoodId >= 0 && captured.FoodId >= 0)
        {
            score += matchFoodId == captured.FoodId ? 8 : -4;
        }

        if (matchBeverageId >= 0 && captured.BeverageId >= 0)
        {
            score += matchBeverageId == captured.BeverageId ? 8 : -4;
        }

        return score >= 16 ? score : 0;
    }

    private static string FormatCapturedNormalOrderSummary(IReadOnlyList<CapturedRuntimeNormalOrder> capturedOrders)
    {
        if (capturedOrders.Count == 0) return "";

        var items = capturedOrders
            .Take(4)
            .Select(order => $"desk={order.DeskCode + 1},guest={order.GuestName},food={order.FoodId},bev={order.BeverageId},source={order.CaptureSource},manual={order.ManualOrder},manualCallback={(order.ManualEvaluationCallback == null ? "no" : "yes")},obj={(order.OrderObject == null ? "no" : "yes")}/{(order.ControllerObject == null ? "no" : "yes")}")
            .ToArray();
        var suffix = capturedOrders.Count > items.Length ? $" ... total={capturedOrders.Count}" : "";
        return string.Join("; ", items) + suffix;
    }

    private static bool TryMatchCapturedOrderIdentity(
        CapturedRuntimeSpecialOrder captured,
        OrderPreparationRequest request,
        out string rejectReason)
    {
        if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                request.OrderLifecycleSequence,
                captured.OrderLifecycleSequence))
        {
            rejectReason = "request lifecycle does not match captured order: "
                + $"requested={request.OrderLifecycleSequence}; captured={captured.OrderLifecycleSequence}";
            return false;
        }

        return RareOrderIdentityMatcher.Matches(
            BuildRequestOrderIdentity(request),
            new RareOrderIdentity(
                captured.DeskCode >= 0 ? captured.DeskCode : null,
                captured.GuestId,
                captured.FoodTagId,
                captured.BeverageTagId),
            out rejectReason);
    }

    private static bool TryMatchLiveSpecialOrderIdentity(
        object order,
        object controller,
        OrderPreparationRequest request,
        out string rejectReason)
    {
        if (!TryBuildLiveSpecialOrderIdentity(order, controller, out var candidate, out rejectReason))
        {
            return false;
        }

        return RareOrderIdentityMatcher.Matches(
            BuildRequestOrderIdentity(request),
            candidate,
            out rejectReason);
    }

    private static bool TryBuildLiveSpecialOrderIdentity(
        object order,
        object controller,
        out RareOrderIdentity identity,
        out string rejectReason)
    {
        if (!TryResolveRuntimeOrder(
                order,
                RuntimeOrderKind.Special,
                out var readableOrder,
                out rejectReason))
        {
            identity = default;
            return false;
        }
        var orderDeskCode = TryReadInt(
            ReadMember(readableOrder, "DeskCode") ?? TryInvokeInstanceValue(readableOrder, "get_DeskCode"));
        var controllerDeskCode = TryReadInt(
            ReadMember(controller, "DeskCode") ?? TryInvokeInstanceValue(controller, "get_DeskCode"));
        if (orderDeskCode.HasValue
            && controllerDeskCode.HasValue
            && orderDeskCode.Value != controllerDeskCode.Value)
        {
            identity = default;
            rejectReason = $"order/controller desk conflict order={orderDeskCode.Value}, controller={controllerDeskCode.Value}";
            return false;
        }

        var orderGuestId = TryReadGuestId(
            ReadMember(readableOrder, "SpecialGuests") ?? TryInvokeInstanceValue(readableOrder, "get_SpecialGuests"));
        var controllerGuestId = TryReadGuestId(
            ReadMember(controller, "SpecialGuest")
                ?? TryInvokeInstanceValue(controller, "get_SpecialGuest")
                ?? ReadMember(controller, "OrderingGuest")
                ?? TryInvokeInstanceValue(controller, "get_OrderingGuest"));

        identity = new RareOrderIdentity(
            orderDeskCode ?? controllerDeskCode,
            orderGuestId ?? controllerGuestId,
            TryReadSpecialOrderTagId(readableOrder, isFood: true),
            TryReadSpecialOrderTagId(readableOrder, isFood: false));
        rejectReason = "";
        return true;
    }

    private static int? TryReadSpecialOrderTagId(object order, bool isFood)
    {
        var memberName = isFood ? "RequestFoodTag" : "RequestBeverageTag";
        var raw = ReadMember(order, memberName) ?? TryInvokeInstanceValue(order, $"get_{memberName}");
        return TryReadInt(raw);
    }

    private static int? TryReadGuestId(object? guest)
    {
        if (guest == null) return null;
        return TryReadInt(
            TryInvokeInstanceValue(guest, "get_Id")
                ?? ReadMember(guest, "Id"));
    }

    private static int? TryReadInt(object? value)
    {
        if (value == null) return null;
        try
        {
            if (value is int number) return number;
            if (value is Enum enumValue) return Convert.ToInt32(enumValue);
            if (value is IConvertible convertible) return Convert.ToInt32(convertible);
            return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    private static RareOrderIdentity BuildRequestOrderIdentity(OrderPreparationRequest request)
    {
        return new RareOrderIdentity(
            request.DeskCode >= 0 ? request.DeskCode : null,
            request.RuntimeGuestId,
            request.FoodTagId,
            request.BeverageTagId);
    }

    private static string FormatRequestOrderIdentity(OrderPreparationRequest request)
    {
        return $"{RareOrderIdentityMatcher.Format(BuildRequestOrderIdentity(request))}, lifecycle={request.OrderLifecycleSequence}";
    }

    private static string FormatCapturedOrderIdentity(CapturedRuntimeSpecialOrder captured)
    {
        return RareOrderIdentityMatcher.Format(new RareOrderIdentity(
            captured.DeskCode >= 0 ? captured.DeskCode : null,
            captured.GuestId,
            captured.FoodTagId,
            captured.BeverageTagId));
    }

    private static string FormatCapturedOrderSummary(IReadOnlyList<CapturedOrderIdentityEvaluation> capturedOrders)
    {
        if (capturedOrders.Count == 0) return "";

        var items = capturedOrders
            .Take(4)
            .Select(candidate =>
            {
                var order = candidate.Order;
                return $"identity=({FormatCapturedOrderIdentity(order)}),match={(candidate.Matched ? "yes" : "no")},reason={candidate.RejectReason},source={order.CaptureSource},obj={(order.OrderObject == null ? "no" : "yes")}/{(order.ControllerObject == null ? "no" : "yes")},manual={order.ManualOrder},manualCallback={(order.ManualEvaluationCallback == null ? "no" : "yes")}";
            })
            .ToArray();
        var suffix = capturedOrders.Count > items.Length ? $" ... total={capturedOrders.Count}" : "";
        return string.Join("; ", items) + suffix;
    }

    /// <summary>重读完成状态及控制器当前订单身份；配送拒绝已满足订单，完成检查和原生评价可继续检查已满足订单。</summary>
    private static bool IsCapturedSpecialOrderLive(
        CapturedRuntimeSpecialOrder captured,
        OrderPreparationRequest request,
        RuntimeOrderLookupPurpose purpose,
        out string rejectReason)
    {
        var orderObject = captured.OrderObject;
        var controllerObject = captured.ControllerObject;
        var fulfilledValue = orderObject == null
            ? null
            : TryInvokeInstanceValue(orderObject, "get_IsFullfilled")
                ?? ReadMember(orderObject, "IsFullfilled");
        bool? fulfilled = fulfilledValue == null ? null : ReadBool(fulfilledValue);
        var ownedByController = false;

        if (orderObject != null && controllerObject != null)
        {
            try
            {
                var currentOrder = TryInvokeInstanceValue(controllerObject, "PeekOrders");
                ownedByController = currentOrder != null
                    && CompareObjectIdentity(currentOrder, orderObject) == RuntimeObjectIdentityComparison.Same;
            }
            catch (Exception ex)
            {
                rejectReason = $"captured current controller order unreadable: {ex.GetType().Name}";
                return false;
            }
        }

        if (!RareOrderIdentityMatcher.IsExecutableCapturedOrder(
                orderObject != null,
                controllerObject != null,
                fulfilled,
                ownedByController,
                allowFulfilled: purpose != RuntimeOrderLookupPurpose.Delivery,
                out rejectReason))
        {
            return false;
        }

        return IsMatchingSpecialOrder(orderObject!, controllerObject!, request, purpose, out rejectReason);
    }

    private static IEnumerable<object> EnumerateGuestControllers(object manager)
    {
        var seen = new HashSet<nint>();
        foreach (var name in new[]
                 {
                     "AllPresentedGuestGroupController",
                     "AllGuestInDeskController",
                     "AllGuestsControllersInDesk",
                     "CanPlayerRepellGuest",
                     "ManualDesksDic",
                 })
        {
            foreach (var item in ReadObjectEnumerable(ReadMember(manager, name)))
            {
                object? controller;
                nint pointer;
                try
                {
                    controller = NormalizeDictionaryItem(item);
                    if (controller == null) continue;
                    pointer = ReadObjectPointer(controller);
                }
                catch
                {
                    continue;
                }

                if (!seen.Add(pointer)) continue;
                yield return controller;
            }
        }

        foreach (var controller in EnumerateManualControlledGuestControllers())
        {
            nint pointer;
            try
            {
                pointer = ReadObjectPointer(controller);
            }
            catch
            {
                continue;
            }

            if (!seen.Add(pointer)) continue;
            yield return controller;
        }
    }

    private static IEnumerable<object> EnumerateManualControlledGuestControllers()
    {
        var director = GetSingletonInstance(NightSceneDirectorTypeName);
        if (director == null) yield break;

        foreach (var item in ReadObjectEnumerable(ReadMember(director, "controlledGuest")))
        {
            object? controller;
            try
            {
                controller = NormalizeDictionaryItem(item);
            }
            catch
            {
                continue;
            }

            if (controller != null) yield return controller;
        }
    }

    private static IEnumerable<object> EnumerateControllerOrders(object controller)
    {
        var peekOrder = TryInvokeInstanceValue(controller, "PeekOrders");
        if (peekOrder != null) yield return peekOrder;
    }

    private static object? NormalizeDictionaryItem(object item)
    {
        return ReadMember(item, "Value") ?? item;
    }

    private static bool IsMatchingSpecialOrder(
        object order,
        object controller,
        OrderPreparationRequest request,
        RuntimeOrderLookupPurpose purpose,
        out string rejectReason)
    {
        if (!TryResolveRuntimeOrder(
                order,
                RuntimeOrderKind.Special,
                out var readableOrder,
                out rejectReason))
        {
            return false;
        }

        if (!IsSpecialBusinessOrderAllowedForRequest(readableOrder, controller, request, out rejectReason))
        {
            return false;
        }

        var fulfilledValue = TryInvokeInstanceValue(readableOrder, "get_IsFullfilled") ?? ReadMember(readableOrder, "IsFullfilled");
        if (fulfilledValue == null)
        {
            rejectReason = "fulfilled state missing";
            return false;
        }

        if (ReadBool(fulfilledValue) && purpose == RuntimeOrderLookupPurpose.Delivery)
        {
            rejectReason = "order fulfilled";
            return false;
        }

        return TryMatchLiveSpecialOrderIdentity(readableOrder, controller, request, out rejectReason);
    }

    /// <summary>重新分类当前对象并核对请求角色；瑞灵校验角色配对，尤魔额外要求双方都指向经验证的 Boss 身份。</summary>
    private static bool IsSpecialBusinessOrderAllowedForRequest(
        object order,
        object? controller,
        OrderPreparationRequest request,
        out string rejectReason)
    {
        var classification = SpecialBusinessOrderClassifier.Classify(
            order,
            controller,
            "RuntimeOrderPreparationService");
        if (!TryValidateMizuchiRolePair(
                request,
                classification,
                "request-order-match",
                order,
                controller,
                request.OrderLifecycleSequence,
                out rejectReason))
        {
            return false;
        }

        if (!classification.AutomationAllowed)
        {
            rejectReason = classification.AutomationBlockReason.Length > 0
                ? classification.AutomationBlockReason
                : $"special business role {classification.Role} blocked automation";
            return false;
        }

        var requestIsYuumaBoss = IsYuumaBossRequest(request);
        var candidateIsYuumaBoss = string.Equals(
            classification.Role,
            SpecialBusinessOrderRoles.YuumaBoss,
            StringComparison.Ordinal);
        if (requestIsYuumaBoss != candidateIsYuumaBoss)
        {
            rejectReason = $"Yuuma role mismatch request={request.SpecialBusinessRole}; candidate={classification.Role}";
            return false;
        }

        if (candidateIsYuumaBoss)
        {
            var identity = YuumaChallengeOrderIdentity.Read(order, controller);
            if (!identity.Verified
                || identity.OrderGuestId != SpecialBusinessGuestIds.YuumaBoss
                || identity.ControllerGuestId != SpecialBusinessGuestIds.YuumaBoss)
            {
                rejectReason = $"Yuuma identity recheck failed: {identity.Reason}; order={identity.OrderGuestId}; controller={identity.ControllerGuestId}";
                return false;
            }
        }

        rejectReason = "";
        return true;
    }

    /// <summary>为第三阶段评价要求订单已满足、覆写回调存在，并核对请求中指定的实际已上菜品与酒水身份。</summary>
    private static bool IsMatchingYuyukoPhase3EvaluationOrder(
        object order,
        object controller,
        OrderPreparationRequest request,
        out string rejectReason)
    {
        if (!TryResolveRuntimeOrder(
                order,
                RuntimeOrderKind.Special,
                out var readableOrder,
                out rejectReason))
        {
            return false;
        }

        if (!TryMatchLiveSpecialOrderIdentity(readableOrder, controller, request, out rejectReason))
        {
            return false;
        }

        var fulfilledValue = TryInvokeInstanceValue(readableOrder, "get_IsFullfilled") ?? ReadMember(readableOrder, "IsFullfilled");
        if (fulfilledValue == null)
        {
            rejectReason = "fulfilled state missing";
            return false;
        }

        if (!ReadBool(fulfilledValue))
        {
            rejectReason = "order not fulfilled";
            return false;
        }

        var evaluationCallback = ReadControllerCallback(controller, "OverrideEvaluationCallback");
        if (evaluationCallback == null)
        {
            rejectReason = "OverrideEvaluationCallback missing";
            return false;
        }

        var servedFood = ReadOrderServedFood(order);
        if (!ServedYuyukoPhase3TargetMatches(servedFood, sellableType: 0, request.FoodId, "food", out rejectReason))
        {
            return false;
        }

        var servedBeverage = ReadOrderServedBeverage(order);
        if (!ServedYuyukoPhase3TargetMatches(servedBeverage, sellableType: 1, request.BeverageId, "beverage", out rejectReason))
        {
            return false;
        }

        var servedFoodLevel = ReadSellableLevel(servedFood);
        var servedBeverageLevel = ReadSellableLevel(servedBeverage);
        var levelSum = servedFoodLevel >= 0 && servedBeverageLevel >= 0
            ? (servedFoodLevel + servedBeverageLevel).ToString()
            : "";
        _ = TryBuildLiveSpecialOrderIdentity(order, controller, out var matchedIdentity, out _);
        rejectReason = $"yuyuko phase3 evaluation signature matched; identity=({RareOrderIdentityMatcher.Format(matchedIdentity)}); callback=present; fulfilled=True; servedFood={FormatYuyukoServedTarget(servedFood)}; servedBeverage={FormatYuyukoServedTarget(servedBeverage)}; servedLevelSum={levelSum}";
        return true;
    }

    /// <summary>仅对非负 expectedId 执行已上物品的种类及编号校验；负值表示本请求未指定这一侧目标。</summary>
    private static bool ServedYuyukoPhase3TargetMatches(
        object? sellable,
        int sellableType,
        int expectedId,
        string label,
        out string rejectReason)
    {
        rejectReason = "";
        if (expectedId < 0)
        {
            return true;
        }

        if (sellable == null)
        {
            rejectReason = $"served {label} missing";
            return false;
        }

        if (!TryReadSellableIdentity(sellable, out var actualType, out var actualId))
        {
            rejectReason = $"served {label} identity unavailable";
            return false;
        }

        if (actualType != sellableType || actualId != expectedId)
        {
            rejectReason = $"served {label} mismatch actual={actualType}/{actualId}, expected={sellableType}/{expectedId}";
            return false;
        }

        return true;
    }

    private static string FormatYuyukoServedTarget(object? sellable)
    {
        if (sellable == null) return "null";
        return TryReadSellableIdentity(sellable, out var sellableType, out var id)
            ? $"{sellableType}/{id}"
            : SpecialBusinessDiagnostics.DescribeObject(sellable);
    }

    /// <summary>以经营代次、具体订单类型及双方原生地址查找活动生命周期，读取前后再次确认经营代次未变化。</summary>
    /// <remarks>失败输出 0 表示没有可用生命周期，不能用来授权后续写入。</remarks>
    private static bool TryCaptureRuntimeOrderLifecycle(
        object? order,
        object? controller,
        out long lifecycleSequence,
        out string diagnostic)
    {
        lifecycleSequence = 0;
        var lifecycleBefore = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleBefore.IsActive || lifecycleBefore.Generation <= 0)
        {
            diagnostic = "night-business lifecycle is not active";
            return false;
        }

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            diagnostic = $"exact concrete order kind unavailable: {resolution.Reason}";
            return false;
        }

        if (controller == null
            || !TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer)
            || !TryReadNativeObjectPointer(controller, out var controllerPointer))
        {
            diagnostic = "exact order/controller native identity unavailable";
            return false;
        }

        if (!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                lifecycleBefore.Generation,
                resolution.Kind,
                orderPointer,
                controllerPointer,
                out lifecycleSequence))
        {
            diagnostic = "exact order/controller identity has no active lifecycle";
            return false;
        }

        var lifecycleAfter = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleAfter.IsActive || lifecycleAfter.Generation != lifecycleBefore.Generation)
        {
            lifecycleSequence = 0;
            diagnostic = "night-business generation changed while capturing order lifecycle";
            return false;
        }

        diagnostic = $"orderLifecycle={lifecycleSequence}";
        return true;
    }

    private static bool TryResolveRuntimeOrder(
        object? order,
        RuntimeOrderKind expectedKind,
        out object readableOrder,
        out string rejectReason)
    {
        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            readableOrder = null!;
            rejectReason = resolution.Reason;
            return false;
        }

        if (resolution.Kind != expectedKind)
        {
            readableOrder = null!;
            rejectReason = $"exact concrete type is {resolution.KindName}, expected {expectedKind}Order";
            return false;
        }

        readableOrder = resolution.ReadableOrder;
        rejectReason = "";
        return true;
    }

    /// <summary>当前查找调用中的借用运行时对象与生命周期证据；诊断文本不替代 Order、Controller 及代次检查。</summary>
    private sealed class RuntimeOrderMatch
    {
        public object? Manager { get; init; }
        public object? Controller { get; init; }
        public object? Order { get; init; }
        public long OrderLifecycleSequence { get; init; }
        public bool ManualOrder { get; init; }
        public object? ManualEvaluationCallback { get; init; }
        public bool YuyukoManualBindingResolved { get; init; }
        public bool YuyukoManualBindingCaptured { get; init; }
        public string Diagnostic { get; init; } = "";
    }

    private sealed class CapturedOrderIdentityEvaluation
    {
        public CapturedRuntimeSpecialOrder Order { get; init; } = null!;
        public bool Matched { get; init; }
        public string RejectReason { get; init; } = "";
    }
}
