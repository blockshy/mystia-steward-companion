using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save.SpecialBusiness;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在游戏运行时执行订单准备、自动送达酒水、自动开火、出锅直送和上菜评价。
/// </summary>
/// <remarks>
/// 本服务只应由 Unity 主线程调用。入口请求来自本地 API，但实际执行由 <c>StewardOverlayController</c>
/// 调度回游戏线程，以避免后台 HTTP 线程直接访问 IL2CPP 对象造成崩溃或状态竞争。
/// </remarks>
internal static partial class RuntimeOrderPreparationService
{
    // 三个固定首动作标记只在主线程按经营代次更新，不持有订单/游戏对象。
    private static long _firstNormalActionGeneration = -1;
    private static long _firstRareActionGeneration = -1;
    private static long _firstCollectionGeneration = -1;

    private static RuntimePerformanceDiagnostics.StageScope MeasureFirstAction(ref long observedGeneration, string key)
    {
        var generation = RuntimeNightBusinessLifecycle.Generation;
        if (observedGeneration == generation) return default;
        observedGeneration = generation;
        return RuntimePerformanceDiagnostics.MeasureStage(key);
    }
    private const string DataBaseCoreTypeName = "GameData.Core.Collections.DataBaseCore";
    private const string DataBaseLanguageTypeName = "GameData.CoreLanguage.Collections.DataBaseLanguage";
    private const string IzakayaConfigureTypeName = "GameData.RunTime.NightSceneUtility.IzakayaConfigure";
    private const string RuntimeStorageTypeName = "GameData.RunTime.Common.RunTimeStorage";
    private const string TileManagerTypeName = "NightScene.Tiles.TileManager";
    private const string PartnerManagerTypeName = "NightScene.PartnerUtility.PartnerManager";
    private const string CookSystemManagerTypeName = "NightScene.CookingUtility.CookSystemManager";
    private const string QteRewardManagerTypeName = "NightScene.CookingUtility.QTERewardManager";
    private const string GuestsManagerTypeName = "NightScene.GuestManagementUtility.GuestsManager";
    private const string NightSceneDirectorTypeName = "NightScene.NightSceneDirector";
    private const string OrderControllerTypeName = "Night.UI.HUD.Ordering.OrderController";
    private const string SellablePropertyHelperTypeName = "GameData.Core.Collections.SellablePropertyHelper";
    private const string MatchedCookComboTypeName = "NightScene.UI.CookingUtility.WorkSceneCookingSelectionPannel+MatchedCookCombo";
    // 游戏料理最多只能携带五个食材槽位，重复材料也会占用多个槽位。
    private const int MaxFoodIngredientCount = 5;
    private static readonly object AutomationCookingJobLock = new();
    // Each job owns one exact SetCook generation. No operation may touch a later generation on the same cooker.
    private static readonly List<AutomationCookingJob> AutomationCookingJobs = new();
    private static readonly List<AutomationRuntimeEvent> AutomationRuntimeEvents = new();
    private static readonly AutomationSafetyBarrierRegistry UnresolvedAutomationSafetyBarriers = new();
    private static readonly string AutomationRuntimeSessionId = Guid.NewGuid().ToString("N");
    private const int MaxAutomationRuntimeEvents = 64;
    private static long AutomationRuntimeEventSequence;
    private static long AutomationCookingJobSequence;
    private static readonly TimeSpan CookingDeliveryTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan MissingTargetRetireDelay = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MissingControllerRetireDelay = TimeSpan.FromSeconds(6);
    private const int MissingTargetRetireAttempts = 6;
    private const int MissingControllerRetireAttempts = 10;
    private const int MaxCookerCleanupAttempts = 6;
    private const int EvaluationCloseoutAttemptLimit = 12;
    private static readonly TimeSpan EvaluationCloseoutMinimumAttemptWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan EvaluationCloseoutMaximumEffectiveDuration = TimeSpan.FromSeconds(20);
    private const int ManualHandoffReadFailureLimit = 3;
    private static readonly TimeSpan ManualHandoffReadFailureGrace = TimeSpan.FromMilliseconds(500);

    public static string AutomationSessionId => AutomationRuntimeSessionId;

    private static class OrderPreparationStepCodes
    {
        public const string AutomationConfigurationInvalid = AutomationOrderConfigurationPolicy.InvalidReasonCode;
        public const string OrderLifecycleMismatch = "order-lifecycle-mismatch";
        public const string BeverageDelivered = "beverage-delivered";
        public const string BeverageDeliveryCommitUncertain = "beverage-delivery-commit-uncertain";
        public const string FoodDeliveryCommitUncertain = "food-delivery-commit-uncertain";
        public const string CookingStarted = "cooking-started";
        public const string CookingStartUnowned = "cooking-start-unowned";
        public const string CookingPending = "cooking-pending";
        public const string CookingCookerWaiting = "cooking-cooker-waiting";
        // 只表示扣料前的库存检查拒绝；已扣料/提交结果不明不得使用此可恢复等待码。
        public const string CookingIngredientsWaiting = "ingredients-unavailable-before-cooking";
        public const string CookingMismatchStored = "cooking-mismatch-stored";
        public const string CookingTagsUnreadableStored = "cooking-tags-unreadable-stored";
        public const string CookingOwnershipLost = "cooking-ownership-lost";
        public const string CookingControllerReused = "cooking-controller-reused";
        public const string CookingProgressStalled = "cooking-progress-stalled";
        public const string CookingProgressRegressed = "cooking-progress-regressed";
        public const string CookingResultUnreadable = "cooking-result-unreadable";
        public const string CookingTargetUnavailableStored = "cooking-target-unavailable-stored";
        public const string CookingTargetAlreadyServedStored = "cooking-target-already-served-stored";
        public const string CookingDeliveryBlocked = "cooking-delivery-blocked";
        public const string CookingDeliveryCommitUncertain = "cooking-delivery-commit-uncertain";
        public const string CookingDeliveryCleanupBlocked = "cooking-delivery-cleanup-blocked";
        public const string CookingWarmerCommitUncertain = "cooking-warmer-commit-uncertain";
        public const string CookingWarmerResetBlocked = "cooking-warmer-reset-blocked";
        public const string CookingManualHandoffCompleted = "cooking-manual-handoff-completed";
        public const string CookingManualHandoffExpired = "cooking-manual-handoff-expired";
        public const string CookingManualHandoffResolved = "cooking-manual-handoff-resolved";
        public const string CookingManualHandoffUnreadable = "cooking-manual-handoff-unreadable";
        public const string OrderEvaluationStateUnreadable = "order-evaluation-state-unreadable";
        public const string OrderEvaluationCommitUncertain = "order-evaluation-commit-uncertain";
        public const string OrderEvaluationTargetMismatch = "order-evaluation-target-mismatch";
        public const string OrderEvaluationCloseoutUnresolved = "order-evaluation-closeout-unresolved";
        public const string OrderTerminatedBeforeDelivery = "order-terminated-before-delivery";
        public const string OrderTerminatedBeforeEvaluation = "order-terminated-before-evaluation";
        public const string MizuchiContractMismatch = "mizuchi-contract-mismatch";
        public const string CookingCancelled = "cooking-cancelled";
        public const string NightBusinessLifecycleUnavailable = RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason;
        public const string NightBusinessTutorialActive = RuntimeNightBusinessAutomationGate.TutorialActiveReason;
        public const string NightBusinessTutorialStateUnavailable = RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason;
        public const string FoodDelivered = "food-delivered";
    }

    private enum CookingCollectionTargetKind
    {
        RareOrder,
        NormalOrder,
    }

    private enum AutomationDeliveryFailureKind
    {
        MissingOrder,
        MissingController,
    }

    private enum AutomationCookerReacquireFailureKind
    {
        None,
        TransientUnavailable,
        Invalidated,
    }

    private sealed record RuntimeAutomationCookerBinding(
        object Controller,
        RuntimeCookerControllerState State,
        RuntimeCookingOwnershipSnapshot Ownership,
        float Progress);

    public static bool HasAutomationCookingJobs
    {
        get
        {
            lock (AutomationCookingJobLock)
            {
                return AutomationCookingJobs.Count > 0;
            }
        }
    }

    public static IReadOnlyList<AutomationRuntimeEvent> SnapshotAutomationRuntimeEvents()
    {
        lock (AutomationCookingJobLock)
        {
            return AutomationRuntimeEvents.ToList();
        }
    }

    public static IReadOnlyList<AutomationCookingJobSnapshot> SnapshotAutomationCookingJobs()
    {
        lock (AutomationCookingJobLock)
        {
            return AutomationCookingJobs.Select(job => job.ToSnapshot()).ToList();
        }
    }

    public static AutomationSafetyBarrierAckResult AcknowledgeAutomationSafetyBarrier(long sequence)
    {
        lock (AutomationCookingJobLock)
        {
            var acknowledgement = UnresolvedAutomationSafetyBarriers.Acknowledge(sequence);
            if (sequence <= 0 || !acknowledgement.Found)
            {
                return new AutomationSafetyBarrierAckResult
                {
                    Ok = false,
                    Sequence = sequence,
                    Error = "未找到对应的待确认事项；不会因此恢复订单执行。",
                };
            }

            var acknowledgedSequences = acknowledgement.Sequences.ToHashSet();
            AutomationRuntimeEvents.RemoveAll(runtimeEvent => acknowledgedSequences.Contains(runtimeEvent.Sequence));
            return new AutomationSafetyBarrierAckResult
            {
                Ok = true,
                Sequence = sequence,
                AcknowledgedCount = acknowledgement.Sequences.Count,
                AcknowledgedSequences = acknowledgement.Sequences,
                Status = $"已处理此订单的 {acknowledgement.Sequences.Count} 个待确认事项。",
            };
        }
    }

    /// <summary>
    /// 按伴随窗口当前推荐结果准备一笔稀客订单。
    /// </summary>
    /// <param name="request">包含目标订单、推荐料理、酒水、额外食材和自动化开关的请求。</param>
    /// <returns>分步骤记录执行结果；失败时包含可展示给 UI 的错误原因。</returns>
    /// <remarks>
    /// 该方法主要执行“准备”动作：按场景边界送达酒水、开始料理并登记出锅处理。
    /// 一般订单若由本次酒水送达变为已满足，会在返回前沿精确订单路由触发评价；
    /// 其余订单由 <see cref="CompleteFirst(OrderPreparationRequest)"/> 或出锅事务在满足后触发评价；
    /// 血池地狱订单在对应开关均启用时进入精确的专用原生结算事务，否则交由玩家处理。
    /// </remarks>
    public static OrderPreparationResult Prepare(OrderPreparationRequest request)
    {
        var configurationError = BuildAutomationConfigurationInvalidResult(
            request,
            AutomationOrderActionKind.PrepareRare);
        if (configurationError != null) return configurationError;

        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (!automationGate.Allowed) return BuildAutomationGateUnavailableResult(request, "rare", automationGate);
        var sessionGeneration = automationGate.Generation;

        using var firstTiming = MeasureFirstAction(ref _firstRareActionGeneration, "action.first.rarePrepare");
        var traceId = ResolveRequestTraceId(OrderTraceKind.Rare, request);
        using (RuntimePerformanceDiagnostics.MeasureStage("action.rare.requestLog"))
        {
            AppendWackyRequestDiagnostic("rare-prepare-start", request, traceId, "rare");
            AppendYuyukoRequestDiagnostic("rare-prepare-start", request, traceId, "rare");
            AppendYuumaAutomationDiagnostic("rare-prepare-start", request, traceId, "received");
        }
        var result = new OrderPreparationResult
        {
            Order = new OrderPreparationOrder
            {
                TraceId = traceId,
                DeskCode = request.DeskCode,
                GuestId = request.GuestId,
                GuestName = request.GuestName,
                FoodTag = request.FoodTag,
                BeverageTag = request.BeverageTag,
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };

        if (!TryValidateRequestedSpecialFoodTargetPolicy(
                request,
                CookingCollectionTargetKind.RareOrder,
                out _,
                out var specialTargetError))
        {
            result.Automation.Stage = "special-target";
            AddFailure(result, "校验特殊料理目标", specialTargetError);
            AppendYuumaAutomationDiagnostic(
                "rare-prepare-target-validation",
                request,
                traceId,
                "blocked",
                specialTargetError);
            return Finish(result);
        }

        if (request.RecipeFavoritesOnly && request.AutoStartCooking && !request.RecipeFavorite)
        {
            return Fail(result, "收藏料理限定已开启，但当前订单没有匹配的收藏料理。");
        }

        if (request.BeverageFavoritesOnly && request.AutoTakeBeverage && !request.BeverageFavorite)
        {
            return Fail(result, "收藏酒水限定已开启，但当前订单没有匹配的收藏酒水。");
        }

        result.Steps.Add(new OrderPreparationStep
        {
            Name = "选择订单",
            Ok = true,
            Message = $"桌 {request.DeskCode + 1} · {request.GuestName} · 料理 {request.FoodTag} · 酒水 {request.BeverageTag}",
        });

        var yuumaRequest = IsYuumaBossRequest(request);
        RuntimeOrderMatch? runtimeOrderCache = null;
        RuntimeOrderMatch GetRuntimeOrder()
        {
            using var timing = RuntimePerformanceDiagnostics.MeasureStage("action.rare.lookup");
            runtimeOrderCache ??= yuumaRequest
                ? FindRuntimeOrder(request, RuntimeOrderLookupPurpose.YuumaSettlement)
                : FindRuntimeOrder(request);
            return runtimeOrderCache;
        }
        CookingCollectionTarget? actionTarget = null;
        var plannedFoodId = RequestsDarkCuisine(request) || request.FoodId >= 0
            ? request.FoodId
            : request.RecipeId >= 0
                ? ResolveFoodIdFromRecipeId(request.RecipeId)
                : -1;
        bool TryBindActionTargetAndApplyBarrier(RuntimeOrderMatch runtimeOrder, string stepName)
        {
            actionTarget ??= BuildRareAutomationTarget(request, plannedFoodId);
            if (!TryBindCookingTargetRuntimeOrder(
                    actionTarget,
                    runtimeOrder,
                    out var orderBindingDiagnostic))
            {
                AddFailure(
                    result,
                    stepName,
                    "无法绑定当前订单的精确生命周期，已在执行任何游戏副作用前停止："
                    + orderBindingDiagnostic);
                return false;
            }

            return !TryApplyUnresolvedAutomationSafetyBarrier(result, actionTarget);
        }
        var beverageDeliveredThisRequest = false;

        if (request.AutoTakeBeverage)
        {
            result.Automation.Stage = "beverage";
            if (request.BeverageId < 0)
            {
                AddFailure(result, "自动送达酒水", "没有可用的推荐酒水。");
                if (request.StopOnError) return Finish(result);
            }
            else
            {
                var runtimeOrder = GetRuntimeOrder();
                if (runtimeOrder.Order == null || runtimeOrder.Controller == null || runtimeOrder.Manager == null)
                {
                    var diagnostic = string.IsNullOrWhiteSpace(runtimeOrder.Diagnostic) ? "" : $"（{runtimeOrder.Diagnostic}）";
                    AddFailure(result, "自动送达酒水", $"未找到当前稀客订单对象，可能订单已完成、客人已离场或经营状态刚刷新。{diagnostic}");
                    if (request.StopOnError) return Finish(result);
                }
                else
                {
                    if (!TryBindActionTargetAndApplyBarrier(runtimeOrder, "绑定酒水订单"))
                    {
                        return Finish(result);
                    }

                    object? yuumaServedFood = null;
                    object? yuumaFoodInAir = null;
                    object? yuumaServedBeverage = null;
                    var servedItemsDiagnostic = "";
                    var yuumaReadOk = !yuumaRequest
                        || TryReadYuumaOrderDeliveryState(
                            runtimeOrder.Order,
                            out yuumaServedFood,
                            out yuumaFoodInAir,
                            out yuumaServedBeverage,
                            out _,
                            out servedItemsDiagnostic);
                    var existingBeverage = yuumaRequest
                        ? yuumaServedBeverage
                        : ReadOrderServedBeverage(runtimeOrder.Order);
                    if (!yuumaReadOk)
                    {
                        AddFailure(
                            result,
                            "自动送达酒水",
                            "无法精确确认血池地狱订单当前料理与酒水状态，本轮未提交酒水，"
                            + $"避免误送最终项目：{servedItemsDiagnostic}");
                        return Finish(result);
                    }
                    else if (existingBeverage != null)
                    {
                        if (yuumaRequest
                            && !TryValidateYuumaDeliveredItemAgainstOriginalOrder(
                                actionTarget!,
                                existingBeverage,
                                RuntimeDeliveryItemKind.Beverage,
                                out var existingBeverageDiagnostic))
                        {
                            AddFailure(
                                result,
                                "自动送达酒水",
                                $"血池地狱订单已有酒水，但它不满足当前原订单：{existingBeverageDiagnostic}");
                            return Finish(result);
                        }

                        result.ServedBeverage = true;
                        AddSkipped(result, "自动送达酒水", "订单已有酒水，本次不重复送达。");
                    }
                    else if (yuumaRequest
                             && (yuumaServedFood != null || yuumaFoodInAir != null))
                    {
                        AddSkipped(
                            result,
                            "自动送达酒水",
                            "血池地狱订单已有料理或料理正在由游戏送达；酒水将成为最终送达项，需由玩家在游戏内手动送达并走原生结算流程。",
                            OrderPreparationStepCodes.CookingPending);
                    }
                    else
                    {
                        var beverageResult = TryDeliverOrderBeverage(
                            runtimeOrder,
                            request.BeverageId,
                            request.BeverageName,
                            "稀客订单",
                            actionTarget!);
                        if (beverageResult.Ok)
                        {
                            beverageDeliveredThisRequest = true;
                            result.ServedBeverage = true;
                            result.Steps.Add(new OrderPreparationStep
                            {
                                Code = OrderPreparationStepCodes.BeverageDelivered,
                                Name = "自动送达酒水",
                                Ok = true,
                                Message = beverageResult.Message,
                            });
                            if (yuumaRequest) return Finish(result);
                        }
                        else if (beverageResult.Code == OrderPreparationStepCodes.CookingPending)
                        {
                            AddSkipped(
                                result,
                                "自动送达酒水",
                                beverageResult.Message,
                                beverageResult.Code);
                            return Finish(result);
                        }
                        else
                        {
                            AddFailure(result, "自动送达酒水", beverageResult.Message, beverageResult.Code);
                            RecordOrderSafetyBarrierIfNeeded(
                                beverageResult.Code,
                                actionTarget!,
                                beverageResult.Message);
                            if (request.StopOnError || IsAutomationSafetyBarrierCode(beverageResult.Code)) return Finish(result);
                        }
                    }
                }
            }
        }
        else
        {
            AddSkipped(result, "自动送达酒水", "设置已关闭。");
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "送达酒水后")) return Finish(result);

        if (request.AutoCompleteOrder && beverageDeliveredThisRequest && !yuumaRequest)
        {
            result.Automation.Stage = "order";
            var evaluationRuntimeOrder = FindRuntimeOrder(request, RuntimeOrderLookupPurpose.Completion);
            if (!TryBindActionTargetAndApplyBarrier(evaluationRuntimeOrder, "绑定评价订单"))
            {
                return Finish(result);
            }

            var evaluationTarget = actionTarget!;
            if (!TryEvaluateMatchedAutomationOrderIfReady(
                    result,
                    request,
                    evaluationRuntimeOrder,
                    "触发上菜评价",
                    "当前订单",
                    evaluationTarget))
            {
                return Finish(result);
            }

            if (!EnsureAutomationSessionActive(result, sessionGeneration, "准备请求触发评价后"))
            {
                return Finish(result);
            }

            if (result.CompletedOrder)
            {
                return Finish(result);
            }
        }

        if (beverageDeliveredThisRequest && TryFinishAfterCommittedBeverage(
                request, result, GetRuntimeOrder(), actionTarget, sessionGeneration, normal: false))
            return result;

        if (request.AutoStartCooking)
        {
            result.Automation.Stage = "cooking-start";
            // 现成特殊产物不需要厨具或新配方；先在当前主线程精确绑定后尝试取餐。
            // 库存候选失效时等待重算，不能使用缺失的配方 ID 直接进入开锅路径。
            if (RequestsDarkCuisine(request))
            {
                var storedOrder = GetRuntimeOrder();
                if (!TryBindActionTargetAndApplyBarrier(storedOrder, "绑定任务料理订单")) return Finish(result);
                if (TryUseStoredDarkCuisine(request, result, actionTarget!, storedOrder, request.FoodSupplySource == "stored"))
                    return Finish(result);
            }
            if (request.RecipeId < 0)
            {
                AddFailure(result, "自动开始料理", "没有可用的推荐料理。");
                if (request.StopOnError) return Finish(result);
            }
            else
            {
                var expectedFoodId = RequestsDarkCuisine(request) || request.FoodId >= 0 ? request.FoodId : ResolveFoodIdFromRecipeId(request.RecipeId);
                var runtimeOrder = GetRuntimeOrder();
                if (runtimeOrder.Order == null || runtimeOrder.Controller == null || runtimeOrder.Manager == null)
                {
                    var diagnostic = string.IsNullOrWhiteSpace(runtimeOrder.Diagnostic) ? "" : $"（{runtimeOrder.Diagnostic}）";
                    AddFailure(result, "自动开始料理", $"无法确认当前稀客订单、客人控制器或管理器，已在扣除材料前取消开锅。{diagnostic}");
                    return Finish(result);
                }

                if (!TryBindActionTargetAndApplyBarrier(runtimeOrder, "绑定料理订单"))
                {
                    return Finish(result);
                }

                if (!TryReadOrderServedItem(
                        runtimeOrder.Order,
                        RuntimeDeliveryItemKind.Food,
                        out var servedFood,
                        out var servedFoodDiagnostic))
                {
                    AddFailure(
                        result,
                        "自动开始料理",
                        $"无法确认订单是否已经送达料理，已在扣除材料前取消开锅：{servedFoodDiagnostic}");
                    return Finish(result);
                }

                if (servedFood != null)
                {
                    result.ServedFood = true;
                    AddSkipped(result, "自动开始料理", "订单已经送达料理，本次不重复开锅。");
                }
                else
                {
                    if (!TryReadOrderInAirItem(
                            runtimeOrder.Order,
                            RuntimeDeliveryItemKind.Food,
                            out var pendingFood,
                            out var pendingFoodDiagnostic))
                    {
                        AddFailure(
                            result,
                            "自动开始料理",
                            $"无法确认订单是否已有待送达料理，已在扣除材料前取消开锅：{pendingFoodDiagnostic}");
                        return Finish(result);
                    }

                    if (pendingFood != null)
                    {
                        result.Automation.Stage = "cooking-delivery";
                        AddSkipped(result, "自动开始料理", "订单已有待送达料理，本次不重复开锅，等待游戏送达流程确认。");
                        return Finish(result);
                    }

                    var target = actionTarget!;
                    if (TryGetSpecialTargetCookingDeferral(target, out var rejectedMessage))
                    {
                        AddSkipped(result, "自动开始料理", rejectedMessage);
                    }
                    else
                    {
                        CookingStartResult cookingResult;
                        using (RuntimePerformanceDiagnostics.MeasureStage("action.rare.cook"))
                            cookingResult = TryStartCooking(
                            request.RecipeId,
                            request.RecipeName,
                            request.ExtraIngredientIds,
                            request.CookerControllerIndex,
                            request.CookerControllerIdentity,
                            request.CookerGridX,
                            request.CookerGridY,
                            request.CookerGridZ,
                            target);
                        if (cookingResult.Ok)
                        {
                            result.Automation.Stage = cookingResult.ExistingJob
                                ? "cooking-delivery"
                                : "cooking-start";
                            result.Automation.JobId = cookingResult.JobId;
                            result.Steps.Add(new OrderPreparationStep
                            {
                                Code = cookingResult.ExistingJob
                                    ? OrderPreparationStepCodes.CookingPending
                                    : OrderPreparationStepCodes.CookingStarted,
                                Name = "自动开始料理",
                                Ok = true,
                                Skipped = cookingResult.ExistingJob,
                                Message = cookingResult.Message,
                            });

                            if (!string.IsNullOrWhiteSpace(cookingResult.QteMessage))
                            {
                                result.Steps.Add(new OrderPreparationStep
                                {
                                    Name = "料理 QTE",
                                    Ok = true,
                                    Skipped = cookingResult.QteSkipped,
                                    Message = cookingResult.QteMessage,
                                });
                            }
                        }
                        else
                        {
                            if (cookingResult.Waiting)
                            {
                                AddSkipped(result, "自动开始料理", cookingResult.Message, cookingResult.Code);
                            }
                            else
                            {
                                AddFailure(result, "自动开始料理", cookingResult.Message, cookingResult.Code);
                                if (request.StopOnError || IsAutomationSafetyBarrierCode(cookingResult.Code)) return Finish(result);
                            }
                        }
                    }
                }
            }
        }
        else
        {
            AddSkipped(result, "自动开始料理", "设置已关闭。");
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "开始料理后")) return Finish(result);

        if (request.AutoCollectCooking)
        {
            AddSkipped(result, "自动送达料理", "料理完成后会自动尝试直接送达顾客。");
        }
        else
        {
            AddSkipped(result, "自动送达料理", "设置已关闭。");
        }

        return Finish(result);
    }

    /// <summary>
    /// 完成当前匹配到的第一笔稀客订单。
    /// </summary>
    /// <param name="request">前端锁定的订单和推荐目标，必须与当前运行时订单匹配。</param>
    /// <returns>上菜、送达和评价调用的步骤结果。</returns>
    /// <remarks>
    /// 普通稀客订单由准备链路补送缺失酒水并在游戏判定订单已满足后调用评价入口；
    /// 血池地狱仅由精确 cooking job 事务执行最终送达与订单专属评价。
    /// </remarks>
    public static OrderPreparationResult CompleteFirst(OrderPreparationRequest request)
    {
        var configurationError = BuildAutomationConfigurationInvalidResult(
            request,
            AutomationOrderActionKind.CompleteRare);
        if (configurationError != null) return configurationError;

        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (!automationGate.Allowed) return BuildAutomationGateUnavailableResult(request, "rare", automationGate);
        var sessionGeneration = automationGate.Generation;

        var traceId = ResolveRequestTraceId(OrderTraceKind.Rare, request);
        AppendYuyukoRequestDiagnostic("rare-complete-start", request, traceId, "rare");
        AppendYuumaAutomationDiagnostic("rare-complete-start", request, traceId, "received");
        var result = new OrderPreparationResult
        {
            Order = new OrderPreparationOrder
            {
                TraceId = traceId,
                DeskCode = request.DeskCode,
                GuestId = request.GuestId,
                GuestName = request.GuestName,
                FoodTag = request.FoodTag,
                BeverageTag = request.BeverageTag,
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };

        if (!TryValidateRequestedSpecialFoodTargetPolicy(
                request,
                CookingCollectionTargetKind.RareOrder,
                out _,
                out var specialTargetError))
        {
            result.Automation.Stage = "special-target";
            AddFailure(result, "校验特殊料理目标", specialTargetError);
            AppendYuumaAutomationDiagnostic(
                "rare-complete-target-validation",
                request,
                traceId,
                "blocked",
                specialTargetError);
            return Finish(result);
        }

        result.Steps.Add(new OrderPreparationStep
        {
            Name = "选择订单",
            Ok = true,
            Message = $"桌 {request.DeskCode + 1} · {request.GuestName} · 料理 {request.FoodTag} · 酒水 {request.BeverageTag}",
        });

        var runtimeOrder = IsYuumaBossRequest(request)
            ? FindRuntimeOrder(request, RuntimeOrderLookupPurpose.YuumaSettlement)
            : FindRuntimeOrder(request, RuntimeOrderLookupPurpose.Completion);
        if (runtimeOrder.Order == null || runtimeOrder.Controller == null || runtimeOrder.Manager == null)
        {
            var diagnostic = string.IsNullOrWhiteSpace(runtimeOrder.Diagnostic) ? "" : $"（{runtimeOrder.Diagnostic}）";
            AddFailure(result, "匹配运行时订单", $"未找到当前第一笔稀客订单对象，可能订单已完成、客人已离场或经营状态刚刷新。{diagnostic}");
            return Finish(result);
        }

        var automationTarget = BuildRareAutomationTarget(request);
        if (!TryBindCookingTargetRuntimeOrder(
                automationTarget,
                runtimeOrder,
                out var orderBindingDiagnostic))
        {
            AddFailure(
                result,
                "绑定运行时订单",
                "无法绑定当前订单的精确生命周期，已在执行任何游戏副作用前停止："
                + orderBindingDiagnostic);
            return Finish(result);
        }

        if (TryApplyUnresolvedAutomationSafetyBarrier(result, automationTarget))
        {
            return Finish(result);
        }

        result.Steps.Add(new OrderPreparationStep
        {
            Name = "匹配运行时订单",
            Ok = true,
            Message = $"已匹配桌 {request.DeskCode + 1} · {request.GuestName} 的订单对象。",
        });

        object? currentFood;
        object? currentFoodInAir = null;
        object? currentBeverage;
        if (IsYuumaBossRequest(request))
        {
            if (!TryReadYuumaOrderDeliveryState(
                    runtimeOrder.Order,
                    out currentFood,
                    out currentFoodInAir,
                    out currentBeverage,
                    out _,
                    out var servedItemsDiagnostic))
            {
                AddFailure(
                    result,
                    "读取血池地狱订单",
                    "无法精确确认当前料理与酒水状态，本轮未执行自动送达或评价："
                    + servedItemsDiagnostic);
                return Finish(result);
            }
        }
        else
        {
            currentFood = ReadOrderServedFood(runtimeOrder.Order);
            currentBeverage = ReadOrderServedBeverage(runtimeOrder.Order);
        }

        if (IsYuumaBossRequest(request)
            && currentBeverage != null
            && !TryValidateYuumaDeliveredItemAgainstOriginalOrder(
                automationTarget,
                currentBeverage,
                RuntimeDeliveryItemKind.Beverage,
                out var existingBeverageDiagnostic))
        {
            AddFailure(
                result,
                "读取血池地狱订单",
                $"订单已有酒水，但它不满足当前原订单：{existingBeverageDiagnostic}");
            return Finish(result);
        }

        result.ServedFood = currentFood != null;
        result.ServedBeverage = currentBeverage != null;

        if (currentFood != null)
        {
            result.Steps.Add(new OrderPreparationStep
            {
                Name = "送达料理",
                Ok = true,
                Skipped = true,
                Message = "订单已有料理，本次不重复送达。",
            });
        }
        else if (currentFoodInAir != null)
        {
            AddSkipped(
                result,
                "送达料理",
                "订单料理正在通过游戏原生流程送达，本次不重复处理。",
                OrderPreparationStepCodes.CookingPending);
        }
        else
        {
            AddSkipped(
                result,
                "送达料理",
                IsYuumaBossRequest(request)
                    ? "订单尚未送达料理；自动制作完成后会按料理送达与订单完成开关进入精确结算或手动交接。"
                    : "订单尚未送达料理，等待料理完成后直接送达。");
        }

        var deliveredItemCount = 0;
        if (currentBeverage != null)
        {
            result.Steps.Add(new OrderPreparationStep
            {
                Name = "送达酒水",
                Ok = true,
                Skipped = true,
                Message = "订单已有酒水，本次不重复送达。",
            });
        }
        else if (!request.AutoTakeBeverage)
        {
            AddSkipped(result, "送达酒水", "自动送达酒水未开启，等待玩家处理或后续订单事实刷新。");
        }
        else if (request.BeverageId < 0)
        {
            AddSkipped(result, "送达酒水", "当前订单没有可用的推荐酒水，等待推荐刷新。");
        }
        else if (IsYuumaBossRequest(request)
                 && (currentFood != null || currentFoodInAir != null))
        {
            AddSkipped(
                result,
                "送达酒水",
                "血池地狱订单已有料理或料理正在由游戏送达；酒水将成为最终送达项，需由玩家在游戏内手动送达并走原生结算流程。",
                OrderPreparationStepCodes.CookingPending);
        }
        else
        {
            result.Automation.Stage = "beverage";
            var beverageResult = TryDeliverOrderBeverage(
                runtimeOrder,
                request.BeverageId,
                request.BeverageName,
                "稀客订单",
                automationTarget);
            if (!beverageResult.Ok)
            {
                if (beverageResult.Code == OrderPreparationStepCodes.CookingPending)
                {
                    AddSkipped(result, "送达酒水", beverageResult.Message, beverageResult.Code);
                    return Finish(result);
                }

                AddFailure(result, "送达酒水", beverageResult.Message, beverageResult.Code);
                RecordOrderSafetyBarrierIfNeeded(
                    beverageResult.Code,
                    automationTarget,
                    beverageResult.Message);
                return Finish(result);
            }

            deliveredItemCount++;
            result.ServedBeverage = true;
            result.Steps.Add(new OrderPreparationStep
            {
                Code = OrderPreparationStepCodes.BeverageDelivered,
                Name = "送达酒水",
                Ok = true,
                Message = beverageResult.Message,
            });
            if (IsYuumaBossRequest(request)) return Finish(result);
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "送达酒水后")) return Finish(result);

        var evaluationTarget = automationTarget;
        if (deliveredItemCount > 0)
        {
            result.Automation.Stage = "order";
            var freshRuntimeOrder = FindRuntimeOrder(request, RuntimeOrderLookupPurpose.Completion);
            if (!TryEvaluateMatchedAutomationOrderIfReady(
                    result,
                    request,
                    freshRuntimeOrder,
                    "触发上菜评价",
                    "当前订单",
                    evaluationTarget))
            {
                return Finish(result);
            }

            if (!EnsureAutomationSessionActive(result, sessionGeneration, "酒水成为最终项目并触发评价后"))
            {
                return Finish(result);
            }

            if (result.CompletedOrder)
            {
                return Finish(result);
            }
        }

        result.ServedFood = ReadOrderServedFood(runtimeOrder.Order) != null;
        result.ServedBeverage = ReadOrderServedBeverage(runtimeOrder.Order) != null;

        if (!AddPatientRecoveryStepIfNeeded(result, runtimeOrder, deliveredItemCount))
        {
            return Finish(result);
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "恢复耐心后")) return Finish(result);

        result.Automation.Stage = "order";
        if (RequiresNativeWackyKoishiBossEvaluationEntry(request))
        {
            if (!TryEvaluateWackyKoishiBossOrderIfReady(result, request, runtimeOrder, "触发上菜评价", "当前订单", evaluationTarget))
            {
                return Finish(result);
            }

            EnsureAutomationSessionActive(result, sessionGeneration, "触发评价后");
            return Finish(result);
        }

        if (IsWackyKoishiBossRequest(request))
        {
            AppendWackyBossRuntimeDiagnostic("rare-evaluate-generic", request, runtimeOrder, "call-generic-evaluate", "Koishi boss clue-stage order uses regular order evaluation.");
        }

        if (IsYuyukoBossRequest(request))
        {
            if (!TryEvaluateYuyukoChallengeOrderIfReady(result, request, runtimeOrder, "触发上菜评价", "当前订单", evaluationTarget))
            {
                return Finish(result);
            }

            EnsureAutomationSessionActive(result, sessionGeneration, "触发评价后");
            return Finish(result);
        }

        if (IsYuumaBossRequest(request))
        {
            AddSkipped(
                result,
                "触发上菜评价",
                "血池地狱最终评价只由已锁定料理锅次的精确事务触发；当前没有可结算锅次，等待自动化或玩家原生送达。",
                OrderPreparationStepCodes.CookingPending);
            return Finish(result);
        }

        if (!TryEvaluateOrderIfReady(result, runtimeOrder, "触发上菜评价", "当前订单", evaluationTarget))
        {
            return Finish(result);
        }

        EnsureAutomationSessionActive(result, sessionGeneration, "触发评价后");
        return Finish(result);
    }

    /// <summary>
    /// 完成当前匹配到的第一笔普客订单。
    /// </summary>
    /// <param name="request">前端锁定的普客订单、目标料理和酒水。</param>
    /// <returns>普客酒水、料理制作、场景允许的送达和评价分步骤结果。</returns>
    /// <remarks>
    /// 一般普客酒水和料理走统一直接送达提交；血池地狱 BOSS 使用独立的精确结算事务。
    /// 料理若尚未出锅，会登记待处理任务并由后续轮询处理。
    /// </remarks>
    public static OrderPreparationResult CompleteNormalFirst(OrderPreparationRequest request)
    {
        var configurationError = BuildAutomationConfigurationInvalidResult(
            request,
            AutomationOrderActionKind.CompleteNormal);
        if (configurationError != null) return configurationError;

        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (!automationGate.Allowed) return BuildAutomationGateUnavailableResult(request, "normal", automationGate);
        var sessionGeneration = automationGate.Generation;

        using var firstTiming = MeasureFirstAction(ref _firstNormalActionGeneration, "action.first.normalComplete");
        var traceId = ResolveRequestTraceId(OrderTraceKind.Normal, request);
        // 固定阶段只记录原同步调用的真实耗时，不提前读取运行时、不改变动作/日志顺序。
        using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.requestLog"))
        {
            AppendWackyRequestDiagnostic("normal-complete-start", request, traceId, "normal");
            AppendYuyukoRequestDiagnostic("normal-complete-start", request, traceId, "normal");
            AppendYuumaAutomationDiagnostic("normal-complete-start", request, traceId, "received");
        }
        var result = new OrderPreparationResult
        {
            Order = new OrderPreparationOrder
            {
                TraceId = traceId,
                DeskCode = request.DeskCode,
                GuestName = string.IsNullOrWhiteSpace(request.GuestName) ? "普客" : request.GuestName,
                FoodTag = "普客",
                BeverageTag = "普客",
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };

        if (!TryValidateRequestedSpecialFoodTargetPolicy(
                request,
                CookingCollectionTargetKind.NormalOrder,
                out _,
                out var specialTargetError))
        {
            result.Automation.Stage = "special-target";
            AddFailure(result, "校验特殊料理目标", specialTargetError);
            AppendYuumaAutomationDiagnostic(
                "normal-complete-target-validation",
                request,
                traceId,
                "blocked",
                specialTargetError);
            return Finish(result);
        }

        result.Steps.Add(new OrderPreparationStep
        {
            Name = "选择普客订单",
            Ok = true,
            Message = FormatNormalSelectionMessage(request, result.Order.GuestName),
        });

        var autoTakeBeverage = request.AutoTakeBeverage;
        var autoDeliverFood = request.AutoDeliverFood;
        var yuumaSettlement = IsYuumaBossRequest(request);
        var autoCompleteOrder = request.AutoCompleteOrder;

        RuntimeOrderMatch runtimeOrder;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.lookup"))
            runtimeOrder = yuumaSettlement
                ? FindRuntimeNormalOrder(request, RuntimeOrderLookupPurpose.YuumaSettlement)
                : FindRuntimeNormalOrder(request);
        if (runtimeOrder.Order == null || runtimeOrder.Manager == null)
        {
            var diagnostic = string.IsNullOrWhiteSpace(runtimeOrder.Diagnostic) ? "" : $"（{runtimeOrder.Diagnostic}）";
            AddFailure(result, "匹配普客订单", $"未找到当前第一笔普客订单对象，可能订单已完成、客人已离场或经营状态刚刷新。{diagnostic}");
            return Finish(result);
        }

        if (runtimeOrder.Controller == null)
        {
            var diagnostic = string.IsNullOrWhiteSpace(runtimeOrder.Diagnostic) ? "" : $"（{runtimeOrder.Diagnostic}）";
            AddFailure(result, "匹配普客订单", $"已找到桌 {request.DeskCode + 1} 的普客订单，但未读取到可执行客人控制器；该订单可能只残留在 HUD 中，暂不自动送达以避免卡住顾客。{diagnostic}");
            return Finish(result);
        }

        var expectedFoodId = request.FoodId >= 0
            ? request.FoodId
            : ResolveFoodIdFromRecipeId(request.RecipeId);
        var orderAutomationTarget = BuildNormalAutomationTarget(
            request,
            traceId,
            result.Order.GuestName,
            expectedFoodId);
        if (!TryBindCookingTargetRuntimeOrder(
                orderAutomationTarget,
                runtimeOrder,
                out var initialOrderBindingDiagnostic))
        {
            AddFailure(
                result,
                "绑定普客订单",
                "无法绑定当前普客订单的精确生命周期，已在执行任何游戏副作用前停止："
                + initialOrderBindingDiagnostic);
            return Finish(result);
        }

        if (TryApplyUnresolvedAutomationSafetyBarrier(result, orderAutomationTarget))
        {
            return Finish(result);
        }

        if (!TryValidateYuyukoPhase3NormalOrderTargetInvariant(request, runtimeOrder, out var yuyukoNormalTargetDiagnostic))
        {
            AppendYuyukoRuntimeDiagnostic(
                "yuyuko-normal-target-invariant",
                request,
                runtimeOrder,
                "blocked-normal-target",
                yuyukoNormalTargetDiagnostic);
            AddFailure(
                result,
                "校验幽幽子三阶段普客目标",
                "幽幽子三阶段普客订单执行目标未满足原订单料理/酒水，已停止自动送达和评价，避免触发原生差评。"
                + $"诊断：{yuyukoNormalTargetDiagnostic}。");
            return Finish(result);
        }

        result.Steps.Add(new OrderPreparationStep
        {
            Name = "匹配普客订单",
            Ok = true,
            Message = $"已匹配桌 {request.DeskCode + 1} 的普客订单对象。",
        });

        object? servedFood;
        object? foodInAir = null;
        object? servedBeverage;
        if (yuumaSettlement)
        {
            if (!TryReadYuumaOrderDeliveryState(
                    runtimeOrder.Order,
                    out servedFood,
                    out foodInAir,
                    out servedBeverage,
                    out _,
                    out var deliveryStateDiagnostic))
            {
                result.Automation.Stage = "beverage";
                AddFailure(
                    result,
                    "读取普客订单",
                    "无法精确确认血池地狱订单当前料理、待送达料理与酒水状态，"
                    + $"本轮未执行自动化副作用：{deliveryStateDiagnostic}");
                return Finish(result);
            }
        }
        else
        {
            if (!TryReadOrderServedItem(
                    runtimeOrder.Order,
                    RuntimeDeliveryItemKind.Beverage,
                    out servedBeverage,
                    out var servedBeverageDiagnostic))
            {
                result.Automation.Stage = "beverage";
                AddFailure(result, "读取普客订单", $"无法确认订单最终酒水字段，本轮未执行自动化副作用：{servedBeverageDiagnostic}");
                return Finish(result);
            }

            if (!TryReadOrderServedItem(
                    runtimeOrder.Order,
                    RuntimeDeliveryItemKind.Food,
                    out servedFood,
                    out var servedFoodDiagnostic))
            {
                result.Automation.Stage = "cooking-start";
                AddFailure(result, "读取普客订单", $"无法确认订单最终料理字段，本轮未执行自动化副作用：{servedFoodDiagnostic}");
                return Finish(result);
            }
        }

        var foodAlreadyServed = servedFood != null;
        var foodDeliveryStarted = foodAlreadyServed || foodInAir != null;
        result.ServedFood = foodAlreadyServed;
        result.ServedBeverage = servedBeverage != null;
        if (yuumaSettlement
            && servedBeverage != null
            && !TryValidateYuumaDeliveredItemAgainstOriginalOrder(
                orderAutomationTarget,
                servedBeverage,
                RuntimeDeliveryItemKind.Beverage,
                out var existingBeverageDiagnostic))
        {
            result.Automation.Stage = "beverage";
            AddFailure(
                result,
                "读取普客订单",
                $"血池地狱订单已有酒水，但它不满足当前原订单：{existingBeverageDiagnostic}");
            return Finish(result);
        }

        var deliveredNormalItemCount = 0;
        var evaluatedNormalItemCount = 0;

        if (autoTakeBeverage)
        {
            result.Automation.Stage = "beverage";
            if (yuumaSettlement
                && foodDeliveryStarted
                && !result.ServedBeverage)
            {
                AddSkipped(
                    result,
                    "普客送达酒水",
                    "血池地狱订单已有料理或料理正在由游戏送达；为保持最终项目的原生事务顺序，本轮不自动补送酒水。",
                    OrderPreparationStepCodes.CookingPending);
            }
            else if (result.ServedBeverage)
            {
                AddSkipped(result, "普客送达酒水", "该订单已经送达酒水，本次不重复处理。");
            }
            else if (request.BeverageId < 0)
            {
                AddFailure(result, "普客送达酒水", "订单没有有效的酒水 ID。");
                if (request.StopOnError) return Finish(result);
            }
            else
            {
                if (!TryReadOrderInAirItem(
                        runtimeOrder.Order,
                        RuntimeDeliveryItemKind.Beverage,
                        out var pendingBeverage,
                        out var pendingBeverageDiagnostic))
                {
                    AddFailure(
                        result,
                        "普客送达酒水",
                        $"无法确认订单待送达酒水字段，本轮未执行自动化副作用：{pendingBeverageDiagnostic}");
                    return Finish(result);
                }

                if (yuumaSettlement && pendingBeverage != null)
                {
                    AddSkipped(
                        result,
                        "普客送达酒水",
                        "血池地狱订单已有酒水处于游戏原生送达流程；等待其完成后再继续，不接管该对象或重复扣减库存。",
                        OrderPreparationStepCodes.CookingPending);
                    return Finish(result);
                }
                else if (pendingBeverage != null && IsSellable(pendingBeverage, sellableType: 1, id: request.BeverageId))
                {
                    RuntimeDeliveryCommitResult delivery;
                    using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.beverage"))
                        delivery = TryCommitRuntimeDelivery(
                            runtimeOrder,
                            pendingBeverage,
                            RuntimeDeliveryItemKind.Beverage,
                            request.BeverageName);
                    if (delivery.Ok)
                    {
                        deliveredNormalItemCount++;
                        result.ServedBeverage = true;
                        result.Steps.Add(new OrderPreparationStep
                        {
                            Code = OrderPreparationStepCodes.BeverageDelivered,
                            Name = "普客送达酒水",
                            Ok = true,
                            Message = $"{request.BeverageName} 已处于订单待送达状态，已按游戏送达流程提交。",
                        });
                    }
                    else
                    {
                        AddFailure(result, "普客送达酒水", delivery.Message, delivery.Code);
                        RecordOrderSafetyBarrierIfNeeded(
                            delivery.Code,
                            orderAutomationTarget,
                            delivery.Message);
                        if (request.StopOnError || IsAutomationSafetyBarrierCode(delivery.Code)) return Finish(result);
                    }
                }
                else if (pendingBeverage != null)
                {
                    AddFailure(result, "普客送达酒水", "订单已有其他待送达酒水，暂不自动送达当前酒水。");
                    if (request.StopOnError) return Finish(result);
                }
                else
                {
                    (bool Ok, string Message, string Code) beverageResult;
                    using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.beverage"))
                        beverageResult = TryDeliverOrderBeverage(
                            runtimeOrder,
                            request.BeverageId,
                            request.BeverageName,
                            "普客订单",
                            orderAutomationTarget);
                    if (beverageResult.Ok)
                    {
                        deliveredNormalItemCount++;
                        result.ServedBeverage = true;
                        result.Steps.Add(new OrderPreparationStep
                        {
                            Code = OrderPreparationStepCodes.BeverageDelivered,
                            Name = "普客送达酒水",
                            Ok = true,
                            Message = beverageResult.Message,
                        });
                        if (yuumaSettlement) return Finish(result);
                    }
                    else if (beverageResult.Code == OrderPreparationStepCodes.CookingPending)
                    {
                        AddSkipped(
                            result,
                            "普客送达酒水",
                            beverageResult.Message,
                            beverageResult.Code);
                        return Finish(result);
                    }
                    else
                    {
                        AddFailure(result, "普客送达酒水", beverageResult.Message, beverageResult.Code);
                        RecordOrderSafetyBarrierIfNeeded(
                            beverageResult.Code,
                            orderAutomationTarget,
                            beverageResult.Message);
                        if (request.StopOnError || IsAutomationSafetyBarrierCode(beverageResult.Code)) return Finish(result);
                    }
                }
            }
        }
        else
        {
            AddSkipped(result, "普客送达酒水", "设置已关闭。");
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "普客送达酒水后")) return Finish(result);

        if (deliveredNormalItemCount > 0 && autoCompleteOrder && !yuumaSettlement)
        {
            using var settleTiming = RuntimePerformanceDiagnostics.MeasureStage("action.normal.settle");
            result.Automation.Stage = "order";
            var freshRuntimeOrder = FindRuntimeNormalOrder(request);
            if (!TryEvaluateMatchedAutomationOrderIfReady(
                    result,
                    request,
                    freshRuntimeOrder,
                    "触发普客评价",
                    "当前普客订单",
                    orderAutomationTarget))
            {
                return Finish(result);
            }

            if (!EnsureAutomationSessionActive(result, sessionGeneration, "普客酒水成为最终项目并触发评价后"))
            {
                return Finish(result);
            }

            if (result.CompletedOrder)
            {
                return Finish(result);
            }

            evaluatedNormalItemCount = deliveredNormalItemCount;
        }

        if (deliveredNormalItemCount > 0 && TryFinishAfterCommittedBeverage(
                request, result, runtimeOrder, orderAutomationTarget, sessionGeneration, normal: true))
            return result;

        if (foodDeliveryStarted)
        {
            AddSkipped(
                result,
                "普客料理",
                foodAlreadyServed
                    ? "该订单已经送达料理，不再自动处理。"
                    : "该订单料理正在通过游戏原生流程送达，本次不重复处理。",
                foodAlreadyServed ? "" : OrderPreparationStepCodes.CookingPending);
        }
        else if (expectedFoodId < 0)
        {
            result.Automation.Stage = "cooking-start";
            AddFailure(result, "普客料理", "订单没有有效的料理 ID。");
            if (request.StopOnError) return Finish(result);
        }
        else
        {
            if (!TryReadOrderInAirItem(
                    runtimeOrder.Order,
                    RuntimeDeliveryItemKind.Food,
                    out var pendingFood,
                    out var pendingFoodDiagnostic))
            {
                result.Automation.Stage = "cooking-delivery";
                AddFailure(
                    result,
                    "普客料理",
                    $"无法确认订单待送达料理字段，本轮未执行自动化副作用：{pendingFoodDiagnostic}");
                return Finish(result);
            }

            if (pendingFood != null && IsSellable(pendingFood, sellableType: 0, id: expectedFoodId))
            {
                if (autoDeliverFood)
                {
                    if (yuumaSettlement)
                    {
                        AddSkipped(
                            result,
                            "普客送达料理",
                            $"目标料理 {request.RecipeName} 已处于订单待送达状态；等待血池地狱精确结算事务接管或原生送达完成。",
                            OrderPreparationStepCodes.CookingPending);
                        return Finish(result);
                    }

                    result.Automation.Stage = "cooking-delivery";
                    RuntimeDeliveryCommitResult delivery;
                    using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.delivery"))
                        delivery = TryCommitRuntimeDelivery(
                            runtimeOrder,
                            pendingFood,
                            RuntimeDeliveryItemKind.Food,
                            request.RecipeName);
                    if (delivery.Ok)
                    {
                        deliveredNormalItemCount++;
                        result.ServedFood = true;
                        result.Steps.Add(new OrderPreparationStep
                        {
                            Name = "普客送达料理",
                            Ok = true,
                            Message = $"目标料理 {request.RecipeName} 已处于订单待送达状态，已按游戏送达流程提交。",
                        });
                    }
                    else
                    {
                        AddFailure(result, "普客送达料理", delivery.Message, delivery.Code);
                        RecordOrderSafetyBarrierIfNeeded(
                            delivery.Code,
                            orderAutomationTarget,
                            delivery.Message);
                        if (request.StopOnError || IsAutomationSafetyBarrierCode(delivery.Code)) return Finish(result);
                    }
                }
                else
                {
                    AddSkipped(result, "普客料理", $"目标料理 {request.RecipeName} 已处于订单待送达状态，等待玩家在游戏内确认。");
                }
            }
            else if (pendingFood != null)
            {
                result.Automation.Stage = "cooking-delivery";
                AddFailure(result, "普客料理", $"订单已有其他待送达料理，暂不自动制作 {request.RecipeName}。");
                if (request.StopOnError) return Finish(result);
            }
            else if (HasNormalOrderCookingJob(request.OrderKey, runtimeOrder.Order, runtimeOrder.Controller, request.DeskCode, expectedFoodId, request.BeverageId, out var cookingJobMessage))
            {
                result.Automation.Stage = "cooking-delivery";
                (bool Delivered, bool CompletedOrder, string StepName, string Message, string Code) cookingJobResult;
                using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.collect"))
                    cookingJobResult = autoDeliverFood
                        ? TryProcessNormalOrderCookingJob(request.OrderKey, runtimeOrder.Order, runtimeOrder.Controller, request.DeskCode, expectedFoodId, request.BeverageId)
                        : (Delivered: false, CompletedOrder: false, StepName: "普客开始料理", Message: cookingJobMessage, Code: OrderPreparationStepCodes.CookingPending);
                if (cookingJobResult.CompletedOrder)
                {
                    result.ServedFood = true;
                    result.CompletedOrder = true;
                    result.Steps.Add(new OrderPreparationStep
                    {
                        Code = cookingJobResult.Code,
                        Name = "普客送达料理",
                        Ok = true,
                        Message = cookingJobResult.Message,
                    });
                    return Finish(result);
                }
                else if (cookingJobResult.Delivered)
                {
                    result.ServedFood = true;
                    result.Steps.Add(new OrderPreparationStep
                    {
                        Code = cookingJobResult.Code,
                        Name = "普客送达料理",
                        Ok = true,
                        Message = cookingJobResult.Message,
                    });
                    if (yuumaSettlement)
                    {
                        result.CompletedOrder = true;
                        return Finish(result);
                    }
                }
                else if (IsAutomationSafetyBarrierCode(cookingJobResult.Code))
                {
                    AddFailure(
                        result,
                        string.IsNullOrWhiteSpace(cookingJobResult.StepName) ? "普客送达料理" : cookingJobResult.StepName,
                        string.IsNullOrWhiteSpace(cookingJobResult.Message) ? cookingJobMessage : cookingJobResult.Message,
                        cookingJobResult.Code);
                    return Finish(result);
                }
                else if (cookingJobResult.Code == OrderPreparationStepCodes.CookingMismatchStored)
                {
                    AddFailure(
                        result,
                        string.IsNullOrWhiteSpace(cookingJobResult.StepName) ? "普客送达料理" : cookingJobResult.StepName,
                        string.IsNullOrWhiteSpace(cookingJobResult.Message) ? cookingJobMessage : cookingJobResult.Message,
                        cookingJobResult.Code);
                    if (request.StopOnError) return Finish(result);
                }
                else
                {
                    AddSkipped(
                        result,
                        string.IsNullOrWhiteSpace(cookingJobResult.StepName) ? "普客开始料理" : cookingJobResult.StepName,
                        string.IsNullOrWhiteSpace(cookingJobResult.Message) ? cookingJobMessage : cookingJobResult.Message,
                        cookingJobResult.Code);
                }
            }
            else if (request.AutoStartCooking)
            {
                result.Automation.Stage = "cooking-start";
                var recipeId = request.RecipeId >= 0 ? request.RecipeId : ResolveRecipeIdFromFoodId(expectedFoodId);
                if (recipeId < 0)
                {
                    AddFailure(result, "普客开始料理", $"未找到料理 {request.RecipeName}（成品 #{expectedFoodId}）对应的配方 ID。");
                    if (request.StopOnError) return Finish(result);
                }
                else
                {
                    var target = recipeId == orderAutomationTarget.RecipeId
                        ? orderAutomationTarget
                        : BuildNormalAutomationTarget(
                            request,
                            traceId,
                            result.Order.GuestName,
                            expectedFoodId,
                            recipeId);
                    var autoDeliverCookedFood = request.AutoCollectCooking && autoDeliverFood;
                    if (TryGetSpecialTargetCookingDeferral(target, out var rejectedMessage))
                    {
                        AddSkipped(result, "普客开始料理", rejectedMessage);
                    }
                    else if (!TryBindCookingTargetRuntimeOrder(
                                 target,
                                 runtimeOrder,
                                 out var orderBindingDiagnostic))
                    {
                        AddFailure(
                            result,
                            "普客开始料理",
                            "无法在扣除材料前绑定精确订单/控制器终态回执身份，已取消开锅："
                            + orderBindingDiagnostic);
                        return Finish(result);
                    }
                    else
                    {
                        CookingStartResult cookingResult;
                        using (RuntimePerformanceDiagnostics.MeasureStage("action.normal.cook"))
                            cookingResult = TryStartCooking(
                                recipeId,
                                request.RecipeName,
                                request.ExtraIngredientIds,
                                request.CookerControllerIndex,
                                request.CookerControllerIdentity,
                                request.CookerGridX,
                                request.CookerGridY,
                                request.CookerGridZ,
                                target);
                        if (cookingResult.Ok)
                        {
                            result.Automation.Stage = cookingResult.ExistingJob
                                ? "cooking-delivery"
                                : "cooking-start";
                            result.Automation.JobId = cookingResult.JobId;
                            result.Steps.Add(new OrderPreparationStep
                            {
                                Code = cookingResult.ExistingJob
                                    ? OrderPreparationStepCodes.CookingPending
                                    : OrderPreparationStepCodes.CookingStarted,
                                Name = "普客开始料理",
                                Ok = true,
                                Skipped = cookingResult.ExistingJob,
                                Message = cookingResult.Message,
                            });
                            if (!string.IsNullOrWhiteSpace(cookingResult.QteMessage))
                            {
                                result.Steps.Add(new OrderPreparationStep
                                {
                                    Name = "料理 QTE",
                                    Ok = true,
                                    Skipped = cookingResult.QteSkipped,
                                    Message = cookingResult.QteMessage,
                                });
                            }
                            AddSkipped(result, "普客送达料理", autoDeliverCookedFood
                                ? "料理已开始制作，完成后会自动直接送达顾客。"
                                : "料理已开始制作，自动送达料理未开启，完成后保留在厨具中等待手动处理。");
                        }
                        else
                        {
                            if (cookingResult.Waiting)
                            {
                                AddSkipped(result, "普客开始料理", cookingResult.Message, cookingResult.Code);
                            }
                            else
                            {
                                AddFailure(result, "普客开始料理", cookingResult.Message, cookingResult.Code);
                                if (request.StopOnError || IsAutomationSafetyBarrierCode(cookingResult.Code)) return Finish(result);
                            }
                        }
                    }
                }
            }
            else
            {
                AddSkipped(result, "普客料理", $"普客订单尚未获得目标料理 {request.RecipeName}（料理 #{expectedFoodId}），自动制作料理已关闭。");
            }
        }

        if (deliveredNormalItemCount > evaluatedNormalItemCount
            && autoCompleteOrder
            && !yuumaSettlement)
        {
            using var settleTiming = RuntimePerformanceDiagnostics.MeasureStage("action.normal.settle");
            result.Automation.Stage = "order";
            var freshRuntimeOrder = FindRuntimeNormalOrder(request);
            if (!TryEvaluateMatchedAutomationOrderIfReady(
                    result,
                    request,
                    freshRuntimeOrder,
                    "触发普客评价",
                    "当前普客订单",
                    orderAutomationTarget))
            {
                return Finish(result);
            }

            if (!EnsureAutomationSessionActive(result, sessionGeneration, "普客料理成为最终项目并触发评价后"))
            {
                return Finish(result);
            }

            if (result.CompletedOrder)
            {
                return Finish(result);
            }

            evaluatedNormalItemCount = deliveredNormalItemCount;
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "普客料理处理后")) return Finish(result);

        result.ServedFood = ReadOrderServedFood(runtimeOrder.Order) != null;
        result.ServedBeverage = ReadOrderServedBeverage(runtimeOrder.Order) != null;
        if (!AddPatientRecoveryStepIfNeeded(result, runtimeOrder, deliveredNormalItemCount))
        {
            return Finish(result);
        }

        if (!EnsureAutomationSessionActive(result, sessionGeneration, "普客恢复耐心后")) return Finish(result);

        if (autoCompleteOrder)
        {
            result.Automation.Stage = "order";
        }

        // 此最终评价分支可能同步进入游戏结算；计时包含原结果收尾，仍在原调用栈内结束。
        using var finalSettlementTiming = RuntimePerformanceDiagnostics.MeasureStage("action.normal.settle");
        if (yuumaSettlement)
        {
            AddSkipped(
                result,
                "触发普客评价",
                "血池地狱订单只由料理锅次的精确结算事务评价；当前没有已完成的结算事务时等待下一轮。",
                OrderPreparationStepCodes.CookingPending);
        }
        else if (autoCompleteOrder && RequiresNativeWackyKoishiBossEvaluationEntry(request))
        {
            if (!TryEvaluateWackyKoishiBossOrderIfReady(result, request, runtimeOrder, "触发普客评价", "当前普客订单", orderAutomationTarget))
            {
                return Finish(result);
            }
        }
        else if (autoCompleteOrder)
        {
            if (IsWackyKoishiBossRequest(request))
            {
                AppendWackyBossRuntimeDiagnostic("normal-evaluate-generic", request, runtimeOrder, "call-generic-evaluate", "Koishi boss clue-stage order uses regular order evaluation.");
            }

            if (IsYuyukoBossRequest(request))
            {
                if (!TryEvaluateYuyukoChallengeOrderIfReady(result, request, runtimeOrder, "触发普客评价", "当前普客订单", orderAutomationTarget, reacquireLiveOrder: false))
                {
                    return Finish(result);
                }
            }
            else if (!TryEvaluateOrderIfReady(result, runtimeOrder, "触发普客评价", "当前普客订单", orderAutomationTarget))
            {
                return Finish(result);
            }
        }
        else
        {
            AddSkipped(result, "触发普客评价", "设置已关闭。");
        }

        EnsureAutomationSessionActive(result, sessionGeneration, "普客触发评价后");
        return Finish(result);
    }

    /// <summary>
    /// 轮询自动料理 job，并按订单场景边界处理本锅成品。
    /// </summary>
    /// <returns>本轮产生的用户可见自动化消息。</returns>
    /// <remarks>
    /// 该方法由 Overlay 的 Update 循环调用，必须保持轻量且容忍游戏对象临时不可用。
    /// job 的锅次、成品可读性、制作进展和送达等待均有明确边界，终态只释放 Mod 所有权。
    /// </remarks>
    public static AutomationCookingProcessResult ProcessAutomationCookingJobs(bool timeoutEligible = true)
    {
        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (!automationGate.Allowed)
        {
            return HandleBlockedAutomationCookingJobs(automationGate);
        }

        var sessionGeneration = automationGate.Generation;
        var messages = new List<string>();
        var changed = false;
        RuntimeNightBusinessAutomationGateSnapshot? interruptedGate = null;
        lock (AutomationCookingJobLock)
        {
            for (var i = AutomationCookingJobs.Count - 1; i >= 0; i--)
            {
                var currentGate = RuntimeNightBusinessAutomationGate.Refresh();
                if (!currentGate.Allowed || currentGate.Generation != sessionGeneration)
                {
                    interruptedGate = currentGate;
                    break;
                }

                var job = AutomationCookingJobs[i];
                var previousState = job.Tracker.State;
                var previousOutcome = job.Tracker.Outcome;
                var previousReason = job.Tracker.ReasonCode;
                var previousProgressBucket = ToProgressBucket(job.Tracker.LastProgress);
                var previousRetrySignature = job.BuildRetrySignature();
                (bool Remove, string Message, string Code) result;
                try
                {
                    result = TryProcessAutomationCookingJob(job, timeoutEligible);
                }
                catch (Exception ex)
                {
                    var message = $"{job.RecipeName} 自动料理任务发生未处理异常，已释放 Mod 所有权并保留厨具当前状态：{ex.GetBaseException().Message}";
                    RecordAutomationRuntimeEvent(
                        OrderPreparationStepCodes.CookingResultUnreadable,
                        job,
                        message,
                        outcome: "blocked",
                        reasonCode: "cooking-job-exception",
                        terminal: true);
                    result = (true, message, OrderPreparationStepCodes.CookingResultUnreadable);
                }

                var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
                var checkpointGate = RuntimeNightBusinessAutomationGate.Refresh();
                if (!checkpointGate.Allowed
                    || checkpointGate.Generation != sessionGeneration
                    || !lifecycle.IsActive
                    || lifecycle.Generation != sessionGeneration
                    || i >= AutomationCookingJobs.Count
                    || !ReferenceEquals(AutomationCookingJobs[i], job))
                {
                    if (!checkpointGate.Allowed || checkpointGate.Generation != sessionGeneration)
                    {
                        interruptedGate = checkpointGate;
                    }
                    changed = true;
                    break;
                }

                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    messages.Add(result.Message);
                    AppendAutomationLog("job", job.Target, job.FormatLogContext(result.Message));
                }

                if (result.Remove)
                {
                    AppendAutomationLog("job-remove", job.Target, job.FormatLogContext($"age={(DateTime.UtcNow - job.CreatedAtUtc).TotalSeconds:F1}s; code={result.Code}"));
                    AutomationCookingJobs.RemoveAt(i);
                    changed = true;
                }
                else if (!string.Equals(previousState, job.Tracker.State, StringComparison.Ordinal)
                         || !string.Equals(previousOutcome, job.Tracker.Outcome, StringComparison.Ordinal)
                         || !string.Equals(previousReason, job.Tracker.ReasonCode, StringComparison.Ordinal)
                         || previousProgressBucket != ToProgressBucket(job.Tracker.LastProgress)
                         || !string.Equals(previousRetrySignature, job.BuildRetrySignature(), StringComparison.Ordinal))
                {
                    changed = true;
                }
            }
        }

        if (interruptedGate.HasValue)
        {
            var blockedResult = HandleBlockedAutomationCookingJobs(interruptedGate.Value);
            if (blockedResult.Messages.Count > 0) messages.AddRange(blockedResult.Messages);
            changed |= blockedResult.Changed;
        }

        return new AutomationCookingProcessResult(messages, changed);
    }

    private static AutomationCookingProcessResult HandleBlockedAutomationCookingJobs(
        RuntimeNightBusinessAutomationGateSnapshot automationGate)
    {
        if (!string.Equals(
                automationGate.BlockReason,
                RuntimeNightBusinessAutomationGate.TutorialActiveReason,
                StringComparison.Ordinal))
        {
            SuspendAutomationCookingJobClocks();
            return new AutomationCookingProcessResult(Array.Empty<string>(), false);
        }

        var released = ClearAutomationCookingJobs(
            RuntimeNightBusinessAutomationGate.TutorialActiveReason);
        if (released <= 0)
        {
            return new AutomationCookingProcessResult(Array.Empty<string>(), false);
        }

        return new AutomationCookingProcessResult(
            new[] { $"当前为教学经营，自动化已暂停；已释放 {released} 个自动料理任务的 Mod 所有权，厨具和成品保持原状。" },
            true);
    }

    private static void SuspendAutomationCookingJobClocks()
    {
        var observedAtUtc = DateTime.UtcNow;
        lock (AutomationCookingJobLock)
        {
            foreach (var job in AutomationCookingJobs)
            {
                job.DeliveryTimeoutClock.Observe(observedAtUtc, eligible: false);
                job.FoodDeliveryEvaluationCloseoutTracker?.Suspend(observedAtUtc);
                job.ManualHandoffMissingOrderClock.Observe(observedAtUtc, eligible: false);
                job.ManualHandoffReadFailureClock.Observe(observedAtUtc, eligible: false);
                job.Tracker.Suspend(observedAtUtc);
            }
        }
    }

    private static int ToProgressBucket(float progress)
    {
        return progress < 0f ? -1 : Math.Clamp((int)Math.Floor(progress * 10f), 0, 10);
    }

    private static string FormatNormalSelectionMessage(OrderPreparationRequest request, string guestName)
    {
        var matchFoodId = request.MatchFoodId >= 0 ? request.MatchFoodId : request.FoodId;
        var matchBeverageId = request.MatchBeverageId >= 0 ? request.MatchBeverageId : request.BeverageId;
        var targetChanged = (matchFoodId >= 0 && request.FoodId >= 0 && matchFoodId != request.FoodId)
            || (matchBeverageId >= 0 && request.BeverageId >= 0 && matchBeverageId != request.BeverageId)
            || request.ExtraIngredientIds.Count > 0;
        var message = $"桌 {request.DeskCode + 1} · {guestName} · 料理 {request.RecipeName}";
        if (!targetChanged && string.IsNullOrWhiteSpace(request.ExecutionMode) && string.IsNullOrWhiteSpace(request.ExecutionReason)) return message;

        var details = new List<string>();
        if (targetChanged)
        {
            details.Add($"原订单 料理 #{matchFoodId} / 酒水 #{matchBeverageId}");
            details.Add($"执行 料理 #{request.FoodId} / 酒水 #{request.BeverageId}");
            if (request.ExtraIngredientIds.Count > 0)
            {
                details.Add($"加料 #{string.Join(",#", request.ExtraIngredientIds)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.ExecutionMode))
        {
            details.Add($"执行模式 {request.ExecutionMode.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(request.ExecutionReason))
        {
            details.Add(request.ExecutionReason.Trim());
        }

        return $"{message}（{string.Join("；", details)}）";
    }

    /// <summary>
    /// 在明确的运行时生命周期终点释放全部自动料理 job 的 Mod 所有权。
    /// </summary>
    /// <returns>被释放的 job 数量。</returns>
    public static int ClearAutomationCookingJobs(string reasonCode)
    {
        lock (AutomationCookingJobLock)
        {
            var released = 0;
            for (var index = AutomationCookingJobs.Count - 1; index >= 0; index--)
            {
                var job = AutomationCookingJobs[index];
                RecordAutomationRuntimeEvent(
                    OrderPreparationStepCodes.CookingCancelled,
                    job,
                    $"{job.RecipeName} 自动料理任务已随运行时生命周期结束；厨具和成品保持原状。",
                    outcome: "cancelled",
                    reasonCode: reasonCode,
                    terminal: true);
                AutomationCookingJobs.RemoveAt(index);
                released++;
            }

            return released;
        }
    }

    private static OrderPreparationResult BuildAutomationGateUnavailableResult(
        OrderPreparationRequest request,
        string targetKind,
        RuntimeNightBusinessAutomationGateSnapshot automationGate)
    {
        var message = BuildAutomationGateMessage(automationGate);
        var reasonCode = string.IsNullOrWhiteSpace(automationGate.BlockReason)
            ? RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason
            : automationGate.BlockReason;
        var result = new OrderPreparationResult
        {
            Ok = false,
            Error = message,
            Order = new OrderPreparationOrder
            {
                TraceId = request.TraceId,
                DeskCode = request.DeskCode,
                GuestId = request.GuestId,
                GuestName = request.GuestName,
                FoodTag = request.FoodTag,
                BeverageTag = request.BeverageTag,
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };
        result.Automation.Outcome = string.Equals(
                reasonCode,
                RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason,
                StringComparison.Ordinal)
            ? "cancelled"
            : "interrupted";
        result.Automation.Stage = "runtime";
        result.Automation.ReasonCode = reasonCode;
        result.Automation.RetryAfterMs = 0;
        result.Steps.Add(new OrderPreparationStep
        {
            Code = reasonCode,
            Name = targetKind == "normal" ? "普客经营会话检查" : "稀客经营会话检查",
            Ok = false,
            Message = message,
        });
        return result;
    }

    private static OrderPreparationResult? BuildAutomationConfigurationInvalidResult(
        OrderPreparationRequest request,
        AutomationOrderActionKind actionKind)
    {
        string error;
        var lifecycleInvalid = request.OrderLifecycleSequence <= 0;
        if (lifecycleInvalid)
        {
            error = "订单请求缺少正的活动生命周期序列；未执行任何游戏副作用。";
        }
        else if (AutomationOrderConfigurationPolicy.TryValidate(
                actionKind,
                request.AutoTakeBeverage,
                request.AutoCollectCooking,
                request.AutoDeliverFood,
                request.AutoCompleteOrder,
                out error))
        {
            return null;
        }

        var result = new OrderPreparationResult
        {
            Error = error,
            Order = new OrderPreparationOrder
            {
                TraceId = request.TraceId,
                DeskCode = request.DeskCode,
                GuestId = request.GuestId,
                GuestName = request.GuestName,
                FoodTag = request.FoodTag,
                BeverageTag = request.BeverageTag,
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };
        result.Steps.Add(new OrderPreparationStep
        {
            Code = lifecycleInvalid
                ? OrderPreparationStepCodes.OrderLifecycleMismatch
                : OrderPreparationStepCodes.AutomationConfigurationInvalid,
            Name = lifecycleInvalid ? "校验订单生命周期" : "校验自动化配置",
            Ok = false,
            Message = error,
        });
        return Finish(result);
    }

    private static bool EnsureAutomationSessionActive(
        OrderPreparationResult result,
        long expectedGeneration,
        string checkpoint)
    {
        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (automationGate.Allowed && automationGate.Generation == expectedGeneration) return true;

        var reasonCode = string.IsNullOrWhiteSpace(automationGate.BlockReason)
            ? RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason
            : automationGate.BlockReason;
        var message = $"{BuildAutomationGateMessage(automationGate)}（检查点：{checkpoint}）";
        AddFailure(
            result,
            "自动化运行时检查",
            message,
            reasonCode);
        result.Error = message;
        return false;
    }

    private static string BuildAutomationGateMessage(RuntimeNightBusinessAutomationGateSnapshot automationGate)
    {
        return automationGate.BlockReason switch
        {
            RuntimeNightBusinessAutomationGate.TutorialActiveReason =>
                $"当前为教学经营（会话 {automationGate.Generation}），自动化已暂停，未执行后续游戏操作。",
            RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason =>
                $"暂时无法严格确认教学状态（会话 {automationGate.Generation}），自动化保持暂停，未执行后续游戏操作。",
            _ =>
                $"夜间经营运行时不可用（阶段 {RuntimeNightBusinessLifecycle.Snapshot.Phase}，会话 {automationGate.Generation}），未执行后续游戏操作。",
        };
    }

    private static void AppendAutomationLog(string action, CookingCollectionTarget? target, string message)
    {
        // 该公共日志出口不新写日志；只把现有同步 sink 的等待单独计时，便于与动作总量区分。
        using var timing = RuntimePerformanceDiagnostics.MeasureStage("action.log");
        // start-ok 仅在已验证游戏厨具且成功登记自动锅次后发出。沿用当次绑定的纯值身份，
        // 不为诊断重读 Unity，也不把发送开锅请求/扣料尝试误当成已成功开锅。
        if (action == "start-ok" && target?.OrderBinding is { } bound)
            RuntimePerformanceDiagnostics.ObserveRegisteredCook(bound.BusinessGeneration, bound.LifecycleSequence,
                target.Kind == CookingCollectionTargetKind.NormalOrder, target.TraceId);
        AggregateModLogService.AppendAutomation(action, target?.ToLogContext(), message);
    }

    private static string ResolveRequestTraceId(OrderTraceKind kind, OrderPreparationRequest request)
    {
        var stableKey = kind == OrderTraceKind.Normal
            ? string.IsNullOrWhiteSpace(request.OrderKey)
                ? $"normal:{request.DeskCode}|{request.GuestName}|{(request.MatchFoodId >= 0 ? request.MatchFoodId : request.FoodId)}|{(request.MatchBeverageId >= 0 ? request.MatchBeverageId : request.BeverageId)}"
                : $"normal:{request.OrderKey}"
            : BuildRareOrderStableKey(request);
        return RuntimeOrderTraceIdService.GetRequestTraceId(kind, request.TraceId, stableKey);
    }

    private static string BuildRareOrderStableKey(OrderPreparationRequest request)
    {
        var foodTagId = request.FoodTagId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        var beverageTagId = request.BeverageTagId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        var guestIdentity = request.RuntimeGuestId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return $"rare:{request.DeskCode}|{guestIdentity}|{foodTagId}|{beverageTagId}";
    }

    private static CookingCollectionTarget BuildRareAutomationTarget(
        OrderPreparationRequest request,
        int? expectedFoodId = null)
    {
        var foodId = expectedFoodId ?? request.FoodId;
        return CookingCollectionTarget.ForRareOrder(request, foodId);
    }

    private static CookingCollectionTarget BuildNormalAutomationTarget(
        OrderPreparationRequest request,
        string traceId,
        string guestName,
        int expectedFoodId,
        int? resolvedRecipeId = null)
    {
        var recipeId = resolvedRecipeId ?? request.RecipeId;
        return CookingCollectionTarget.ForNormalOrder(
            request.OrderKey,
            traceId,
            request.OrderLifecycleSequence,
            request.MatchFoodId,
            request.MatchBeverageId,
            expectedFoodId,
            request.RecipeName,
            request.DeskCode,
            guestName,
            request.BeverageId,
            request.BeverageName,
            recipeId,
            request.ExtraIngredientIds,
            request.PredictedFoodTags,
            request.ExpectedFoodModifierTags,
            ReadRequestedSpecialFoodTargetPolicy(request),
            request.SpecialTargetRevision,
            request.AllowYuumaControlledProgression,
            request.SpecialBusinessRole,
            request.ExecutionMode,
            request.ExecutionReason,
            request.RuntimeGuestId,
            request.FoodTagId,
            request.BeverageTagId);
    }

    private static bool TryBindCookingTargetRuntimeOrder(
        CookingCollectionTarget target,
        RuntimeOrderMatch runtimeOrder,
        out string diagnostic)
    {
        var lifecycleBefore = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleBefore.IsActive || lifecycleBefore.Generation <= 0)
        {
            diagnostic = "night-business lifecycle is not active";
            return false;
        }

        var resolution = RuntimeOrderTypeResolver.Resolve(runtimeOrder.Order);
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            diagnostic = $"exact concrete order kind unavailable: {resolution.Reason}";
            return false;
        }

        if (runtimeOrder.Controller == null
            || runtimeOrder.OrderLifecycleSequence <= 0
            || !TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer)
            || orderPointer == 0
            || !TryReadNativeObjectPointer(runtimeOrder.Controller, out var controllerPointer)
            || controllerPointer == 0)
        {
            diagnostic = "exact order/controller native identity or captured lifecycle sequence unavailable";
            return false;
        }

        if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                target.RequestedOrderLifecycleSequence,
                runtimeOrder.OrderLifecycleSequence))
        {
            diagnostic = "request lifecycle does not match the fresh captured order lifecycle: "
                + $"requested={target.RequestedOrderLifecycleSequence}; "
                + $"captured={runtimeOrder.OrderLifecycleSequence}";
            return false;
        }

        var lifecycleAfter = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleAfter.IsActive
            || lifecycleAfter.Generation != lifecycleBefore.Generation)
        {
            diagnostic = "night-business generation changed while binding the order receipt identity";
            return false;
        }

        if (!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                lifecycleAfter.Generation,
                resolution.Kind,
                orderPointer,
                controllerPointer,
                out var activeLifecycleSequence))
        {
            diagnostic = "exact order/controller identity has no active binding lifecycle";
            return false;
        }

        if (activeLifecycleSequence != runtimeOrder.OrderLifecycleSequence)
        {
            diagnostic = "captured order lifecycle was replaced before the cooking target could bind: "
                + $"captured={runtimeOrder.OrderLifecycleSequence}; active={activeLifecycleSequence}";
            return false;
        }

        var token = new RuntimeOrderBindingToken(
            lifecycleAfter.Generation,
            resolution.Kind,
            orderPointer,
            controllerPointer,
            runtimeOrder.OrderLifecycleSequence);
        if (!target.TryBindRuntimeOrder(token))
        {
            diagnostic = "cooking target already carries a different exact runtime order identity";
            return false;
        }

        // 普通订单不受稀客调度约束。启用名单时，原生绑定只能补充给同一个公开身份，
        // 禁止桌号复用、旧生命周期或绑定 ABA 把暂停授权转移到另一笔订单。
        if (target.Kind == CookingCollectionTargetKind.RareOrder
            && RuntimeAutomationControlState.SnapshotManagedRareGuestIds().Count > 0)
        {
            var identity = new RuntimeRareGuestParticipationOrderIdentity(
                token.BusinessGeneration, target.TraceId, token.LifecycleSequence, target.GuestId ?? -1);
            if (!RuntimeRareGuestParticipationState.TryEnrichCurrentBinding(identity, token, out var decision))
            {
                diagnostic = "稀客调度绑定不可用：" + decision.Message;
                return false;
            }
        }
        diagnostic = $"generation={token.BusinessGeneration}; kind={token.OrderKind}; "
            + $"order=0x{(long)token.OrderPointer:X}; controller=0x{(long)token.ControllerPointer:X}; "
            + $"orderLifecycle={token.LifecycleSequence}";
        if (!TryValidateMizuchiCookingTargetFresh(
                target,
                "cooking-target-lifecycle",
                out var mizuchiDiagnostic))
        {
            diagnostic += $"; Mizuchi={mizuchiDiagnostic}";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(mizuchiDiagnostic))
        {
            diagnostic += $"; Mizuchi={mizuchiDiagnostic}";
        }
        return true;
    }

    private static bool TryMatchRuntimeOrderBinding(
        RuntimeOrderBindingToken? binding,
        object? order,
        object? controller,
        out string diagnostic)
    {
        if (!binding.HasValue)
        {
            diagnostic = "cooking target has no exact runtime order binding";
            return false;
        }

        var token = binding.Value;
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive || lifecycle.Generation != token.BusinessGeneration)
        {
            diagnostic = $"night-business generation mismatch: expected={token.BusinessGeneration}; "
                + $"actual={lifecycle.Generation}; active={lifecycle.IsActive}";
            return false;
        }

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.Resolved
            || resolution.Kind != token.OrderKind
            || resolution.ReadableOrder == null)
        {
            diagnostic = $"concrete order mismatch: expected={token.OrderKind}; "
                + $"actual={resolution.Kind}; resolved={resolution.Resolved}; reason={resolution.Reason}";
            return false;
        }

        if (!TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer)
            || orderPointer != token.OrderPointer)
        {
            diagnostic = $"native order mismatch: expected=0x{(long)token.OrderPointer:X}; "
                + $"actual=0x{(long)orderPointer:X}";
            return false;
        }

        nint controllerPointer = 0;
        if (controller == null
            || !TryReadNativeObjectPointer(controller, out controllerPointer)
            || controllerPointer != token.ControllerPointer)
        {
            diagnostic = $"native controller mismatch: expected=0x{(long)token.ControllerPointer:X}; "
                + $"actual=0x{(long)controllerPointer:X}";
            return false;
        }

        if (!RuntimeOrderTerminalReceiptStore.MatchesActiveLifecycle(token))
        {
            diagnostic = $"order lifecycle is no longer active or was replaced: expected={token.LifecycleSequence}";
            return false;
        }

        diagnostic = $"generation={token.BusinessGeneration}; kind={token.OrderKind}; "
            + $"order=0x{(long)token.OrderPointer:X}; controller=0x{(long)token.ControllerPointer:X}; "
            + $"orderLifecycle={token.LifecycleSequence}";
        return true;
    }

    private static bool TryValidateCookingTargetOrderLifecycle(
        CookingCollectionTarget target,
        string checkpoint,
        out string diagnostic)
    {
        if (!target.OrderBinding.HasValue)
        {
            diagnostic = "cooking target has no exact runtime order binding";
            return false;
        }

        var token = target.OrderBinding.Value;
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive || lifecycle.Generation != token.BusinessGeneration)
        {
            diagnostic = $"night-business generation mismatch: expected={token.BusinessGeneration}; "
                + $"actual={lifecycle.Generation}; active={lifecycle.IsActive}";
            return false;
        }

        if (!RuntimeOrderTerminalReceiptStore.MatchesActiveLifecycle(token))
        {
            diagnostic = $"order lifecycle is no longer active: expected={token.LifecycleSequence}";
            return false;
        }

        diagnostic = $"generation={token.BusinessGeneration}; kind={token.OrderKind}; "
            + $"order=0x{(long)token.OrderPointer:X}; controller=0x{(long)token.ControllerPointer:X}; "
            + $"orderLifecycle={token.LifecycleSequence}";
        if (!TryValidateMizuchiCookingTargetFresh(
                target,
                checkpoint,
                out var mizuchiDiagnostic))
        {
            diagnostic += $"; Mizuchi={mizuchiDiagnostic}";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(mizuchiDiagnostic))
        {
            diagnostic += $"; Mizuchi={mizuchiDiagnostic}";
        }
        return true;
    }

    private static bool TryReadYuumaOrderDeliveryState(
        object order,
        out object? servedFood,
        out object? foodInAir,
        out object? servedBeverage,
        out object? beverageInAir,
        out string diagnostic)
    {
        var foodRead = TryReadOrderServedItem(
            order,
            RuntimeDeliveryItemKind.Food,
            out servedFood,
            out var foodDiagnostic);
        var foodInAirRead = TryReadOrderInAirItem(
            order,
            RuntimeDeliveryItemKind.Food,
            out foodInAir,
            out var foodInAirDiagnostic);
        var beverageRead = TryReadOrderServedItem(
            order,
            RuntimeDeliveryItemKind.Beverage,
            out servedBeverage,
            out var beverageDiagnostic);
        var beverageInAirRead = TryReadOrderInAirItem(
            order,
            RuntimeDeliveryItemKind.Beverage,
            out beverageInAir,
            out var beverageInAirDiagnostic);
        diagnostic =
            $"food={foodDiagnostic}; foodInAir={foodInAirDiagnostic}; "
            + $"beverage={beverageDiagnostic}; beverageInAir={beverageInAirDiagnostic}";
        return foodRead && foodInAirRead && beverageRead && beverageInAirRead;
    }

    private static void RecordOrderSafetyBarrierIfNeeded(
        string code,
        CookingCollectionTarget target,
        string message)
    {
        if (code is not (OrderPreparationStepCodes.BeverageDeliveryCommitUncertain
            or OrderPreparationStepCodes.FoodDeliveryCommitUncertain
            or OrderPreparationStepCodes.OrderEvaluationCommitUncertain
            or OrderPreparationStepCodes.OrderEvaluationTargetMismatch
            or OrderPreparationStepCodes.MizuchiContractMismatch
            or OrderPreparationStepCodes.OrderEvaluationCloseoutUnresolved))
        {
            return;
        }

        RecordAutomationRuntimeEvent(
            code,
            target,
            message,
            outcome: "blocked",
            reasonCode: code,
            terminal: true);
    }

    private static bool TryApplyUnresolvedAutomationSafetyBarrier(
        OrderPreparationResult result,
        CookingCollectionTarget target)
    {
        var targetIdentity = BuildAutomationSafetyTargetIdentity(target);
        AutomationSafetyBarrierRecord? barrier;
        lock (AutomationCookingJobLock)
        {
            UnresolvedAutomationSafetyBarriers.TryGetLatest(targetIdentity, out barrier);
        }

        if (barrier == null) return false;
        result.Automation.Stage = barrier.Stage;
        AddFailure(
            result,
            "需要人工确认",
            $"该订单仍有需要核对的游戏操作结果（事件 #{barrier.Sequence}）：{barrier.Message} 请检查游戏状态并在伴随窗口点击“确认已人工处理”；确认成功前不会再次执行该订单。",
            barrier.Code);
        return true;
    }

    private static bool TryGetUnresolvedAutomationSafetyBarrier(
        CookingCollectionTarget target,
        out AutomationSafetyBarrierRecord? barrier)
    {
        var targetIdentity = BuildAutomationSafetyTargetIdentity(target);
        lock (AutomationCookingJobLock)
        {
            return UnresolvedAutomationSafetyBarriers.TryGetLatest(targetIdentity, out barrier);
        }
    }

    private static string BuildAutomationSafetyTargetIdentity(CookingCollectionTarget target)
    {
        if (!target.OrderBinding.HasValue)
        {
            throw new InvalidOperationException(
                "Automation safety barriers require an exact runtime order lifecycle binding.");
        }

        var token = target.OrderBinding.Value;
        var expectedKind = target.Kind == CookingCollectionTargetKind.RareOrder
            ? RuntimeOrderKind.Special
            : RuntimeOrderKind.Normal;
        if (token.BusinessGeneration <= 0
            || token.OrderKind != expectedKind
            || token.OrderPointer == 0
            || token.ControllerPointer == 0
            || token.LifecycleSequence <= 0)
        {
            throw new InvalidOperationException(
                "Automation safety barrier target carries an invalid runtime order lifecycle binding.");
        }

        return AutomationSafetyBarrierRegistry.BuildOrderLifecycleTargetIdentity(
            token.BusinessGeneration,
            token.OrderKind.ToString(),
            token.OrderPointer,
            token.ControllerPointer,
            token.LifecycleSequence);
    }

    private static long RecordAutomationRuntimeEvent(
        string code,
        CookingCollectionTarget target,
        string message,
        int actualFoodId = -1,
        IReadOnlyList<string>? targetFoodTags = null,
        IReadOnlyList<string>? actualFoodTags = null,
        AutomationCookingJob? job = null,
        string outcome = "",
        string reasonCode = "",
        bool terminal = false)
    {
        if (string.IsNullOrWhiteSpace(code)) return 0;

        lock (AutomationCookingJobLock)
        {
            var requestsSafetyBarrier = terminal
                && string.Equals(outcome, "blocked", StringComparison.Ordinal)
                && IsAutomationSafetyBarrierCode(code);
            var orderBinding = target.OrderBinding;
            var businessLifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            var canRegisterSafetyBarrier = requestsSafetyBarrier
                && orderBinding.HasValue
                && businessLifecycle.IsActive
                && businessLifecycle.Generation == orderBinding.Value.BusinessGeneration;
            var effectiveOutcome = requestsSafetyBarrier && !canRegisterSafetyBarrier
                ? "cancelled"
                : outcome;
            var effectiveReasonCode = requestsSafetyBarrier && !canRegisterSafetyBarrier
                ? "business-lifecycle-ended"
                : string.IsNullOrWhiteSpace(reasonCode) ? code : reasonCode;
            var effectiveMessage = requestsSafetyBarrier && !canRegisterSafetyBarrier
                ? message + " 本次营业已结束；已保留诊断记录，无需为此项单独确认。"
                : message;

            AutomationRuntimeEventSequence++;
            var runtimeEvent = new AutomationRuntimeEvent
            {
                Sequence = AutomationRuntimeEventSequence,
                CreatedAtUtc = DateTime.UtcNow,
                Code = code,
                JobId = job?.JobId ?? "",
                Outcome = effectiveOutcome,
                ReasonCode = effectiveReasonCode,
                Terminal = terminal,
                Generation = job?.Generation ?? 0,
                CookerPhase = job?.Tracker.LastPhase ?? -1,
                CookerProgress = job?.Tracker.LastProgress ?? -1f,
                TargetKind = target.Kind == CookingCollectionTargetKind.RareOrder ? "rare" : "normal",
                TraceId = target.TraceId,
                OrderKey = target.OrderKey,
                OrderRuntimeKind = target.OrderBinding?.OrderKind.ToString() ?? "",
                OrderId = target.OrderBinding.HasValue
                    ? $"0x{(long)target.OrderBinding.Value.OrderPointer:X}"
                    : "",
                OrderControllerId = target.OrderBinding.HasValue
                    ? $"0x{(long)target.OrderBinding.Value.ControllerPointer:X}"
                    : "",
                OrderLifecycleSequence = target.OrderBinding?.LifecycleSequence ?? -1,
                DeskCode = target.DeskCode,
                GuestId = target.GuestId,
                GuestName = target.GuestName,
                FoodId = target.FoodId,
                FoodName = target.FoodName,
                BeverageId = target.BeverageId,
                BeverageName = target.BeverageName,
                RecipeId = target.RecipeId,
                ExtraIngredientIds = target.ExtraIngredientIds.ToList(),
                ActualFoodId = actualFoodId,
                TargetFoodTags = (targetFoodTags ?? Array.Empty<string>()).ToList(),
                ActualFoodTags = (actualFoodTags ?? Array.Empty<string>()).ToList(),
                Message = effectiveMessage,
            };
            AutomationRuntimeEvents.Add(runtimeEvent);

            if (canRegisterSafetyBarrier)
            {
                UnresolvedAutomationSafetyBarriers.Register(new AutomationSafetyBarrierRecord(
                    runtimeEvent.Sequence,
                    orderBinding!.Value.BusinessGeneration,
                    BuildAutomationSafetyTargetIdentity(target),
                    code,
                    code switch
                    {
                        OrderPreparationStepCodes.BeverageDeliveryCommitUncertain => "beverage",
                        OrderPreparationStepCodes.CookingStartUnowned => "cooking-start",
                        OrderPreparationStepCodes.OrderEvaluationCommitUncertain
                            or OrderPreparationStepCodes.OrderEvaluationTargetMismatch
                            or OrderPreparationStepCodes.MizuchiContractMismatch
                            or OrderPreparationStepCodes.OrderEvaluationCloseoutUnresolved => "order",
                        _ => "cooking-delivery",
                    },
                    message));
            }

            TrimAutomationRuntimeEventsLocked();

            return runtimeEvent.Sequence;
        }
    }

    public static int ClearAutomationSafetyBarriersForBusinessGeneration(long businessGeneration)
    {
        if (businessGeneration <= 0) return 0;

        lock (AutomationCookingJobLock)
        {
            var retiredSequences = UnresolvedAutomationSafetyBarriers
                .RetireBusinessGeneration(businessGeneration);
            if (retiredSequences.Count == 0) return 0;

            var retiredSet = retiredSequences.ToHashSet();
            AutomationRuntimeEvents.RemoveAll(runtimeEvent => retiredSet.Contains(runtimeEvent.Sequence));
            TrimAutomationRuntimeEventsLocked();
            return retiredSequences.Count;
        }
    }

    private static void TrimAutomationRuntimeEventsLocked()
    {
        while (AutomationRuntimeEvents.Count > MaxAutomationRuntimeEvents)
        {
            var removableIndex = AutomationRuntimeEvents.FindIndex(candidate =>
                !UnresolvedAutomationSafetyBarriers.Contains(candidate.Sequence));
            if (removableIndex < 0) break;
            AutomationRuntimeEvents.RemoveAt(removableIndex);
        }
    }

    private static long RecordAutomationRuntimeEvent(
        string code,
        AutomationCookingJob job,
        string message,
        int actualFoodId = -1,
        IReadOnlyList<string>? targetFoodTags = null,
        IReadOnlyList<string>? actualFoodTags = null,
        string outcome = "",
        string reasonCode = "",
        bool terminal = false)
    {
        return RecordAutomationRuntimeEvent(
            code,
            job.Target,
            message,
            actualFoodId,
            targetFoodTags,
            actualFoodTags,
            job,
            outcome,
            reasonCode,
            terminal);
    }

    private static OrderPreparationResult Fail(OrderPreparationResult result, string error)
    {
        result.Error = error;
        result.Ok = false;
        result.Prepared = false;
        result.Automation.Outcome = "fatal";
        result.Automation.Stage = "validation";
        result.Automation.ReasonCode = "request-validation-failed";
        result.Steps.Add(new OrderPreparationStep
        {
            Name = "准备校验",
            Ok = false,
            Message = error,
        });
        return result;
    }

    /// <summary>
    /// 将步骤列表归约为订单准备结果。
    /// </summary>
    /// <remarks>
    /// “选择订单”和“匹配订单”只代表定位成功，不算作真正准备行为；这样 UI 可以区分“已执行自动化”
    /// 与“仅确认目标存在”两类结果。
    /// </remarks>
    private static OrderPreparationResult Finish(OrderPreparationResult result)
    {
        result.Prepared = result.Steps.Any(step => step.Ok
            && !step.Skipped
            && step.Name != "选择订单"
            && step.Name != "选择普客订单"
            && step.Name != "匹配普客订单"
            && step.Name != "匹配运行时订单");
        result.Ok = result.Error == null && result.Steps.All(step => step.Ok || step.Skipped);
        if (!result.Ok && result.Error == null)
        {
            result.Error = result.Steps.FirstOrDefault(step => !step.Ok && !step.Skipped)?.Message;
        }

        ApplyStructuredAutomationOutcome(result);

        return result;
    }

    /// <summary>
    /// 酒水 setter、确认和原有评价/耐心处理完成之后，才允许尚未开锅的宿主请求退出。
    /// 不保存 request 或原生引用；下一次由宿主的新快照重新推荐、绑定身份并验证库存/厨具。
    /// 手工 API、专用结算、已有料理 job、失败或状态不明全部保留原完整路径。
    /// </summary>
    private static bool TryFinishAfterCommittedBeverage(OrderPreparationRequest request,
        OrderPreparationResult result, RuntimeOrderMatch runtimeOrder, CookingCollectionTarget? target,
        long generation, bool normal)
    {
        if (request.IsBusinessInputCurrent == null || !request.AutoStartCooking || target == null
            || runtimeOrder.Order == null || IsYuumaBossRequest(request) || IsYuyukoBossRequest(request)
            || RequestsDarkCuisine(request) || result.CompletedOrder) return false;
        var readable = TryReadOrderServedItem(runtimeOrder.Order, RuntimeDeliveryItemKind.Food, out var food, out _);
        var inAirReadable = TryReadOrderInAirItem(runtimeOrder.Order, RuntimeDeliveryItemKind.Food, out var inAir, out _);
        bool hasJob;
        lock (AutomationCookingJobLock)
            hasJob = AutomationCookingJobs.Any(job => IsSameCookingOrderIdentity(job.Target, target));
        if (!AutomationActionYieldPolicy.CanYield(true, request.OrderLifecycleSequence,
                result.ServedBeverage && result.Steps.Any(step => step.Code == OrderPreparationStepCodes.BeverageDelivered && step.Ok && !step.Skipped),
                request.AutoStartCooking, false, false, result.Steps.Any(step => !step.Ok && !step.Skipped),
                hasJob, readable && inAirReadable, food != null || inAir != null)) return false;
        // 普客原路径按本次送达数量恢复耐心；让帧不能遗漏，也不能留到下一请求重复执行。
        if (normal && !AddPatientRecoveryStepIfNeeded(result, runtimeOrder, 1))
        { Finish(result); return true; }
        if (!EnsureAutomationSessionActive(result, generation, "送酒事务完成并让出当前帧"))
        { Finish(result); return true; }
        Finish(result);
        if (!result.Ok) return true;
        result.Prepared = false;
        result.ServedFood = false;
        result.Automation.Outcome = "waiting";
        result.Automation.Stage = "cooking-start";
        result.Automation.ReasonCode = AutomationActionYieldPolicy.ReasonCode;
        result.Automation.RetryAfterMs = 0;
        AddSkipped(result, "等待下一帧料理准备", "酒水已确认送达；等待新的订单与库存快照后再验证并开始料理。");
        return true;
    }

    private static void ApplyStructuredAutomationOutcome(OrderPreparationResult result)
    {
        var codes = result.Steps
            .Select(step => step.Code)
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .ToHashSet(StringComparer.Ordinal);
        var blockedCode = result.Steps
            .Select(step => step.Code)
            .FirstOrDefault(IsAutomationSafetyBarrierCode);
        if (!string.IsNullOrWhiteSpace(blockedCode))
        {
            result.Automation.Outcome = "blocked";
            result.Automation.Stage = blockedCode switch
            {
                OrderPreparationStepCodes.BeverageDeliveryCommitUncertain => "beverage",
                OrderPreparationStepCodes.CookingStartUnowned => "cooking-start",
                OrderPreparationStepCodes.OrderEvaluationCommitUncertain
                    or OrderPreparationStepCodes.OrderEvaluationTargetMismatch
                    or OrderPreparationStepCodes.MizuchiContractMismatch
                    or OrderPreparationStepCodes.OrderEvaluationCloseoutUnresolved => "order",
                _ => "cooking-delivery",
            };
            result.Automation.ReasonCode = blockedCode;
            return;
        }

        var automationGateInterruptedCode = new[]
        {
            OrderPreparationStepCodes.NightBusinessTutorialActive,
            OrderPreparationStepCodes.NightBusinessTutorialStateUnavailable,
        }.FirstOrDefault(codes.Contains);
        if (!string.IsNullOrWhiteSpace(automationGateInterruptedCode))
        {
            result.Automation.Outcome = "interrupted";
            result.Automation.Stage = "runtime";
            result.Automation.ReasonCode = automationGateInterruptedCode;
            result.Automation.RetryAfterMs = 0;
            return;
        }

        if (codes.Contains(OrderPreparationStepCodes.AutomationConfigurationInvalid))
        {
            result.Automation.Outcome = "blocked";
            result.Automation.Stage = "configuration";
            result.Automation.ReasonCode = OrderPreparationStepCodes.AutomationConfigurationInvalid;
            result.Automation.RetryAfterMs = 0;
            return;
        }

        if (codes.Contains(OrderPreparationStepCodes.NightBusinessLifecycleUnavailable))
        {
            result.Automation.Outcome = "cancelled";
            result.Automation.Stage = "runtime";
            result.Automation.ReasonCode = OrderPreparationStepCodes.NightBusinessLifecycleUnavailable;
            result.Automation.RetryAfterMs = 0;
            return;
        }

        var interruptedCode = new[]
        {
            OrderPreparationStepCodes.CookingOwnershipLost,
            OrderPreparationStepCodes.CookingControllerReused,
            OrderPreparationStepCodes.CookingMismatchStored,
            OrderPreparationStepCodes.CookingTargetUnavailableStored,
        }.FirstOrDefault(codes.Contains);
        if (!string.IsNullOrWhiteSpace(interruptedCode))
        {
            result.Automation.Outcome = "interrupted";
            result.Automation.Stage = "cooking-delivery";
            result.Automation.ReasonCode = interruptedCode;
            result.Automation.RetryAfterMs = 500;
            return;
        }

        if (codes.Contains(OrderPreparationStepCodes.CookingCookerWaiting))
        {
            result.Automation.Outcome = "waiting";
            result.Automation.Stage = "cooking-start";
            result.Automation.ReasonCode = OrderPreparationStepCodes.CookingCookerWaiting;
            result.Automation.RetryAfterMs = 1000;
            return;
        }

        if (result.CompletedOrder)
        {
            result.Automation.Outcome = "completed";
            result.Automation.Stage = "order";
            result.Automation.ReasonCode = "order-completed";
            return;
        }

        var completedCookingCode = codes.Contains(OrderPreparationStepCodes.FoodDelivered)
            ? OrderPreparationStepCodes.FoodDelivered
            : codes.Contains(OrderPreparationStepCodes.CookingTargetAlreadyServedStored)
                ? OrderPreparationStepCodes.CookingTargetAlreadyServedStored
                : codes.Contains(OrderPreparationStepCodes.CookingManualHandoffCompleted)
                    ? OrderPreparationStepCodes.CookingManualHandoffCompleted
                    : codes.Contains(OrderPreparationStepCodes.CookingManualHandoffResolved)
                        ? OrderPreparationStepCodes.CookingManualHandoffResolved
                        : "";
        if (!string.IsNullOrWhiteSpace(completedCookingCode))
        {
            result.Automation.Outcome = "completed";
            result.Automation.Stage = "cooking-delivery";
            result.Automation.ReasonCode = completedCookingCode;
            return;
        }

        if (!result.Ok)
        {
            result.Automation.Outcome = "retryable-failure";
            result.Automation.ReasonCode = result.Steps.FirstOrDefault(step => !step.Ok && !step.Skipped)?.Code
                ?? "command-failed";
            if (string.IsNullOrWhiteSpace(result.Automation.ReasonCode)) result.Automation.ReasonCode = "command-failed";
            result.Automation.RetryAfterMs = 1000;
            return;
        }

        if (codes.Contains(OrderPreparationStepCodes.CookingPending))
        {
            result.Automation.Outcome = "waiting";
            result.Automation.Stage = "cooking-delivery";
            result.Automation.ReasonCode = OrderPreparationStepCodes.CookingPending;
            return;
        }

        // 新鲜库存可能在推荐计算后被其他订单消耗。只有本命令没有失败、没有开锅/任务
        // 证据，且确实走了扣料前缺料分支，才等待下一轮重规划，不累计开锅失败次数。
        // 已成功送酒的步骤和ServedBeverage事实仍保留；不能把整个命令说成没有副作用。
        if (codes.Contains(OrderPreparationStepCodes.CookingIngredientsWaiting)
            && !codes.Contains(OrderPreparationStepCodes.CookingStarted)
            && string.IsNullOrEmpty(result.Automation.JobId))
        {
            result.Automation.Outcome = "waiting";
            result.Automation.Stage = "cooking-start";
            result.Automation.ReasonCode = OrderPreparationStepCodes.CookingIngredientsWaiting;
            result.Automation.RetryAfterMs = 1000;
            return;
        }

        if (codes.Contains(OrderPreparationStepCodes.CookingStarted)
            || codes.Contains(OrderPreparationStepCodes.BeverageDelivered))
        {
            result.Automation.Outcome = "progressed";
            result.Automation.ReasonCode = codes.Contains(OrderPreparationStepCodes.CookingStarted)
                ? OrderPreparationStepCodes.CookingStarted
                : OrderPreparationStepCodes.BeverageDelivered;
            result.Automation.Stage = codes.Contains(OrderPreparationStepCodes.CookingStarted)
                ? "cooking-start"
                : "beverage";
            return;
        }

        result.Automation.Outcome = "waiting";
        result.Automation.ReasonCode = "no-action-required";
    }

    private static void AddFailure(OrderPreparationResult result, string name, string message, string code = "")
    {
        result.Steps.Add(new OrderPreparationStep
        {
            Code = code,
            Name = name,
            Ok = false,
            Message = message,
        });
    }

    private static bool IsAutomationSafetyBarrierCode(string code)
    {
        return code is OrderPreparationStepCodes.CookingTagsUnreadableStored
            or OrderPreparationStepCodes.BeverageDeliveryCommitUncertain
            or OrderPreparationStepCodes.FoodDeliveryCommitUncertain
            or OrderPreparationStepCodes.CookingResultUnreadable
            or OrderPreparationStepCodes.CookingDeliveryBlocked
            or OrderPreparationStepCodes.CookingStartUnowned
            or OrderPreparationStepCodes.CookingProgressStalled
            or OrderPreparationStepCodes.CookingProgressRegressed
            or OrderPreparationStepCodes.CookingDeliveryCommitUncertain
            or OrderPreparationStepCodes.CookingDeliveryCleanupBlocked
            or OrderPreparationStepCodes.CookingWarmerCommitUncertain
            or OrderPreparationStepCodes.CookingWarmerResetBlocked
            or OrderPreparationStepCodes.CookingManualHandoffUnreadable
            or OrderPreparationStepCodes.OrderEvaluationCommitUncertain
            or OrderPreparationStepCodes.OrderEvaluationTargetMismatch
            or OrderPreparationStepCodes.MizuchiContractMismatch
            or OrderPreparationStepCodes.OrderEvaluationCloseoutUnresolved;
    }

    private static void AddSkipped(OrderPreparationResult result, string name, string message, string code = "")
    {
        result.Steps.Add(new OrderPreparationStep
        {
            Code = code,
            Name = name,
            Ok = true,
            Skipped = true,
            Message = message,
        });
    }

    private sealed record AutomationWarmerCompletion(
        string Code,
        string Outcome,
        string ReasonCode,
        string MessagePrefix,
        int ActualFoodId,
        IReadOnlyList<string> TargetTags,
        IReadOnlyList<string> ActualTags,
        string DiagnosticEvent = "",
        bool RememberRejectedRecipe = false);

    private sealed record AutomationFoodDeliveryCompletion(
        string Message,
        int ActualFoodId,
        IReadOnlyList<string> TargetTags,
        IReadOnlyList<string> ActualTags);

    private enum AutomationFoodDeliveryEvaluationState
    {
        Pending,
        NotRequired,
        Completed,
        CommitUncertain,
        TargetMismatch,
        CloseoutUnresolved,
        OrderTerminated,
    }

    private sealed record RuntimeOrderEvaluationResult(
        bool Ok,
        bool Completed,
        bool Skipped,
        string Message,
        string Code = "");


    /// <summary>
    /// 等待料理完成并直接送达的上下文。
    /// </summary>
    private sealed class AutomationCookingJob
    {
        public string JobId { get; init; } = "";
        public RuntimeCookerReservation CookerReservation { get; init; }
        public nint ControllerPointer { get; init; }
        public long Generation { get; init; }
        public long ContentRevision { get; init; }
        public nint ChosenRecipePointer { get; init; }
        public string RecipeName { get; init; } = "";
        public DateTime CreatedAtUtc { get; init; }
        public CookingCollectionTarget Target { get; init; } = null!;
        public AutomationCookingJobTracker Tracker { get; init; } = new(0, DateTime.UtcNow, -1, 0f);
        public AutomationCookingControllerLease ControllerLease { get; } = new();
        public bool HoldsControllerReservation => ControllerLease.HoldsReservation;
        public bool AllowYuumaControlledProgression => Target.AllowYuumaControlledProgression;
        public string ControlState { get; set; } = "active";
        public string ControlReasonCode { get; set; } = "";
        public string ControlMessage { get; set; } = "";
        public long ControlAuthorityRevision { get; set; }
        public RuntimeAutomationControlStage ControlStage { get; set; } = RuntimeAutomationControlStage.FoodDelivery;
        public DateTime? ControlSuspendedAtUtc { get; set; }
        public bool ControlSuspended => !string.Equals(ControlState, "active", StringComparison.Ordinal);
        public bool ManualHandoffObserved { get; set; }
        public bool ManualHandoffExpired { get; set; }
        public long SpecialFoodTargetRevision { get; init; }
        public int ManualHandoffMissingOrderCount { get; set; }
        public int ManualHandoffReadFailureCount { get; set; }
        public AutomationEffectiveTimeoutClock ManualHandoffMissingOrderClock { get; init; } = new(DateTime.UtcNow, initiallyEligible: false);
        public AutomationEffectiveTimeoutClock ManualHandoffReadFailureClock { get; init; } = new(DateTime.UtcNow, initiallyEligible: false);
        public AutomationEffectiveTimeoutClock DeliveryTimeoutClock { get; init; } = new(DateTime.UtcNow, initiallyEligible: false);
        public nint CurrentResultPointer { get; set; }
        public string CookerBindingFailureCode { get; set; } = "";
        public string CookerBindingDiagnostic { get; set; } = "";
        public bool WarmerStoreCommitted => WarmerResetTracker.Committed;
        public bool WarmerStoreCommitUncertain => WarmerResetTracker.CommitUncertain;
        public string WarmerStoreStatus { get; set; } = "";
        public object? WarmerStoredFood { get; set; }
        public AutomationWarmerCompletion? WarmerCompletion { get; set; }
        public AutomationBoundedCleanupTracker WarmerResetTracker { get; } = new(MaxCookerCleanupAttempts);
        public int WarmerResetAttempts => WarmerResetTracker.AttemptCount;
        public bool FoodDeliveryCommitted => FoodDeliveryCleanupTracker.Committed;
        public bool FoodDeliveryCommitUncertain => FoodDeliveryCleanupTracker.CommitUncertain;
        public bool FoodDeliveryCleanupCompleted => FoodDeliveryCleanupTracker.Completed;
        public object? DeliveredFood { get; set; }
        public AutomationFoodDeliveryCompletion? FoodDeliveryCompletion { get; set; }
        public AutomationBoundedCleanupTracker FoodDeliveryCleanupTracker { get; } = new(MaxCookerCleanupAttempts);
        public int FoodDeliveryCleanupAttempts => FoodDeliveryCleanupTracker.AttemptCount;
        public string FoodDeliveryCleanupMessage { get; set; } = "";
        public bool FoodDeliveryCleanupTerminal { get; set; }
        public string FoodDeliveryCleanupTerminalCode { get; set; } = "";
        public AutomationFoodDeliveryEvaluationState FoodDeliveryEvaluationState { get; set; }
        public string FoodDeliveryEvaluationMessage { get; set; } = "";
        public string FoodDeliveryEvaluationCode { get; set; } = "";
        public AutomationOrderEvaluationCloseoutTracker? FoodDeliveryEvaluationCloseoutTracker { get; set; }
        public int MissingTargetCount { get; private set; }
        public TimeSpan? FirstMissingTargetAtEffectiveElapsed { get; private set; }
        public int MissingControllerCount { get; private set; }
        public TimeSpan? FirstMissingControllerAtEffectiveElapsed { get; private set; }
        public YuumaSettlementTransactionTracker YuumaSettlementTracker { get; } = new();

        public string TransactionStage
        {
            get
            {
                if (ManualHandoffExpired) return "manual-handoff-expired";
                if (ManualHandoffObserved) return "manual-handoff";
                if (FoodDeliveryCommitted)
                {
                    return FoodDeliveryCleanupCompleted || FoodDeliveryCleanupTerminal
                        ? "evaluation-receipt"
                        : "delivery-cleanup";
                }

                if (WarmerStoreCommitted || WarmerStoreCommitUncertain) return "warmer-cleanup";
                return Tracker.State;
            }
        }

        public string ControllerLeaseReleaseReason => ControllerLease.ReleaseReason switch
        {
            AutomationCookingControllerLeaseReleaseReason.None => "",
            AutomationCookingControllerLeaseReleaseReason.OrderTerminatedBeforeDelivery => "order-terminated-before-delivery",
            AutomationCookingControllerLeaseReleaseReason.ManualHandoff => "manual-handoff",
            AutomationCookingControllerLeaseReleaseReason.DeliveryCleanupCompleted => "delivery-cleanup-completed",
            AutomationCookingControllerLeaseReleaseReason.DeliveryCleanupTerminated => "delivery-cleanup-terminated",
            _ => throw new ArgumentOutOfRangeException(),
        };

        public (int Count, TimeSpan EffectiveAge) RecordDeliveryFailure(
            AutomationDeliveryFailureKind kind,
            TimeSpan effectiveElapsed)
        {
            if (kind == AutomationDeliveryFailureKind.MissingController)
            {
                FirstMissingControllerAtEffectiveElapsed ??= effectiveElapsed;
                MissingControllerCount++;
                MissingTargetCount = 0;
                FirstMissingTargetAtEffectiveElapsed = null;
                return (
                    MissingControllerCount,
                    effectiveElapsed - FirstMissingControllerAtEffectiveElapsed.Value);
            }

            FirstMissingTargetAtEffectiveElapsed ??= effectiveElapsed;
            MissingTargetCount++;
            MissingControllerCount = 0;
            FirstMissingControllerAtEffectiveElapsed = null;
            return (
                MissingTargetCount,
                effectiveElapsed - FirstMissingTargetAtEffectiveElapsed.Value);
        }

        public void ResetDeliveryFailures()
        {
            MissingTargetCount = 0;
            FirstMissingTargetAtEffectiveElapsed = null;
            MissingControllerCount = 0;
            FirstMissingControllerAtEffectiveElapsed = null;
        }

        public string FormatLogContext(string detail)
        {
            return $"jobId={JobId}; generation={Generation}; contentRevision={ContentRevision}; "
                + $"recipe=0x{(long)ChosenRecipePointer:X}; "
                + $"controller={CookerReservation.ControllerIndex}/0x{(long)ControllerPointer:X}"
                + $"@{CookerReservation.GridPosition}; result=0x{(long)CurrentResultPointer:X}; "
                + $"orderKind={Target.OrderBinding?.OrderKind}; "
                + $"order=0x{(long)(Target.OrderBinding?.OrderPointer ?? 0):X}; "
                + $"orderController=0x{(long)(Target.OrderBinding?.ControllerPointer ?? 0):X}; "
                + $"orderLifecycle={Target.OrderBinding?.LifecycleSequence ?? -1}; "
                + $"phase={Tracker.LastPhase}; progress={Tracker.LastProgress:F3}; "
                + $"transactionStage={TransactionStage}; controllerLease={(HoldsControllerReservation ? "held" : "released")}; "
                + $"controllerLeaseReleaseReason={ControllerLeaseReleaseReason}; "
                + $"evaluationAttempts={FoodDeliveryEvaluationCloseoutTracker?.AttemptCount ?? 0}; "
                + $"evaluationEffectiveSeconds={FoodDeliveryEvaluationCloseoutTracker?.EffectiveElapsed.TotalSeconds ?? 0:F1}; "
                + $"control={ControlState}/{ControlReasonCode}/{ControlStage}@{ControlAuthorityRevision}; "
                + $"specialTargetRevision={SpecialFoodTargetRevision}; "
                + $"allowYuumaControlledProgression={AllowYuumaControlledProgression}; "
                + $"handoffExpired={ManualHandoffExpired}; {detail}";
        }

        public string BuildRetrySignature()
        {
            return $"{Tracker.OwnershipObservationFailures}:{Tracker.RegressiveObservations}:"
                + $"{ControlState}:{ControlReasonCode}:{ControlStage}:{ControlAuthorityRevision}:"
                + $"{ManualHandoffObserved}:{ManualHandoffExpired}:"
                + $"{CookerBindingFailureCode}:"
                + $"{MissingTargetCount + MissingControllerCount}:{WarmerStoreCommitted}:{WarmerStoreCommitUncertain}:"
                + $"{WarmerResetAttempts}:{FoodDeliveryCommitted}:{FoodDeliveryCommitUncertain}:{FoodDeliveryCleanupAttempts}:"
                + $"{FoodDeliveryCleanupCompleted}:{FoodDeliveryCleanupTerminal}:"
                + $"{FoodDeliveryEvaluationState}:{FoodDeliveryEvaluationCloseoutTracker?.AttemptCount ?? 0}:"
                + $"{HoldsControllerReservation}:{ControllerLeaseReleaseReason}:"
                + $"{YuumaSettlementTracker.Stage}";
        }

        public AutomationCookingJobSnapshot ToSnapshot()
        {
            return new AutomationCookingJobSnapshot
            {
                JobId = JobId,
                TargetKind = Target.Kind == CookingCollectionTargetKind.RareOrder ? "rare" : "normal",
                TraceId = Target.TraceId,
                OrderKey = Target.OrderKey,
                DeskCode = Target.DeskCode,
                GuestId = Target.GuestId,
                GuestName = Target.GuestName,
                FoodId = Target.FoodId,
                FoodName = Target.FoodName,
                RecipeId = Target.RecipeId,
                State = Tracker.State,
                Outcome = Tracker.Outcome,
                ReasonCode = Tracker.ReasonCode,
                TransactionStage = TransactionStage,
                SpecialTargetRevision = SpecialFoodTargetRevision,
                AllowYuumaControlledProgression = AllowYuumaControlledProgression,
                ControlState = ControlState,
                ControlReasonCode = ControlReasonCode,
                ControlMessage = ControlMessage,
                ControlAuthorityRevision = ControlAuthorityRevision,
                ControlStage = ControlStage.ToString(),
                ControlSuspendedAtUtc = ControlSuspendedAtUtc,
                HoldsControllerReservation = HoldsControllerReservation,
                ControllerLeaseReleaseReason = ControllerLeaseReleaseReason,
                OrderRuntimeKind = Target.OrderBinding?.OrderKind.ToString() ?? "",
                OrderId = Target.OrderBinding.HasValue
                    ? $"0x{(long)Target.OrderBinding.Value.OrderPointer:X}"
                    : "",
                OrderControllerId = Target.OrderBinding.HasValue
                    ? $"0x{(long)Target.OrderBinding.Value.ControllerPointer:X}"
                    : "",
                OrderLifecycleSequence = Target.OrderBinding?.LifecycleSequence ?? -1,
                ControllerId = $"0x{(long)ControllerPointer:X}",
                ResultId = CurrentResultPointer == 0 ? "" : $"0x{(long)CurrentResultPointer:X}",
                Generation = Generation,
                ContentRevision = ContentRevision,
                CookerPhase = Tracker.LastPhase,
                CookerProgress = Tracker.LastProgress,
                OwnershipObservationFailures = Tracker.OwnershipObservationFailures,
                RegressiveObservations = Tracker.RegressiveObservations,
                DeliveryFailureAttempts = MissingTargetCount + MissingControllerCount,
                ManualHandoffReadFailures = ManualHandoffReadFailureCount,
                WarmerStoreCommitted = WarmerStoreCommitted,
                WarmerStoreCommitUncertain = WarmerStoreCommitUncertain,
                WarmerResetAttempts = WarmerResetAttempts,
                FoodDeliveryCommitted = FoodDeliveryCommitted,
                FoodDeliveryCommitUncertain = FoodDeliveryCommitUncertain,
                FoodDeliveryCleanupAttempts = FoodDeliveryCleanupAttempts,
                FoodDeliveryCleanupCompleted = FoodDeliveryCleanupCompleted,
                FoodDeliveryCleanupTerminal = FoodDeliveryCleanupTerminal,
                FoodDeliveryEvaluationState = FoodDeliveryEvaluationState.ToString(),
                FoodDeliveryEvaluationAttempts = FoodDeliveryEvaluationCloseoutTracker?.AttemptCount ?? 0,
                FoodDeliveryEvaluationEffectiveSeconds = FoodDeliveryEvaluationCloseoutTracker?.EffectiveElapsed.TotalSeconds ?? 0,
                StartedAtUtc = Tracker.StartedAtUtc,
                LastObservedAtUtc = Tracker.LastObservedAtUtc,
                LastProgressAtUtc = Tracker.LastProgressAtUtc,
            };
        }
    }

    /// <summary>
    /// 描述自动出锅后的业务目标和场景送达策略。
    /// </summary>
    private sealed class CookingCollectionTarget
    {
        public CookingCollectionTargetKind Kind { get; private init; }
        public string TraceId { get; private init; } = "";
        public long RequestedOrderLifecycleSequence { get; private init; } = -1;
        public RuntimeOrderBindingToken? OrderBinding { get; private set; }
        public string OrderKey { get; private init; } = "";
        public int? GuestId { get; private init; }
        public int? RuntimeGuestId { get; private init; }
        public int? FoodTagId { get; private init; }
        public string FoodTag { get; private init; } = "";
        public int? BeverageTagId { get; private init; }
        public string BeverageTag { get; private init; } = "";
        public int MatchFoodId { get; private init; } = -1;
        public int MatchBeverageId { get; private init; } = -1;
        public int FoodId { get; private init; } = -1;
        /// <summary>目标产物与实际配方分离；仅精确黑暗料理任务可使用 Food -1。</summary>
        public string FoodProductionKind { get; private init; } = "";
        public long MissionGeneration { get; private init; }
        public string FoodName { get; private init; } = "";
        public int BeverageId { get; private init; } = -1;
        public string BeverageName { get; private init; } = "";
        public int RecipeId { get; private init; } = -1;
        public IReadOnlyList<int> ExtraIngredientIds { get; private init; } = Array.Empty<int>();
        public IReadOnlyList<string> PredictedFoodTags { get; private init; } = Array.Empty<string>();
        public IReadOnlyList<string> ExpectedFoodModifierTags { get; private init; } = Array.Empty<string>();
        public SpecialFoodTargetPolicy? SpecialFoodTargetPolicy { get; private init; }
        public long SpecialFoodTargetRevision { get; private init; }
        public bool AllowYuumaControlledProgression { get; private init; }
        public IReadOnlyList<string> SpecialTargetFoodTags =>
            SpecialFoodTargetPolicy?.FoodTags ?? Array.Empty<string>();
        public string SpecialBusinessRole { get; private init; } = "";
        public string ExecutionMode { get; private init; } = "";
        public string ExecutionReason { get; private init; } = "";
        public int DeskCode { get; private init; } = -1;
        public string GuestName { get; private init; } = "";

        public static CookingCollectionTarget ForRareOrder(OrderPreparationRequest request, int foodId)
        {
            var specialFoodTargetPolicy = ReadRequestedSpecialFoodTargetPolicy(request);
            return new CookingCollectionTarget
            {
                Kind = CookingCollectionTargetKind.RareOrder,
                TraceId = RuntimeOrderTraceIdService.GetRequestTraceId(
                    OrderTraceKind.Rare,
                    request.TraceId,
                    BuildRareOrderStableKey(request)),
                RequestedOrderLifecycleSequence = request.OrderLifecycleSequence,
                GuestId = request.GuestId,
                RuntimeGuestId = request.RuntimeGuestId,
                FoodTagId = request.FoodTagId,
                FoodTag = request.FoodTag,
                BeverageTagId = request.BeverageTagId,
                BeverageTag = request.BeverageTag,
                FoodId = foodId,
                FoodName = request.RecipeName,
                FoodProductionKind = request.FoodProductionKind,
                MissionGeneration = request.MissionGeneration,
                BeverageId = request.BeverageId,
                BeverageName = request.BeverageName,
                RecipeId = request.RecipeId,
                ExtraIngredientIds = request.ExtraIngredientIds.ToList(),
                PredictedFoodTags = SpecialFoodTargetPolicy.NormalizeTags(request.PredictedFoodTags),
                ExpectedFoodModifierTags = SpecialFoodTargetPolicy.NormalizeTags(request.ExpectedFoodModifierTags),
                SpecialFoodTargetPolicy = specialFoodTargetPolicy,
                SpecialFoodTargetRevision = request.SpecialTargetRevision,
                AllowYuumaControlledProgression = false,
                SpecialBusinessRole = request.SpecialBusinessRole,
                ExecutionMode = request.ExecutionMode,
                ExecutionReason = request.ExecutionReason,
                DeskCode = request.DeskCode,
                GuestName = request.GuestName,
            };
        }

        public static CookingCollectionTarget ForNormalOrder(
            string orderKey,
            string traceId,
            long requestedOrderLifecycleSequence,
            int matchFoodId,
            int matchBeverageId,
            int foodId,
            string foodName,
            int deskCode,
            string guestName,
            int beverageId,
            string beverageName,
            int recipeId,
            IReadOnlyList<int> extraIngredientIds,
            IReadOnlyList<string> predictedFoodTags,
            IReadOnlyList<string> expectedFoodModifierTags,
            SpecialFoodTargetPolicy? specialFoodTargetPolicy,
            long specialFoodTargetRevision,
            bool allowYuumaControlledProgression,
            string specialBusinessRole,
            string executionMode,
            string executionReason,
            int? runtimeGuestId,
            int? foodTagId,
            int? beverageTagId)
        {
            var normalizedMatchFoodId = matchFoodId >= 0 ? matchFoodId : foodId;
            var normalizedMatchBeverageId = matchBeverageId >= 0 ? matchBeverageId : beverageId;
            return new CookingCollectionTarget
            {
                Kind = CookingCollectionTargetKind.NormalOrder,
                TraceId = RuntimeOrderTraceIdService.GetRequestTraceId(
                    OrderTraceKind.Normal,
                    traceId,
                    string.IsNullOrWhiteSpace(orderKey)
                        ? $"normal:{deskCode}|{guestName}|{normalizedMatchFoodId}|{normalizedMatchBeverageId}"
                        : $"normal:{orderKey}"),
                RequestedOrderLifecycleSequence = requestedOrderLifecycleSequence,
                OrderKey = orderKey,
                RuntimeGuestId = runtimeGuestId,
                FoodTagId = foodTagId,
                BeverageTagId = beverageTagId,
                MatchFoodId = normalizedMatchFoodId,
                MatchBeverageId = normalizedMatchBeverageId,
                FoodId = foodId,
                FoodName = foodName,
                BeverageId = beverageId,
                BeverageName = beverageName,
                RecipeId = recipeId,
                ExtraIngredientIds = extraIngredientIds.ToList(),
                PredictedFoodTags = SpecialFoodTargetPolicy.NormalizeTags(predictedFoodTags),
                ExpectedFoodModifierTags = SpecialFoodTargetPolicy.NormalizeTags(expectedFoodModifierTags),
                SpecialFoodTargetPolicy = specialFoodTargetPolicy,
                SpecialFoodTargetRevision = specialFoodTargetRevision,
                AllowYuumaControlledProgression = allowYuumaControlledProgression,
                SpecialBusinessRole = specialBusinessRole,
                ExecutionMode = executionMode,
                ExecutionReason = executionReason,
                DeskCode = deskCode,
                GuestName = guestName,
            };
        }

        public bool TryBindRuntimeOrder(RuntimeOrderBindingToken token)
        {
            if (!RuntimeOrderTerminalReceiptStore.MatchesRequestedLifecycle(
                    RequestedOrderLifecycleSequence,
                    token.LifecycleSequence))
            {
                return false;
            }

            if (!OrderBinding.HasValue)
            {
                OrderBinding = token;
                return true;
            }

            var current = OrderBinding.Value;
            return current.BusinessGeneration == token.BusinessGeneration
                && current.OrderKind == token.OrderKind
                && current.OrderPointer == token.OrderPointer
                && current.ControllerPointer == token.ControllerPointer
                && current.LifecycleSequence == token.LifecycleSequence;
        }

        public OrderLogContext ToLogContext()
        {
            return new OrderLogContext
            {
                TraceId = TraceId,
                Kind = Kind == CookingCollectionTargetKind.NormalOrder ? "normal" : "rare",
                OrderKey = OrderKey,
                DeskCode = DeskCode,
                GuestId = GuestId,
                GuestName = GuestName,
                MatchFoodId = MatchFoodId,
                MatchBeverageId = MatchBeverageId,
                FoodId = FoodId,
                FoodName = FoodName,
                BeverageId = BeverageId,
                BeverageName = BeverageName,
                RuleReason = ExecutionReason,
            };
        }
    }

    /// <summary>
    /// 游戏开火动作的结果，包含可能触发的 QTE 处理结果。
    /// </summary>
    private sealed class CookingStartResult
    {
        public bool Ok { get; private init; }
        public string Message { get; private init; } = "";
        public string QteMessage { get; private init; } = "";
        public bool QteSkipped { get; private init; }
        public bool ExistingJob { get; private init; }
        public bool Waiting { get; private init; }
        public string JobId { get; private init; } = "";
        public string Code { get; private init; } = "";

        public static CookingStartResult Succeeded(
            string message,
            string qteMessage,
            bool qteSkipped,
            bool existingJob = false,
            string jobId = "")
        {
            return new CookingStartResult
            {
                Ok = true,
                Message = message,
                QteMessage = qteMessage,
                QteSkipped = qteSkipped,
                ExistingJob = existingJob,
                JobId = jobId,
            };
        }

        public static CookingStartResult Failed(string message, string code = "")
        {
            return new CookingStartResult
            {
                Ok = false,
                Message = message,
                Code = code,
            };
        }

        public static CookingStartResult WaitForCooker(string message)
        {
            return new CookingStartResult
            {
                Waiting = true,
                Message = message,
                Code = OrderPreparationStepCodes.CookingCookerWaiting,
            };
        }

        /// <summary>仅供尚未扣料的材料核对分支使用；其他开锅错误继续保留原来的失败/人工检查语义。</summary>
        public static CookingStartResult WaitForIngredients(string message) => new()
        {
            Waiting = true,
            Message = message,
            Code = OrderPreparationStepCodes.CookingIngredientsWaiting,
        };
    }

}
