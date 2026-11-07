using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.LocalApi;
using Fact = MystiaStewardCompanion.Save.AggregateModLogService.DiagnosticFact;

namespace MystiaStewardCompanion.Save;

internal static partial class RuntimeOrderPreparationService
{
    private static readonly List<string> RecentWackyRejectedRecipeKeys = new();
    private static readonly Dictionary<string, DateTime> RecentWackyBossRuntimeDiagnostics = new(StringComparer.Ordinal);
    private static readonly TimeSpan WackyBossRuntimeDiagnosticThrottle = TimeSpan.FromSeconds(3);

    private static void AppendWackyRequestDiagnostic(
        string eventName,
        OrderPreparationRequest request,
        string traceId,
        string orderKind)
    {
        if (!AggregateModLogService.Enabled || !IsWackyRequestContext(request)) return;

        try
        {
            // 请求诊断保留原有读取时机；细分上下文/格式化/提交耗时，便于区分日志异步化后
            // 仍可能出现的主线程读取开销。作用域只计时，不新增原生读取或逐次性能日志。
            SpecialFoodTargetPolicy? activeTargetPolicy;
            using (RuntimePerformanceDiagnostics.MeasureStage("action.wacky.requestLog.context"))
                RuntimeSpecialBusinessContextService.TryGetActiveSpecialFoodTargetPolicy(out activeTargetPolicy);
            var targetTags = activeTargetPolicy?.FoodTags ?? Array.Empty<string>();
            Fact[] facts;
            using (RuntimePerformanceDiagnostics.MeasureStage("action.wacky.requestLog.format"))
                facts = new[]
                {
                    Fact.Text("event", eventName), Fact.Text("orderKind", orderKind), Fact.Text("traceId", traceId),
                    Fact.Text("orderKey", request.OrderKey), Fact.Number("orderLifecycleSequence", request.OrderLifecycleSequence),
                    Fact.Number("desk", request.DeskCode >= 0 ? request.DeskCode + 1 : -1),
                    request.GuestId.HasValue ? Fact.Number("guestId", request.GuestId.Value) : Fact.Text("guestId", ""),
                    Fact.Text("guestName", request.GuestName), Fact.Text("specialBusinessRole", request.SpecialBusinessRole),
                    Fact.Text("foodTag", request.FoodTag), Fact.Text("beverageTag", request.BeverageTag),
                    Fact.Number("matchFoodId", request.MatchFoodId), Fact.Number("matchBeverageId", request.MatchBeverageId),
                    Fact.Number("foodId", request.FoodId), Fact.Number("recipeId", request.RecipeId),
                    Fact.Text("recipeName", request.RecipeName), Fact.Ids("extraIngredientIds", request.ExtraIngredientIds),
                    Fact.Tags("predictedFoodTags", request.PredictedFoodTags),
                    Fact.Tags("requestedWackyTargetTags", request.SpecialTargetFoodTags),
                    Fact.Number("beverageId", request.BeverageId), Fact.Text("beverageName", request.BeverageName),
                    Fact.Text("executionReason", request.ExecutionReason), Fact.Flag("autoTakeBeverage", request.AutoTakeBeverage),
                    Fact.Flag("autoStartCooking", request.AutoStartCooking), Fact.Flag("autoCollectCooking", request.AutoCollectCooking),
                    Fact.Flag("autoDeliverFood", request.AutoDeliverFood), Fact.Flag("autoCompleteOrder", request.AutoCompleteOrder),
                    Fact.Text("koishiExecutionMode", DescribeWackyKoishiExecutionMode(request)),
                    Fact.Text("koishiEvaluationMode", DescribeWackyKoishiEvaluationMode(request)),
                    Fact.Flag("requiresLiveController", RequiresLiveWackyKoishiBossController(request)),
                    Fact.Tags("activeTargetTags", targetTags), Fact.Text("activeTargetSignature", activeTargetPolicy?.Signature),
                    Fact.Number("businessGeneration", RuntimeNightBusinessLifecycle.Generation),
                    Fact.Number("specialTargetRevision", request.SpecialTargetRevision),
                    Fact.Number("automationEpoch", request.AutomationEpoch),
                    // 进度/倒计时由专门的上下文与调度窗口记录；此处只冻结决策所依赖的身份事实，
                    // 不重复渲染包含整份动态进度的 Status，也不把旧文本伪装成当前快照。
                    Fact.Text("progressSource", "special-business context and automation diagnostics"),
                };
            using (RuntimePerformanceDiagnostics.MeasureStage("action.wacky.requestLog.enqueue"))
                AggregateModLogService.AppendFacts("special-business.wacky", "Wacky Cooking Automation Request", traceId + "|" + eventName, facts);
        }
        catch
        {
            // 即使上下文读取或集合冻结失败，也只报告诊断损失，不打断原生动作。
            AggregateModLogService.RecordFactFreezeFailure();
        }
    }

    private static bool IsWackyRequestContext(OrderPreparationRequest request)
    {
        return WackyCookingCompetitionRuntimePolicy.IsChallengeContext(
            RuntimeSpecialBusinessContextService.CurrentChallengeType,
            request.ExecutionReason,
            targetSignature: "");
    }

    private static bool IsWackyKoishiBossRequest(OrderPreparationRequest request)
    {
        return WackyCookingCompetitionRuntimePolicy.IsKoishiBossRole(request.SpecialBusinessRole);
    }

    private static bool RequiresLiveWackyKoishiBossController(OrderPreparationRequest request)
    {
        return WackyCookingCompetitionRuntimePolicy.RequiresLiveKoishiBossController(
            request.SpecialBusinessRole,
            RuntimeSpecialBusinessContextService.IsActiveWackyPhase("Phase3"),
            RuntimeSpecialBusinessContextService.IsWackyKoishiShieldBroken);
    }

    private static bool RequiresNativeWackyKoishiBossEvaluationEntry(OrderPreparationRequest request)
    {
        return RequiresLiveWackyKoishiBossController(request);
    }

    private static string DescribeWackyKoishiExecutionMode(OrderPreparationRequest request)
    {
        return WackyCookingCompetitionRuntimePolicy.DescribeKoishiExecutionMode(
            request.SpecialBusinessRole,
            RuntimeSpecialBusinessContextService.IsActiveWackyPhase("Phase3"),
            RuntimeSpecialBusinessContextService.IsWackyKoishiShieldBroken);
    }

    private static string DescribeWackyKoishiEvaluationMode(OrderPreparationRequest request)
    {
        return WackyCookingCompetitionRuntimePolicy.DescribeKoishiEvaluationMode(
            request.SpecialBusinessRole,
            RequiresNativeWackyKoishiBossEvaluationEntry(request));
    }

    private static string BuildWackyKoishiCaptureSkippedDiagnostic(string prefix)
    {
        return WackyCookingCompetitionRuntimePolicy.BuildCaptureSkippedDiagnostic(
            prefix,
            DescribeWackyKoishiExecutionMode(new OrderPreparationRequest { SpecialBusinessRole = WackyCookingCompetitionRuntimePolicy.KoishiBossRole }));
    }

    private static bool IsWackyKoishiBossTarget(CookingCollectionTarget target)
    {
        return WackyCookingCompetitionRuntimePolicy.IsKoishiBossRole(target.SpecialBusinessRole);
    }

    /// <summary>第三阶段本体投食要求当前控制器及评价回调；生成订单回调仅作诊断，不作为此检查的必需条件。</summary>
    private static bool IsExecutableWackyKoishiBossRuntimeOrder(object? controller, object? order, out string diagnostic)
    {
        if (controller == null)
        {
            diagnostic = "controller missing";
            return false;
        }

        if (order == null)
        {
            diagnostic = "order missing";
            return false;
        }

        if (!RuntimeSpecialBusinessContextService.IsActiveWackyPhase("Phase3"))
        {
            diagnostic = $"not active wacky koishi phase3: {RuntimeSpecialBusinessContextService.Status}";
            return false;
        }

        var orderGenerationCallback = ReadKoishiBossControllerCallback(controller, "OverrideOrderGenerationCallback");
        var evaluationCallback = ReadKoishiBossControllerCallback(controller, "OverrideEvaluationCallback");
        if (evaluationCallback == null)
        {
            diagnostic = $"missing boss evaluation callback: orderGeneration={DescribeOptionalKoishiBossOrderGenerationCallback(orderGenerationCallback)}, evaluation=missing";
            return false;
        }

        diagnostic = $"live controller has boss evaluation callback; orderGeneration={DescribeOptionalKoishiBossOrderGenerationCallback(orderGenerationCallback)}, evaluation=ok";
        return true;
    }

    private static string DescribeOptionalKoishiBossOrderGenerationCallback(object? callback)
    {
        return callback == null ? "missing(optional)" : "ok";
    }

    private static object? ReadKoishiBossControllerCallback(object? controller, string name)
    {
        if (controller == null) return null;
        return ReadMember(controller, name)
            ?? TryInvokeInstanceValue(controller, $"get_{name}")
            ?? ReadMember(controller, $"<{name}>k__BackingField")
            ?? ReadMember(controller, $"_{name}_k__BackingField");
    }

    private static void AppendWackyBossRuntimeDiagnostic(
        string eventName,
        OrderPreparationRequest request,
        RuntimeOrderMatch runtimeOrder,
        string decision,
        string detail = "")
    {
        if (!IsWackyKoishiBossRequest(request)) return;
        if (ShouldThrottleWackyBossRuntimeDiagnostic(eventName, request, decision, detail)) return;

        SpecialBusinessDiagnostics.AppendWackySnapshot(
            "Wacky Cooking Koishi Boss Runtime Diagnostic",
            new[]
            {
                $"event: {eventName}",
                $"decision: {decision}",
                $"detail: {detail}",
                $"desk: {(request.DeskCode >= 0 ? request.DeskCode + 1 : -1)}",
                $"orderKey: {request.OrderKey}",
                $"traceId: {request.TraceId}",
                $"guestId: {request.GuestId?.ToString() ?? ""}",
                $"guestName: {request.GuestName}",
                $"foodTag: {request.FoodTag}",
                $"beverageTag: {request.BeverageTag}",
                $"matchFoodId: {request.MatchFoodId}",
                $"matchBeverageId: {request.MatchBeverageId}",
                $"targetFood: {SpecialBusinessDiagnostics.FormatIdName(request.FoodId, request.RecipeName)}",
                $"targetBeverage: {SpecialBusinessDiagnostics.FormatIdName(request.BeverageId, request.BeverageName)}",
                $"controller: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Controller)}",
                $"order: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Order)}",
                $"runtimeDiagnostic: {runtimeOrder.Diagnostic}",
                $"orderGenerationCallback: {SpecialBusinessDiagnostics.DescribeObject(ReadKoishiBossControllerCallback(runtimeOrder.Controller, "OverrideOrderGenerationCallback"))}",
                $"evaluationCallback: {SpecialBusinessDiagnostics.DescribeObject(ReadKoishiBossControllerCallback(runtimeOrder.Controller, "OverrideEvaluationCallback"))}",
                $"controllerDeskCode: {ReadRuntimeInt(runtimeOrder.Controller, "DeskCode")}",
                $"isControlled: {ReadRuntimeText(runtimeOrder.Controller, "IsControlled")}",
                $"isHerself: {ReadRuntimeText(runtimeOrder.Controller, "IsHerself")}",
                $"remainOrderCount: {ReadRuntimeText(runtimeOrder.Controller, "RemainOrderCount")}",
                $"freeOrderCount: {ReadRuntimeText(runtimeOrder.Controller, "FreeOrderCount")}",
                $"fund: {ReadRuntimeText(runtimeOrder.Controller, "GetFund")}",
                $"baseFundCarry: {ReadRuntimeText(runtimeOrder.Controller, "BaseFundCarry")}",
                $"maxFundCarry: {ReadRuntimeText(runtimeOrder.Controller, "MaxFundCarry")}",
                $"extraFundByBuff: {ReadRuntimeText(runtimeOrder.Controller, "ExtraFundByBuff")}",
                $"willPayMoney: {ReadRuntimeText(runtimeOrder.Controller, "WillPayMoney")}",
                $"hasEvaluated: {ReadRuntimeText(runtimeOrder.Controller, "HasEvaluated")}",
                $"servFood: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Order == null ? null : ReadOrderServedFood(runtimeOrder.Order))}",
                $"servBeverage: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Order == null ? null : ReadOrderServedBeverage(runtimeOrder.Order))}",
                $"servedFoodInAir: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Order == null ? null : ReadMember(runtimeOrder.Order, "ServedFoodInAir"))}",
                $"servedBeverageInAir: {SpecialBusinessDiagnostics.DescribeObject(runtimeOrder.Order == null ? null : ReadMember(runtimeOrder.Order, "ServedBeverageInAir"))}",
                $"orderFullfilled: {ReadRuntimeText(runtimeOrder.Order, "IsFullfilled")}",
                $"koishiExecutionMode: {DescribeWackyKoishiExecutionMode(request)}",
                $"koishiEvaluationMode: {DescribeWackyKoishiEvaluationMode(request)}",
                $"requiresLiveController: {RequiresLiveWackyKoishiBossController(request)}",
                $"shieldBroken: {RuntimeSpecialBusinessContextService.IsWackyKoishiShieldBroken}",
                $"specialBusinessStatus: {RuntimeSpecialBusinessContextService.Status}",
            });
    }

    private static bool ShouldThrottleWackyBossRuntimeDiagnostic(
        string eventName,
        OrderPreparationRequest request,
        string decision,
        string detail)
    {
        var now = DateTime.UtcNow;
        var key = string.Join(
            "|",
            eventName,
            decision,
            request.TraceId,
            request.OrderKey,
            request.DeskCode,
            detail,
            DescribeWackyKoishiExecutionMode(request),
            DescribeWackyKoishiEvaluationMode(request));

        lock (AutomationCookingJobLock)
        {
            if (RecentWackyBossRuntimeDiagnostics.TryGetValue(key, out var last)
                && now - last < WackyBossRuntimeDiagnosticThrottle)
            {
                return true;
            }

            RecentWackyBossRuntimeDiagnostics[key] = now;
            if (RecentWackyBossRuntimeDiagnostics.Count > 256)
            {
                foreach (var staleKey in RecentWackyBossRuntimeDiagnostics
                    .Where(pair => now - pair.Value > TimeSpan.FromMinutes(2))
                    .Select(pair => pair.Key)
                    .ToList())
                {
                    RecentWackyBossRuntimeDiagnostics.Remove(staleKey);
                }
            }
        }

        return false;
    }

    private static string ReadRuntimeInt(object? value, string member)
    {
        var raw = value == null ? null : ReadMember(value, member) ?? TryInvokeInstanceValue(value, $"get_{member}");
        var parsed = ToInt(raw, int.MinValue);
        return parsed == int.MinValue ? "" : parsed.ToString();
    }

    private static string ReadRuntimeText(object? value, string member)
    {
        if (value == null) return "";
        var raw = ReadMember(value, member)
            ?? TryInvokeInstanceValue(value, $"get_{member}")
            ?? TryInvokeInstanceValue(value, member);
        return raw?.ToString()?.Trim() ?? "";
    }

    private static bool IsWackyTargetContext(CookingCollectionTarget target)
    {
        return string.Equals(
            target.SpecialFoodTargetPolicy?.ChallengeType,
            SpecialBusinessChallengeTypes.WackyCookingCompetition,
            StringComparison.Ordinal);
    }

    /// <summary>预测标签不满足目标或同一目标下的配方已被拒绝时延后开锅，避免持续消耗材料重试已知失败组合。</summary>
    private static bool TryGetSpecialTargetCookingDeferral(CookingCollectionTarget target, out string message)
    {
        message = "";
        if (target.SpecialFoodTargetPolicy != null
            && !SpecialTargetMatchesPredictedFoodTags(target, out message))
        {
            AppendAutomationLog("special-target-predicted-tags-mismatch-skip", target, message);
            return true;
        }

        if (!IsWackyTargetContext(target)) return false;
        var targetTags = target.SpecialTargetFoodTags;
        if (targetTags.Count == 0) return false;

        var key = BuildWackyRejectedRecipeKey(target, targetTags);
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (AutomationCookingJobLock)
        {
            if (!RecentWackyRejectedRecipeKeys.Contains(key, StringComparer.Ordinal)) return false;
        }

        message = $"当前怪诞料理目标 Tag（{string.Join("、", targetTags)}）下，{target.FoodName} 的当前配方/加料组合已被实机判定不匹配，等待推荐刷新或目标 Tag 更新后再开锅。";
        AppendAutomationLog("wacky-rejected-skip", target, message);
        return true;
    }

    /// <summary>按标签/配方/加料组合去重保存最近拒绝记录，超出上限时移除最早记录。</summary>
    private static void RememberRecentWackyRejectedRecipe(CookingCollectionTarget target, IReadOnlyList<string> targetTags)
    {
        if (!IsWackyTargetContext(target)) return;
        var key = BuildWackyRejectedRecipeKey(target, targetTags);
        if (string.IsNullOrWhiteSpace(key)) return;

        lock (AutomationCookingJobLock)
        {
            if (RecentWackyRejectedRecipeKeys.Contains(key, StringComparer.Ordinal)) return;
            RecentWackyRejectedRecipeKeys.Add(key);
            if (RecentWackyRejectedRecipeKeys.Count > WackyCookingCompetitionRuntimePolicy.MaxRecentRejectedRecipeKeys)
            {
                RecentWackyRejectedRecipeKeys.RemoveRange(
                    0,
                    RecentWackyRejectedRecipeKeys.Count - WackyCookingCompetitionRuntimePolicy.MaxRecentRejectedRecipeKeys);
            }
        }

        AppendAutomationLog("wacky-rejected-remember", target, $"key={key}; targetTags={string.Join("、", targetTags)}");
    }

    private static string BuildWackyRejectedRecipeKey(CookingCollectionTarget target, IReadOnlyList<string> targetTags)
    {
        return WackyCookingCompetitionRuntimePolicy.BuildRejectedRecipeKey(
            target.FoodId,
            target.RecipeId,
            target.ExtraIngredientIds,
            targetTags);
    }

    private static void AppendSpecialFoodTargetCookingJobDiagnostic(
        string eventName,
        AutomationCookingJob job,
        string decision,
        int actualFoodId = -1,
        IReadOnlyList<string>? targetTags = null,
        IReadOnlyList<string>? actualTags = null,
        string detail = "")
    {
        var targetPolicy = job.Target.SpecialFoodTargetPolicy;
        if (targetPolicy == null) return;
        RuntimeSpecialBusinessContextService.TryGetActiveSpecialFoodTargetPolicy(out var activeTargetPolicy);
        var activeTargetTags = activeTargetPolicy?.FoodTags ?? Array.Empty<string>();
        var context = job.Target.ToLogContext();
        var onceKey = string.Join(
            "|",
            "cooking-job",
            RuntimeNightBusinessLifecycle.Generation,
            job.JobId,
            eventName,
            decision,
            job.SpecialFoodTargetRevision,
            job.YuumaSettlementTracker.Stage,
            actualFoodId);
        var lines = new[]
            {
                $"event: {eventName}",
                $"decision: {decision}",
                $"detail: {detail}",
                $"target: {SpecialBusinessDiagnostics.FormatOrderContext(context)}",
                $"cookingJobRecipeName: {job.RecipeName}",
                $"specialBusinessRole: {job.Target.SpecialBusinessRole}",
                $"allowYuumaControlledProgression: {job.AllowYuumaControlledProgression}",
                $"matchFood: {SpecialBusinessDiagnostics.FormatIdName(job.Target.MatchFoodId, "")}",
                $"matchBeverage: {SpecialBusinessDiagnostics.FormatIdName(job.Target.MatchBeverageId, "")}",
                $"targetFood: {SpecialBusinessDiagnostics.FormatIdName(job.Target.FoodId, job.Target.FoodName)}",
                $"targetRecipeId: {job.Target.RecipeId}",
                $"targetExtraIngredientIds: {SpecialBusinessDiagnostics.FormatIds(job.Target.ExtraIngredientIds)}",
                $"predictedFoodTags: {SpecialBusinessDiagnostics.FormatTags(job.Target.PredictedFoodTags)}",
                $"targetBeverage: {SpecialBusinessDiagnostics.FormatIdName(job.Target.BeverageId, job.Target.BeverageName)}",
                $"actualFoodId: {actualFoodId}",
                $"activeTargetTags: {SpecialBusinessDiagnostics.FormatTags(activeTargetTags)}",
                $"activeTargetSignature: {activeTargetPolicy?.Signature ?? ""}",
                $"cookingJobTargetTags: {SpecialBusinessDiagnostics.FormatTags(job.Target.SpecialTargetFoodTags)}",
                $"cookingJobTargetSignature: {targetPolicy.Signature}",
                $"cookingJobTargetMatchMode: {targetPolicy.MatchModeValue}",
                $"expectedTargetTags: {SpecialBusinessDiagnostics.FormatTags(targetTags)}",
                $"actualFoodTags: {SpecialBusinessDiagnostics.FormatTags(actualTags)}",
                $"cookControllerReservation: {job.CookerReservation}",
                $"cookControllerPointer: 0x{(long)job.ControllerPointer:X}",
                $"cookingJobAgeSeconds: {(DateTime.UtcNow - job.CreatedAtUtc).TotalSeconds:0.0}",
                $"specialBusinessStatus: {RuntimeSpecialBusinessContextService.Status}",
            };
        if (string.Equals(targetPolicy.ChallengeType, SpecialBusinessChallengeTypes.BloodPondHell, StringComparison.Ordinal))
        {
            SpecialBusinessDiagnostics.AppendYuumaSnapshot(
                "Blood Pond Hell Cooking Job Diagnostic",
                lines,
                onceKey);
            return;
        }

        SpecialBusinessDiagnostics.AppendWackySnapshot(
            "Wacky Cooking Job Diagnostic",
            lines,
            onceKey);
    }
}
