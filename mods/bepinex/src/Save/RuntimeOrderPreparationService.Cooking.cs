using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MystiaStewardCompanion.LocalApi;

namespace MystiaStewardCompanion.Save;

internal static partial class RuntimeOrderPreparationService
{
    // 扣料必须命中原生 int/bool 精确声明。此数组仅描述签名，不保存本次库存或原生对象。
    private static readonly Type[] StorageOutParameterTypes = { typeof(int), typeof(bool) };

    /// <summary>
    /// 按配方 ID 读取最终料理 ID。
    /// </summary>
    /// <remarks>
    /// 前端推荐以配方为主，而订单匹配和送达验证多以成品料理 ID 为准，需要在运行时数据库中做一次转换。
    /// </remarks>
    private static int ResolveFoodIdFromRecipeId(int recipeId)
    {
        if (recipeId < 0) return -1;
        var recipe = InvokeStatic(DataBaseCoreTypeName, "RefRecipe", new object?[] { recipeId });
        return recipe == null ? -1 : ToInt(ReadMember(recipe, "foodID"));
    }

    /// <summary>
    /// 按成品料理 ID 反查可用于开火的配方 ID。
    /// </summary>
    /// <remarks>
    /// 普客订单有时只暴露成品料理 ID，因此遍历游戏配方表查找精确匹配。
    /// </remarks>
    private static int ResolveRecipeIdFromFoodId(int foodId)
    {
        if (foodId < 0) return -1;

        try
        {
            foreach (var recipeId in ReadIntEnumerable(InvokeStatic(DataBaseCoreTypeName, "GetAllRecipes", Array.Empty<object?>())))
            {
                var recipe = InvokeStatic(DataBaseCoreTypeName, "RefRecipe", new object?[] { recipeId });
                if (recipe == null) continue;
                if (ToInt(ReadMember(recipe, "foodID")) == foodId) return recipeId;
            }
        }
        catch
        {
            return -1;
        }

        return -1;
    }

    /// <summary>
    /// 调用游戏烹饪系统开始制作料理。
    /// </summary>
    /// <param name="recipeId">目标配方 ID。</param>
    /// <param name="recipeName">用于用户提示和自动化日志的料理名称。</param>
    /// <param name="extraIngredientIds">推荐算法选择的额外加料材料 ID。</param>
    /// <param name="cookerControllerIndex">前端根据同轮运行时快照预约的精确厨具控制器索引。</param>
    /// <param name="cookerControllerIdentity">同一快照中的厨具控制器原生身份。</param>
    /// <param name="cookerGridX">同一快照中的厨具网格 X 坐标。</param>
    /// <param name="cookerGridY">同一快照中的厨具网格 Y 坐标。</param>
    /// <param name="cookerGridZ">同一快照中的厨具网格 Z 坐标。</param>
    /// <param name="expectedCookerId">推荐允许且已预约的真实厨具型号。</param>
    /// <param name="expectedRuleSignature">签发预约时的 BUFF 和制作限制签名。</param>
    /// <param name="expectedServedBeverageId">签发稀客预约时桌上的酒水，-1 为明确未上酒，旧请求可不提供。</param>
    /// <param name="rareRuntimeOrder">当前主线程调用内已绑定的稀客订单，用于扣料前读回最终送达字段。</param>
    /// <param name="collectionTarget">开锅前已经绑定精确订单生命周期的直接送达或人工交接目标。</param>
    /// <returns>开火结果以及原生 QTE 处理状态。</returns>
    /// <remarks>
    /// 此方法会扣除材料库存、写入厨具控制器、触发游戏开火回调，并始终登记精确锅次 job 防止响应丢失后重复开锅。
    /// 调用前必须已位于夜晚经营场景，且应运行在 Unity 主线程。
    /// </remarks>
    private static CookingStartResult TryStartCooking(
        int recipeId,
        string recipeName,
        IReadOnlyList<int> extraIngredientIds,
        int cookerControllerIndex,
        string cookerControllerIdentity,
        int? cookerGridX,
        int? cookerGridY,
        int? cookerGridZ,
        CookingCollectionTarget collectionTarget, int? expectedCookerId = null, string expectedRuleSignature = "",
        int? expectedServedBeverageId = null, RuntimeOrderMatch? rareRuntimeOrder = null)
    {
        // 四段只划分同步调用栈和诊断范围，不建立跨帧续接；ref struct 禁止工作帧本身逃逸到堆或任务。
        // 其中的原生 wrapper 仅供下列同步 helper 借用，不得另存到缓存、闭包或异步操作中。
        var frame = new CookingStartFrame
        {
            RecipeId = recipeId,
            RecipeName = recipeName,
            ExtraIngredientIds = extraIngredientIds,
            CookerControllerIndex = cookerControllerIndex,
            CookerControllerIdentity = cookerControllerIdentity,
            CookerGridX = cookerGridX,
            CookerGridY = cookerGridY,
            CookerGridZ = cookerGridZ,
            ExpectedCookerId = expectedCookerId,
            ExpectedRuleSignature = expectedRuleSignature,
            ExpectedServedBeverageId = expectedServedBeverageId,
            RareRuntimeOrder = rareRuntimeOrder,
            CollectionTarget = collectionTarget,
        };
        CookingStartResult? earlyResult;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.precheck"))
            earlyResult = PrepareCookingStart(ref frame);
        if (earlyResult != null) return earlyResult;

        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.validate"))
            earlyResult = ValidateCookingStart(ref frame);
        if (earlyResult != null) return earlyResult;

        // commit 包含内部 register 和原有叶子计时，均为包含耗时，禁止把嵌套值相加归因。
        // 从第一笔扣料直到回调后验证、job 登记完成，始终在本次主线程调用中执行。
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.commit"))
            return CommitCookingStart(ref frame);
    }

    /// <summary>仅在同次开锅调用的栈内借用 wrapper；不是缓存、快照或跨帧继续执行的凭据。</summary>
    private ref struct CookingStartFrame
    {
        public int RecipeId;
        public string? RecipeName;
        public IReadOnlyList<int>? ExtraIngredientIds;
        public int CookerControllerIndex;
        public string? CookerControllerIdentity;
        public int? CookerGridX;
        public int? CookerGridY;
        public int? CookerGridZ;
        public int? ExpectedCookerId;
        public string? ExpectedRuleSignature;
        public int? ExpectedServedBeverageId;
        public RuntimeOrderMatch? RareRuntimeOrder;
        public CookingCollectionTarget? CollectionTarget;

        // 以下值只有前一段成功后才写入并被下一段读取；失败立即原样返回，不保存半完成工作。
        public object? Recipe;
        public object? FinalFood;
        public int TargetFoodId;
        public YuumaCookerTopologyLease? YuumaTopologyLease;
        public RuntimeCookerReservation CookerReservation;
        public int RecipeCookerType;
        public object? CookController;
        public object? Cooker;
        public int[]? BaseIngredientIds;
        public nint ControllerPointer;
        public nint RecipePointer;
        public string? CookerValidationMessage;
        public int[]? IngredientIds;
        // 同步事务专用。计次与伪随机只在提交阶段消耗，快照和预检只能读取。
        public CookingPayment? Payment;
        public long SpecialFoodTargetRevision;
    }

    /// <summary>读取配方、绑定预约并生成产物；不扣除材料，不写入厨具，也不登记 job。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CookingStartResult? PrepareCookingStart(ref CookingStartFrame frame)
    {
        var recipeId = frame.RecipeId;
        var recipeName = frame.RecipeName!;
        var extraIngredientIds = frame.ExtraIngredientIds!;
        var cookerControllerIndex = frame.CookerControllerIndex;
        var cookerControllerIdentity = frame.CookerControllerIdentity!;
        var cookerGridX = frame.CookerGridX;
        var cookerGridY = frame.CookerGridY;
        var cookerGridZ = frame.CookerGridZ;
        var collectionTarget = frame.CollectionTarget!;
        object? recipe;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.recipe"))
            recipe = InvokeStatic(DataBaseCoreTypeName, "RefRecipe", new object?[] { recipeId });
        if (recipe == null)
        {
            return CookingStartResult.Failed($"无法从游戏数据库读取料理配方：{recipeName} #{recipeId}。");
        }

        object? baseFood;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.baseFood")) baseFood = CreateFoodFromRecipe(recipe);
        if (baseFood == null)
        {
            return CookingStartResult.Failed($"无法从配方创建料理对象：{recipeName} #{recipeId}。");
        }

        var targetFoodId = ToInt(ReadMember(recipe, "foodID"));
        var target = collectionTarget;
        if (!target.OrderBinding.HasValue)
        {
            return CookingStartResult.Failed(
                "自动料理目标缺少开锅前锁定的 exact order/controller receipt identity；未扣除材料或写入厨具。");
        }

        if (TryFindAutomationCookingJob(
                target,
                out var existingJob,
                out var existingJobMessage))
        {
            return CookingStartResult.Succeeded(
                existingJobMessage,
                "",
                true,
                existingJob: true,
                jobId: existingJob?.JobId ?? "");
        }

        YuumaCookerTopologyLease? yuumaTopologyLease = null;
        if (IsYuumaBossTarget(target)
            && !YuumaCookerTopologyObserver.TryAcquireFreshLease(
                out yuumaTopologyLease,
                out var topologyLeaseDiagnostic))
        {
            var message = "血池地狱厨具拓扑暂不可完整确认，自动化不会扣料或开锅："
                + topologyLeaseDiagnostic;
            AppendAutomationLog("start-waiting", collectionTarget, $"{recipeName}: {message}");
            return CookingStartResult.WaitForCooker(message);
        }

        if (!RuntimeCookerReservation.TryCreate(
                cookerControllerIndex,
                cookerControllerIdentity,
                cookerGridX,
                cookerGridY,
                cookerGridZ,
                out var cookerReservation,
                out var reservationError))
        {
            var message = $"本次开锅请求缺少完整的厨具预约身份，自动化将等待最新快照重新调度"
                + $"（{reservationError}）。";
            AppendAutomationLog("start-waiting", collectionTarget, $"{recipeName}: {message}");
            return CookingStartResult.WaitForCooker(message);
        }

        // 先对账既有 job，再检查新锅许可。签名与锁料使用同一次实时读取，在提交前共同复核。
        if (frame.ExpectedCookerId.HasValue && string.IsNullOrEmpty(frame.ExpectedRuleSignature))
            return CookingStartResult.WaitForCooker("预约缺少制作规则签名，等待与现场一致的推荐。");
        cookerReservation = cookerReservation with { ExpectedCookerId = frame.ExpectedCookerId };
        var recipeCookerType = ToInt(ReadMember(recipe, "cookerType"), -1);
        var cookerSelection = TryGetCookerFromCookSystem(
            recipeCookerType,
            cookerReservation);
        if (!cookerSelection.Ok
            || cookerSelection.CookController == null
            || cookerSelection.ControllerState == null)
        {
            AppendAutomationLog(
                cookerSelection.Waiting ? "start-waiting" : "start-failed",
                collectionTarget,
                $"{recipeName}: {cookerSelection.Message}");
            return cookerSelection.Waiting
                ? CookingStartResult.WaitForCooker(cookerSelection.Message)
                : CookingStartResult.Failed(cookerSelection.Message);
        }

        var cookController = cookerSelection.CookController;
        var cooker = cookerSelection.ControllerState.Cooker;

        var baseIngredientIds = ReadRecipeIngredientIds(recipe);
        if (baseIngredientIds.Any(id => id < 0) || extraIngredientIds.Any(id => id < 0))
            return CookingStartResult.Failed("配方或加料槽位出现无效食材 ID，已取消开锅。");
        if (baseIngredientIds.Length + extraIngredientIds.Count > MaxFoodIngredientCount)
        {
            AppendAutomationLog("start-failed", collectionTarget, $"{recipeName}: too many ingredients base={baseIngredientIds.Length}; extra={extraIngredientIds.Count}");
            return CookingStartResult.Failed($"料理材料超过游戏上限：基础 {baseIngredientIds.Length} 个，加料 {extraIngredientIds.Count} 个，最多 {MaxFoodIngredientCount} 个。");
        }

        object? cookResult;
        try
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.result"))
                cookResult = CreateCookResult(recipe, extraIngredientIds, cooker);
        }
        catch (Exception ex)
        {
            var message = ex.InnerException?.Message ?? ex.Message;
            AppendAutomationLog("start-failed", collectionTarget, $"{recipeName}: MatchedCookCombo failed: {message}");
            return CookingStartResult.Failed($"无法生成料理结果，已取消开火：{message}");
        }

        if (cookResult == null && extraIngredientIds.Count > 0)
        {
            AppendAutomationLog("start-failed", collectionTarget, $"{recipeName}: failed to create MatchedCookCombo for {extraIngredientIds.Count} extra ingredients");
            return CookingStartResult.Failed($"无法根据 {extraIngredientIds.Count} 个额外食材生成料理结果，已取消开火。");
        }

        var finalFood = cookResult ?? baseFood;

        frame.Recipe = recipe;
        frame.FinalFood = finalFood;
        frame.TargetFoodId = targetFoodId;
        frame.YuumaTopologyLease = yuumaTopologyLease;
        frame.CookerReservation = cookerReservation;
        frame.RecipeCookerType = recipeCookerType;
        frame.CookController = cookController;
        frame.Cooker = cooker;
        frame.BaseIngredientIds = baseIngredientIds;
        return null;
    }

    /// <summary>在同帧真实对象上验证产物、库存、厨具与订单；任何失败仍在首笔扣料之前返回。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CookingStartResult? ValidateCookingStart(ref CookingStartFrame frame)
    {
        var recipeName = frame.RecipeName!;
        var extraIngredientIds = frame.ExtraIngredientIds!;
        var collectionTarget = frame.CollectionTarget!;
        var recipe = frame.Recipe!;
        var finalFood = frame.FinalFood!;
        var yuumaTopologyLease = frame.YuumaTopologyLease;
        var cookerReservation = frame.CookerReservation;
        var recipeCookerType = frame.RecipeCookerType;
        var cookController = frame.CookController!;
        var cooker = frame.Cooker!;
        var baseIngredientIds = frame.BaseIngredientIds!;
        var target = collectionTarget;
        if (!TryValidateMizuchiFoodModifier(
                target,
                finalFood,
                "created-food-before-deduction",
                out var mizuchiModifierDiagnostic))
        {
            AppendAutomationLog(
                "start-failed",
                collectionTarget,
                $"{recipeName}: Mizuchi trial Modifier validation failed before ingredient deduction: {mizuchiModifierDiagnostic}");
            return CookingStartResult.Failed(
                "瑞灵特殊经营成品加料无法在扣除材料前精确确认，已取消开锅："
                + mizuchiModifierDiagnostic);
        }

        if (!RuntimeCookingGenerationTracker.EnsureAttached())
        {
            return CookingStartResult.Failed($"自动料理锅次追踪不可用，已在扣除材料前取消开火：{RuntimeCookingGenerationTracker.Status}");
        }

        if (!TryReadNativeObjectPointer(cookController, out var controllerPointer))
        {
            return CookingStartResult.Failed("无法读取厨具原生身份，已在扣除材料前取消自动开火。");
        }

        if (!TryReadNativeObjectPointer(recipe, out var recipePointer))
        {
            return CookingStartResult.Failed("无法读取配方原生身份，已在扣除材料前取消自动开火。");
        }

        if (!TryRevalidateCookerBeforeStart(
                cookerReservation,
                cookController,
                cooker,
                recipeCookerType,
                out var cookerWaiting,
                out var cookerValidationMessage))
        {
            AppendAutomationLog(
                cookerWaiting ? "start-waiting" : "start-failed",
                collectionTarget,
                $"{recipeName}: {cookerValidationMessage}");
            return cookerWaiting
                ? CookingStartResult.WaitForCooker(cookerValidationMessage)
                : CookingStartResult.Failed(cookerValidationMessage);
        }

        // 与原生 FinishCooking 的禁忌转换前提一致；放在所有材料副作用之前，失败只阻止本订单。
        if (!TryValidateDarkCuisineProduction(target, recipe, finalFood, out var productDiagnostic))
            return CookingStartResult.WaitForCooker(string.IsNullOrWhiteSpace(productDiagnostic)
                ? "料理产物身份尚未确认，尚未扣料。" : productDiagnostic);

        // 上一阶段已验证基础材料与加料合计最多五槽。无加料时复用本次读取的私有数组，
        // 有加料时只复制一次；顺序、重复槽位与随后逐槽扣料的语义保持一致。
        var ingredientIds = baseIngredientIds;
        if (extraIngredientIds.Count > 0)
        {
            ingredientIds = new int[baseIngredientIds.Length + extraIngredientIds.Count];
            baseIngredientIds.CopyTo(ingredientIds, 0);
            for (var i = 0; i < extraIngredientIds.Count; i++)
                ingredientIds[baseIngredientIds.Length + i] = extraIngredientIds[i];
        }
        if (!TryPrepareCookingPayment(frame.RecipeId, recipe, finalFood, ingredientIds, frame.ExpectedRuleSignature ?? "",
                out var payment, out var paymentError))
            return CookingStartResult.WaitForCooker(paymentError);
        if (!HasEnoughIngredients(ingredientIds, baseIngredientIds.Length, payment!, out var missingIngredientId))
        {
            // 此处尚未调用扣料或SetCook，可明确等待新的库存/推荐；不能将同一临时资源
            // 不足重复计为失败，更不能沿用旧方案不断重试。扣料后的异常仍走下方安全屏障。
            AppendAutomationLog("start-waiting", collectionTarget,
                $"{recipeName}: ingredients-unavailable-before-cooking; missing ingredient #{missingIngredientId}; no ingredient deduction or SetCook.");
            return CookingStartResult.WaitForIngredients(
                $"材料库存不足，缺少材料 #{missingIngredientId}；尚未扣料，等待按最新库存重新选择方案。");
        }

        if (!TryCaptureYuumaFoodTargetRevision(
                target,
                out var specialFoodTargetRevision,
                out var specialFoodTargetRevisionError))
        {
            AppendAutomationLog(
                "start-waiting",
                collectionTarget,
                $"{recipeName}: {specialFoodTargetRevisionError}");
            return CookingStartResult.Failed(specialFoodTargetRevisionError);
        }

        if (yuumaTopologyLease != null
            && !YuumaCookerTopologyObserver.TryValidateFreshLease(
                yuumaTopologyLease,
                out var preDeductionTopologyDiagnostic))
        {
            var message = "血池地狱厨具拓扑在扣料前发生变化，自动化将等待新快照重新规划："
                + preDeductionTopologyDiagnostic;
            AppendAutomationLog("start-waiting", collectionTarget, $"{recipeName}: {message}");
            return CookingStartResult.WaitForCooker(message);
        }

        if (!TryValidateCookingTargetOrderLifecycle(
                target,
                "before-ingredient-deduction",
                out var preDeductionOrderDiagnostic))
        {
            AppendAutomationLog(
                "start-failed",
                collectionTarget,
                $"{recipeName}: order lifecycle changed before ingredient deduction: {preDeductionOrderDiagnostic}");
            return CookingStartResult.Failed(
                "目标订单 lifecycle 在扣除材料前已结束或被替换，已取消开锅："
                + preDeductionOrderDiagnostic);
        }


        // 必须等到已有 job 对账之后，避免酒水变化掩盖已经开锅的回执。此处位于最后一个
        // 同步预检点，空杯变上酒、已上酒被替换或精确字段不可读，均返回可恢复等待。
        if (frame.ExpectedServedBeverageId is int expectedBeverage
            && !TryValidateCookingServedBeverage(target, frame.RareRuntimeOrder, expectedBeverage, out var beverageError))
            return CookingStartResult.WaitForCooker(beverageError);

        frame.ControllerPointer = controllerPointer;
        frame.RecipePointer = recipePointer;
        frame.CookerValidationMessage = cookerValidationMessage;
        frame.IngredientIds = ingredientIds;
        frame.Payment = payment;
        frame.SpecialFoodTargetRevision = specialFoodTargetRevision;
        return null;
    }

    /// <summary>确认送达字段仍属于同一原生订单与客人。本门禁仅核验已上桌的酒水，不将待送达动画当成实物。</summary>
    private static bool TryValidateCookingServedBeverage(CookingCollectionTarget target, RuntimeOrderMatch? current,
        int expected, out string diagnostic)
    {
        diagnostic = "无法确认选锅时绑定的稀客订单及实际酒水，等待当前订单重新推荐。";
        if (expected < -1 || current?.Order == null || current.Controller == null) return false;
        try
        {
            if (!TryMatchRuntimeOrderBinding(target.OrderBinding, current.Order, current.Controller, out _)
                || !TryReadOrderServedItem(current.Order, RuntimeDeliveryItemKind.Beverage, out var served, out _))
                return false;
            if (served == null)
            {
                if (expected == -1) return true;
            }
            else
            {
                // Sellable.Type 原生酒水为 1，ID 从真实对象读取，不能沿用订单请求标签、库存或拟送酒水。
                if (!TryReadSellableIdentity(served, out var type, out var id) || type != 1) return false;
                if (id == expected) return true;
            }
            diagnostic = "稀客已经上桌的酒水与选锅时不同，等待按实际酒水重新推荐。";
            return false;
        }
        catch (Exception ex)
        {
            diagnostic += ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>执行不可跨帧拆开的提交链；扣料后任一不确定结果沿用原有安全屏障，禁止自动重试。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CookingStartResult CommitCookingStart(ref CookingStartFrame frame)
    {
        var recipeName = frame.RecipeName!;
        var collectionTarget = frame.CollectionTarget!;
        var recipe = frame.Recipe!;
        var finalFood = frame.FinalFood!;
        var yuumaTopologyLease = frame.YuumaTopologyLease;
        var cookerReservation = frame.CookerReservation;
        var recipeCookerType = frame.RecipeCookerType;
        var cookController = frame.CookController!;
        var cooker = frame.Cooker!;
        var ingredientIds = frame.IngredientIds!;
        var target = collectionTarget;
        var payment = frame.Payment!;
        var paymentAudit = CookingPaymentAudit.Begin(ingredientIds);
        bool couldReturnIngredients;
        try
        {
            using var deductionScope = RuntimePerformanceDiagnostics.MeasureStage("action.cook.deduct");
            couldReturnIngredients = CommitCookingPayment(payment, ingredientIds, frame.BaseIngredientIds!.Length, paymentAudit);
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            paymentAudit?.Finish(ref frame, payment, settled: false);
            AppendAutomationLog("start-unowned", collectionTarget, $"{recipeName}: cooking cost/count became uncertain: {message}");
            return BlockCookingStartUnowned(target, $"本锅材料、返还或效果次数的提交结果无法确认，已暂停以免重复结算：{message}");
        }

        paymentAudit?.Finish(ref frame, payment, settled: true);
        if (!TryRevalidateCookerBeforeStart(
                cookerReservation,
                cookController,
                cooker,
                recipeCookerType,
                out _,
                out var finalCookerValidationMessage))
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: cooker reservation changed after ingredient deduction: "
                + finalCookerValidationMessage);
            return BlockCookingStartUnowned(
                target,
                "本锅费用已结算，但精确预约的厨具身份、位置或挑战锁定状态在开火前发生变化；"
                + "Mod 未调用 SetCook，自动化已暂停以避免重复扣料："
                + finalCookerValidationMessage);
        }

        if (yuumaTopologyLease != null
            && !YuumaCookerTopologyObserver.TryValidateFreshLease(
                yuumaTopologyLease,
                out var preSetCookTopologyDiagnostic))
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: topology changed after ingredient deduction: {preSetCookTopologyDiagnostic}");
            return BlockCookingStartUnowned(
                target,
                "本锅费用已结算，但血池地狱厨具拓扑在 SetCook 前发生变化；"
                + "Mod 未调用 SetCook，自动化已暂停以避免重复扣料："
                + preSetCookTopologyDiagnostic);
        }

        if (!TryValidateCookingTargetOrderLifecycle(
                target,
                "immediately-before-set-cook",
                out var preSetCookOrderDiagnostic))
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: order lifecycle changed after ingredient deduction: {preSetCookOrderDiagnostic}");
            return BlockCookingStartUnowned(
                target,
                "本锅费用已结算，但目标订单 lifecycle 在 SetCook 前已结束或被替换；"
                + "Mod 未调用 SetCook，自动化已暂停以避免重复扣料："
                + preSetCookOrderDiagnostic);
        }

        try
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.setCook"))
                InvokeInstance(cookController, "SetCook", new object?[] { finalFood, payment.Quick ? null : recipe, couldReturnIngredients });
        }
        catch (Exception ex)
        {
                var message = ex.GetBaseException().Message;
                AppendAutomationLog("start-unowned", collectionTarget, $"{recipeName}: SetCook failed after material deduction: {message}; cooker={DescribeCookController(cookController)}");
                return BlockCookingStartUnowned(
                    target,
                    $"本锅费用已结算，但游戏开火入口执行异常；为避免重复扣料和重复开锅，自动化已暂停并保留厨具当前状态：{message}");
        }

        if (!RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(
                cookController,
                out var ownershipSnapshot,
                out var ownershipDiagnostic)
            || ownershipSnapshot.LastMutation != RuntimeCookingContentMutation.SetCook
            || !ownershipSnapshot.MutationCompleted)
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: {ownershipDiagnostic}; mutation={ownershipSnapshot.LastMutation}; "
                + $"cooker={DescribeCookController(cookController)}");
            return BlockCookingStartUnowned(
                target,
                $"料理已经写入厨具，但未能立即取得本次 SetCook 的安全所有权，"
                + $"已交还玩家手动处理且不会自动操作该厨具：{ownershipDiagnostic}");
        }

        // 快煮原生用空配方得到 0.01 秒且跳过普通锅型时间回调。倒计时与所有权轮询均需要
        // 精确配方；仅在确认刚提交的这一锅仍为原生快煮初态时补回本次配方，不重做 SetCook。
        if (payment.Quick && !TryBindQuickCookingRecipe(cookController, finalFood, recipe, ownershipSnapshot, out var quickError))
            return BlockCookingStartUnowned(target, quickError);

        CookingQteResult qteResult;
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.qte")) qteResult = TryHandleCookingQte();
        if (yuumaTopologyLease != null
            && !YuumaCookerTopologyObserver.TryValidateFreshLease(
                yuumaTopologyLease,
                out var preCountdownTopologyDiagnostic))
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: topology changed after SetCook: {preCountdownTopologyDiagnostic}");
            return BlockCookingStartUnowned(
                target,
                "料理已经写入厨具，但血池地狱厨具拓扑在倒计时前发生变化；"
                + "自动化已停止且不会继续访问原厨具："
                + preCountdownTopologyDiagnostic);
        }

        try
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.countdown"))
                InvokeInstance(cookController, "StartCookCountDown", new object?[] { 1f, false });
        }
        catch (Exception ex)
        {
                var message = ex.GetBaseException().Message;
                AppendAutomationLog(
                    "start-unowned",
                    collectionTarget,
                    $"{recipeName}: StartCookCountDown failed: {message}; generation={ownershipSnapshot.Generation}; "
                    + $"contentRevision={ownershipSnapshot.ContentRevision}; cooker={DescribeCookController(cookController)}");
                return BlockCookingStartUnowned(
                    target,
                    $"料理已经写入厨具，但游戏倒计时入口执行异常；自动化已暂停并保留该厨具供玩家处理：{message}");
        }

        // 原生 StartCookCountDown（0x526BF0）已在同栈通知 OnCookerStartCookCallback。
        // 此处再次调用会让瑞灵等订阅者对同一锅收到两次事件。
        // 此处只是同步方法边界，不是事务结束；原生回调后的复核和登记仍必须紧接执行。
        using (RuntimePerformanceDiagnostics.MeasureStage("action.cook.register"))
            return CompleteCookingStartRegistration(ref frame, ownershipSnapshot, ownershipDiagnostic, qteResult);
    }

    /// <summary>复核原生回调后的拓扑及锅次所有权，然后登记精确 job；失败仍保留原安全屏障。</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CookingStartResult CompleteCookingStartRegistration(
        ref CookingStartFrame frame,
        RuntimeCookingOwnershipSnapshot ownershipSnapshot,
        string ownershipDiagnostic,
        CookingQteResult qteResult)
    {
        var recipeId = frame.RecipeId;
        var recipeName = frame.RecipeName!;
        var extraIngredientIds = frame.ExtraIngredientIds!;
        var collectionTarget = frame.CollectionTarget!;
        var recipe = frame.Recipe!;
        var finalFood = frame.FinalFood!;
        var targetFoodId = frame.TargetFoodId;
        var yuumaTopologyLease = frame.YuumaTopologyLease;
        var cookerReservation = frame.CookerReservation;
        var cookController = frame.CookController!;
        var controllerPointer = frame.ControllerPointer;
        var recipePointer = frame.RecipePointer;
        var cookerValidationMessage = frame.CookerValidationMessage!;
        var specialFoodTargetRevision = frame.SpecialFoodTargetRevision;
        var target = collectionTarget;
        if (yuumaTopologyLease != null
            && !YuumaCookerTopologyObserver.TryValidateFreshLease(
                yuumaTopologyLease,
                out var postStartTopologyDiagnostic))
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: topology changed during native start callbacks: {postStartTopologyDiagnostic}");
            return BlockCookingStartUnowned(
                target,
                "料理已经开火，但血池地狱厨具拓扑在原生开锅回调期间发生变化；"
                + "自动化已停止且不会读取或操作原厨具："
                + postStartTopologyDiagnostic);
        }

        if (!TryValidateCookerStart(cookController, recipe, targetFoodId, out var startDiagnostic))
        {
            AppendAutomationLog("start-failed", collectionTarget, $"{recipeName}: {startDiagnostic}; cooker={DescribeCookController(cookController)}");
            return BlockCookingStartUnowned(
                target,
                $"料理已经开火，但厨具状态无法安全验证；自动化已暂停并保留该厨具供玩家处理：{startDiagnostic}");
        }

        if (!RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(
                cookController,
                out var validatedOwnership,
                out var validatedOwnershipDiagnostic)
            || validatedOwnership != ownershipSnapshot)
        {
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: ownership changed during native start callbacks; initial={ownershipDiagnostic}; "
                + $"current={validatedOwnershipDiagnostic}; cooker={DescribeCookController(cookController)}");
            return BlockCookingStartUnowned(
                target,
                $"料理开火回调期间厨具内容所有权已经变化，已交还玩家手动处理且不会自动操作该厨具："
                + validatedOwnershipDiagnostic);
        }

        AutomationCookingJob cookingJob;
        try
        {
            cookingJob = RegisterAutomationCookingJob(
                cookController,
                cookerReservation,
                controllerPointer,
                ownershipSnapshot,
                recipePointer,
                finalFood,
                recipeName,
                target,
                specialFoodTargetRevision);
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;
            AppendAutomationLog(
                "start-unowned",
                collectionTarget,
                $"{recipeName}: job registration failed: {message}; generation={ownershipSnapshot.Generation}; "
                + $"contentRevision={ownershipSnapshot.ContentRevision}; cooker={DescribeCookController(cookController)}");
            return BlockCookingStartUnowned(
                target,
                $"料理已经开火，但自动料理 job 登记失败；自动化已暂停并保留该厨具供玩家处理：{message}");
        }

        var extraText = extraIngredientIds.Count == 0 ? "不加料" : string.Join(",", extraIngredientIds);
        AppendAutomationLog(
            "start-ok",
            collectionTarget,
            $"{recipeName}; cooker={DescribeCookController(cookController)}; "
            + $"extra={extraText}; {cookerValidationMessage}; {startDiagnostic}");
        return CookingStartResult.Succeeded(
            $"{recipeName} 已开始制作（配方 #{recipeId}，加料：{extraText}）。",
            qteResult.Message,
            qteResult.Skipped,
            jobId: cookingJob.JobId);
    }

    private static CookingStartResult BlockCookingStartUnowned(
        CookingCollectionTarget target,
        string message)
    {
        RecordAutomationRuntimeEvent(
            OrderPreparationStepCodes.CookingStartUnowned,
            target,
            message,
            outcome: "blocked",
            reasonCode: "cooking-start-unowned",
            terminal: true);
        return CookingStartResult.Failed(message, OrderPreparationStepCodes.CookingStartUnowned);
    }

    private static bool TryValidateCookerStart(
        object cookController,
        object recipe,
        int targetFoodId,
        out string diagnostic)
    {
        if (!TryReadExactMemberValue(
                cookController,
                out var rawPhase,
                out var phaseDiagnostic,
                "Phase",
                "<Phase>k__BackingField"))
        {
            diagnostic = $"厨具阶段不可读：{phaseDiagnostic}";
            return false;
        }

        var phase = ToInt(rawPhase, -1);
        if (phase < 0)
        {
            diagnostic = $"厨具阶段值无效：{rawPhase}";
            return false;
        }
        var result = ReadCookControllerResult(cookController, out var invalidResultDiagnostic);
        if (result == null)
        {
            diagnostic = string.IsNullOrWhiteSpace(invalidResultDiagnostic)
                ? $"未读取到厨具成品对象，phase={phase}"
                : $"厨具成品对象无效：{invalidResultDiagnostic}，phase={phase}";
            return false;
        }

        var resultFoodId = ReadSellableId(result);
        if (!IsSellable(result, sellableType: 0, id: targetFoodId))
        {
            diagnostic = $"厨具成品不是目标料理：actual=#{resultFoodId}; expected=#{targetFoodId}; phase={phase}";
            return false;
        }

        var chosenRecipe = ReadCookControllerChosenRecipe(cookController);
        if (chosenRecipe == null)
        {
            diagnostic = $"未读取到厨具目标配方，result=#{resultFoodId}; phase={phase}";
            return false;
        }

        var chosenFoodId = ToInt(ReadMember(chosenRecipe, "foodID"), int.MinValue);
        if (!IsSameObject(chosenRecipe, recipe) && chosenFoodId != targetFoodId)
        {
            diagnostic = $"厨具目标配方不匹配：chosenFood=#{chosenFoodId}; expectedFood=#{targetFoodId}; result=#{resultFoodId}; phase={phase}";
            return false;
        }

        if (phase == 0)
        {
            diagnostic = $"厨具仍为空闲状态：result=#{resultFoodId}; chosenFood=#{chosenFoodId}; phase={phase}";
            return false;
        }

        diagnostic = $"startValidated=1; phase={phase}; result=#{resultFoodId}; chosenFood=#{chosenFoodId}";
        return true;
    }

    /// <summary>
    /// 尝试直接结算游戏原生 QTE，避免自动开火后弹出音游面板打断流程。
    /// </summary>
    private static CookingQteResult TryHandleCookingQte()
    {
        var completed = TryCompleteCookingQte(out var completeMessage);
        return completed
            ? CookingQteResult.Completed($"{completeMessage}；不会打开原生音游面板。")
            : CookingQteResult.Skip($"{completeMessage}；料理流程已继续。");
    }

    /// <summary>
    /// QTE 自动处理结果。
    /// </summary>
    private sealed class CookingQteResult
    {
        public string Message { get; private init; } = "";
        public bool Skipped { get; private init; }
        public static CookingQteResult Skip(string message)
        {
            return new CookingQteResult
            {
                Message = message,
                Skipped = true,
            };
        }

        public static CookingQteResult Completed(string message)
        {
            return new CookingQteResult
            {
                Message = message,
                Skipped = false,
            };
        }
    }

    /// <summary>
    /// 调用游戏 QTE 奖励管理器的成功回调。
    /// </summary>
    /// <param name="message">返回给订单准备步骤的说明文本。</param>
    /// <returns>成功调用原生结算入口时返回 <c>true</c>。</returns>
    private static bool TryCompleteCookingQte(out string message)
    {
        try
        {
            var manager = GetSingletonInstance(QteRewardManagerTypeName);
            if (manager == null)
            {
                message = "自动完成原生 QTE 失败：QTE 奖励管理器不可用。";
                return false;
            }

            InvokeInstance(manager, "OnQTESucceeded", new object?[] { -1, true });
            message = "已尝试自动完成原生 QTE 奖励结算。";
            return true;
        }
        catch (Exception ex)
        {
            message = $"自动完成原生 QTE 失败：{ex.GetBaseException().Message}";
            return false;
        }
    }

    /// <summary>
    /// 登记一个等待出锅后直接送达的烹饪任务。
    /// </summary>
    /// <remarks>
    /// 同一目标只保留一个回执；同一厨具只允许一个仍持有 controller lease 的 job。
    /// 已释放 lease 的回执不再占用厨具，可与该厨具后续的新 job 并存。
    /// </remarks>
    private static AutomationCookingJob RegisterAutomationCookingJob(
        object cookController,
        RuntimeCookerReservation cookerReservation,
        nint controllerPointer,
        RuntimeCookingOwnershipSnapshot ownershipSnapshot,
        nint chosenRecipePointer,
        object initialResult,
        string recipeName,
        CookingCollectionTarget target,
        long specialFoodTargetRevision)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive)
        {
            throw new InvalidOperationException("Night-business session ended before cooking job registration.");
        }

        var sessionGeneration = lifecycle.Generation;
        lock (AutomationCookingJobLock)
        {
            lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            if (!lifecycle.IsActive || lifecycle.Generation != sessionGeneration)
            {
                throw new InvalidOperationException("Night-business session changed before cooking job registration.");
            }

            if (!RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(
                    cookController,
                    out var registrationOwnership,
                    out var registrationOwnershipDiagnostic)
                || registrationOwnership != ownershipSnapshot)
            {
                throw new InvalidOperationException(
                    "Cooking ownership changed before job registration: "
                    + registrationOwnershipDiagnostic);
            }

            var duplicateTarget = AutomationCookingJobs.FirstOrDefault(job =>
                IsSameCookingCollectionTarget(job.Target, target));
            if (duplicateTarget != null)
            {
                throw new InvalidOperationException(
                    $"Duplicate cooking target reached registration after the pre-side-effect guard: {duplicateTarget.JobId}.");
            }

            var controllerOwner = AutomationCookingJobs.FirstOrDefault(job =>
                job.HoldsControllerReservation
                && job.ControllerPointer == controllerPointer);
            if (controllerOwner != null)
            {
                throw new InvalidOperationException(
                    $"Cook controller reached registration with an existing active lease: {controllerOwner.JobId}.");
            }

            var nowUtc = DateTime.UtcNow;
            var phase = ToInt(TryInvokeInstanceValue(cookController, "get_Phase") ?? ReadMember(cookController, "Phase"), -1);
            var progress = ToFloat(TryInvokeInstanceValue(cookController, "get_CookingProgress") ?? ReadMember(cookController, "CookingProgress"), 0f);
            TryReadNativeObjectPointer(initialResult, out var resultPointer);
            lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            if (!lifecycle.IsActive || lifecycle.Generation != sessionGeneration)
            {
                throw new InvalidOperationException("Night-business session changed during cooking job registration.");
            }

            AutomationCookingJobSequence++;
            var job = new AutomationCookingJob
            {
                JobId = $"CJ-{AutomationCookingJobSequence:D6}",
                CookerReservation = cookerReservation,
                ControllerPointer = controllerPointer,
                Generation = ownershipSnapshot.Generation,
                ContentRevision = ownershipSnapshot.ContentRevision,
                ChosenRecipePointer = chosenRecipePointer,
                RecipeName = recipeName,
                CreatedAtUtc = nowUtc,
                Target = target,
                SpecialFoodTargetRevision = specialFoodTargetRevision,
                Tracker = new AutomationCookingJobTracker(ownershipSnapshot.Generation, nowUtc, phase, progress),
                DeliveryTimeoutClock = new AutomationEffectiveTimeoutClock(nowUtc, initiallyEligible: false),
                ManualHandoffMissingOrderClock = new AutomationEffectiveTimeoutClock(nowUtc, initiallyEligible: false),
                ManualHandoffReadFailureClock = new AutomationEffectiveTimeoutClock(nowUtc, initiallyEligible: false),
                CurrentResultPointer = resultPointer,
            };
            ApplyAutomationCookingJobControlDecision(
                job,
                GetPendingCookingJobControlStage(job),
                ObserveAutomationCookingJobControl(
                    job,
                    GetPendingCookingJobControlStage(job),
                    nowUtc),
                nowUtc);
            AutomationCookingJobs.Add(job);
            AppendAutomationLog(
                "job-add",
                target,
                job.FormatLogContext($"recipe={recipeName}"));
            if (target.SpecialFoodTargetPolicy != null)
            {
                AppendSpecialFoodTargetCookingJobDiagnostic(
                    "job-add",
                    job,
                    "registered",
                    detail: job.FormatLogContext($"recipe={recipeName}"));
            }

            return job;
        }
    }

    /// <summary>
    /// 判断指定普客订单是否已有目标料理正在制作。
    /// </summary>
    /// <remarks>
    /// 只接受与 job 锁定 token 相同的 order/controller/lifecycle；前端 order key 仅用于候选定位。
    /// </remarks>
    private static bool HasNormalOrderCookingJob(
        string orderKey,
        object order,
        object controller,
        int deskCode,
        int foodId,
        int beverageId,
        out string message)
    {
        lock (AutomationCookingJobLock)
        {
            foreach (var job in AutomationCookingJobs)
            {
                if (!IsMatchingNormalOrderCookingJob(job, orderKey, order, controller, foodId, beverageId)) continue;
                message = FormatNormalOrderCookingJobMessage(job, deskCode);
                return true;
            }

        }

        message = "";
        return false;
    }

    private static (bool Delivered, bool CompletedOrder, string StepName, string Message, string Code)
        TryProcessNormalOrderCookingJob(
            string orderKey,
            object order,
            object controller,
            int deskCode,
            int foodId,
            int beverageId)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive)
        {
            return (false, false, "普客送达料理", "夜间经营会话已结束，已停止料理任务处理。", OrderPreparationStepCodes.NightBusinessLifecycleUnavailable);
        }

        var sessionGeneration = lifecycle.Generation;
        lock (AutomationCookingJobLock)
        {
            for (var i = AutomationCookingJobs.Count - 1; i >= 0; i--)
            {
                var job = AutomationCookingJobs[i];
                if (!IsMatchingNormalOrderCookingJob(job, orderKey, order, controller, foodId, beverageId)) continue;

                (bool Remove, string Message, string Code) result;
                try
                {
                    result = TryProcessAutomationCookingJob(job);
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
                lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
                if (!lifecycle.IsActive
                    || lifecycle.Generation != sessionGeneration
                    || i >= AutomationCookingJobs.Count
                    || !ReferenceEquals(AutomationCookingJobs[i], job))
                {
                    return (false, false, "普客送达料理", "夜间经营会话已结束，已停止料理任务处理。", OrderPreparationStepCodes.NightBusinessLifecycleUnavailable);
                }

                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    AppendAutomationLog("job", job.Target, job.FormatLogContext(result.Message));
                }

                if (result.Remove)
                {
                    AppendAutomationLog("job-remove", job.Target, job.FormatLogContext($"age={(DateTime.UtcNow - job.CreatedAtUtc).TotalSeconds:F1}s; code={result.Code}"));
                    AutomationCookingJobs.RemoveAt(i);
                }

                if (job.FoodDeliveryEvaluationState == AutomationFoodDeliveryEvaluationState.Completed)
                {
                    return (true, true, "普客送达料理", string.IsNullOrWhiteSpace(result.Message)
                        ? $"{job.Target.FoodName} 已直接送达普客订单并完成评价。"
                        : result.Message,
                        result.Code);
                }

                if (job.FoodDeliveryEvaluationState == AutomationFoodDeliveryEvaluationState.CommitUncertain)
                {
                    return (false, false, "普客送达料理", result.Message, result.Code);
                }

                if (job.FoodDeliveryEvaluationState == AutomationFoodDeliveryEvaluationState.OrderTerminated)
                {
                    return (true, true, "普客送达料理", result.Message, result.Code);
                }

                if (job.FoodDeliveryEvaluationState is AutomationFoodDeliveryEvaluationState.TargetMismatch
                    or AutomationFoodDeliveryEvaluationState.CloseoutUnresolved)
                {
                    return (false, false, "普客送达料理", result.Message, result.Code);
                }

                if (result.Code == OrderPreparationStepCodes.FoodDelivered)
                {
                    return (true, false, "普客送达料理", string.IsNullOrWhiteSpace(result.Message)
                        ? $"{job.Target.FoodName} 已直接送达普客订单。"
                        : result.Message,
                        string.IsNullOrWhiteSpace(result.Code) ? OrderPreparationStepCodes.FoodDelivered : result.Code);
                }

                if (result.Remove && IsYuumaBossTarget(job.Target))
                {
                    return (false, false, "普客送达料理", result.Message, result.Code);
                }

                if (ReadOrderServedFood(order) != null)
                {
                    return (true, false, "普客送达料理", string.IsNullOrWhiteSpace(result.Message)
                        ? $"{job.Target.FoodName} 已直接送达普客订单。"
                        : result.Message,
                        string.IsNullOrWhiteSpace(result.Code) ? OrderPreparationStepCodes.FoodDelivered : result.Code);
                }

                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    return (false, false, "普客送达料理", result.Message, result.Code);
                }

                return (false, false, "普客开始料理", FormatNormalOrderCookingJobMessage(job, deskCode), OrderPreparationStepCodes.CookingPending);
            }
        }

        return (false, false, "", "", "");
    }

    private static bool IsMatchingNormalOrderCookingJob(
        AutomationCookingJob job,
        string orderKey,
        object order,
        object controller,
        int foodId,
        int beverageId)
    {
        if (job.Target.Kind != CookingCollectionTargetKind.NormalOrder) return false;
        if (job.Target.FoodId != foodId) return false;
        if (job.Target.BeverageId >= 0 && beverageId >= 0 && job.Target.BeverageId != beverageId) return false;
        if (!string.IsNullOrWhiteSpace(orderKey) && !string.IsNullOrWhiteSpace(job.Target.OrderKey))
        {
            if (!string.Equals(orderKey, job.Target.OrderKey, StringComparison.Ordinal)) return false;
        }

        return TryMatchRuntimeOrderBinding(
            job.Target.OrderBinding,
            order,
            controller,
            out _);
    }

    private static string FormatNormalOrderCookingJobMessage(AutomationCookingJob job, int deskCode)
    {
        var observedAtUtc = DateTime.UtcNow;
        var stage = GetPendingCookingJobControlStage(job);
        ApplyAutomationCookingJobControlDecision(
            job,
            stage,
            ObserveAutomationCookingJobControl(job, stage, observedAtUtc),
            observedAtUtc);
        var targetText = job.Target.DeskCode == deskCode
            ? $"桌 {deskCode + 1} 的目标料理 {job.Target.FoodName}"
            : $"目标料理 {job.Target.FoodName}";
        return !job.ControlSuspended
            ? $"{targetText} 已在制作中，等待完成后会自动直接送达。"
            : $"{targetText} 已在制作中；{job.ControlMessage}";
    }

    private static bool TryFindAutomationCookingJob(
        CookingCollectionTarget target,
        out AutomationCookingJob? existingJob,
        out string message)
    {
        lock (AutomationCookingJobLock)
        {
            foreach (var job in AutomationCookingJobs)
            {
                if (!IsSameCookingCollectionTarget(job.Target, target)) continue;
                var observedAtUtc = DateTime.UtcNow;
                var stage = job.TransactionStage == "evaluation-receipt"
                    ? RuntimeAutomationControlStage.OrderEvaluation
                    : GetPendingCookingJobControlStage(job);
                ApplyAutomationCookingJobControlDecision(
                    job,
                    stage,
                    ObserveAutomationCookingJobControl(job, stage, observedAtUtc),
                    observedAtUtc);

                existingJob = job;
                message = job.TransactionStage == "evaluation-receipt"
                    ? $"目标料理 {job.Target.FoodName} 已送达并释放厨具，正在等待精确订单评价终态；不会重复开锅或送达。"
                    : job.ManualHandoffExpired
                    ? $"同一订单仍有过期目标料理 {job.Target.FoodName} 等待玩家处理；"
                        + "当前目标不会重复开锅，其他订单不受影响。"
                    : !job.ControlSuspended
                    ? $"目标料理 {job.Target.FoodName} 已在制作中，等待完成后会自动直接送达。"
                    : $"目标料理 {job.Target.FoodName} 已在制作中；{job.ControlMessage}";
                return true;
            }

            if (IsYuumaBossTarget(target))
            {
                foreach (var job in AutomationCookingJobs)
                {
                    if (!job.ManualHandoffObserved
                        || !IsYuumaBossTarget(job.Target)
                        || !IsSameCookingOrderIdentity(job.Target, target))
                    {
                        continue;
                    }

                    existingJob = job;
                    message = job.ManualHandoffExpired
                        ? $"同一订单仍有过期目标料理 {job.Target.FoodName} 等待玩家处理；"
                            + "当前目标不会重复开锅，其他订单不受影响。"
                        : $"同一订单的目标料理 {job.Target.FoodName} 已进入手动交接；"
                            + "交接完成前不会为该订单的目标变化重复开锅。";
                    return true;
                }
            }
        }

        existingJob = null;
        message = "";
        return false;
    }

    private static bool IsSameCookingOrderIdentity(
        CookingCollectionTarget left,
        CookingCollectionTarget right)
    {
        if (left.Kind != right.Kind
            || !string.Equals(
                left.SpecialBusinessRole,
                right.SpecialBusinessRole,
                StringComparison.Ordinal))
        {
            return false;
        }

        if (!HasSameRuntimeOrderBindingIdentity(left.OrderBinding, right.OrderBinding))
        {
            return false;
        }

        if (left.Kind == CookingCollectionTargetKind.NormalOrder
            && !string.IsNullOrWhiteSpace(left.OrderKey)
            && !string.IsNullOrWhiteSpace(right.OrderKey))
        {
            return string.Equals(left.OrderKey, right.OrderKey, StringComparison.Ordinal);
        }

        return true;
    }

    /// <summary>
    /// 判断两个出锅处理目标是否代表同一个业务目标。
    /// </summary>
    private static bool IsSameCookingCollectionTarget(CookingCollectionTarget left, CookingCollectionTarget right)
    {
        if (left.Kind != right.Kind) return false;
        if (!string.Equals(
                left.SpecialBusinessRole,
                right.SpecialBusinessRole,
                StringComparison.Ordinal))
        {
            return false;
        }

        var leftSpecialPolicy = left.SpecialFoodTargetPolicy;
        var rightSpecialPolicy = right.SpecialFoodTargetPolicy;
        if ((leftSpecialPolicy == null) != (rightSpecialPolicy == null))
        {
            return false;
        }

        if (leftSpecialPolicy != null
            && rightSpecialPolicy != null
            && !leftSpecialPolicy.HasSameIdentity(rightSpecialPolicy))
        {
            return false;
        }

        if (left.SpecialFoodTargetRevision != right.SpecialFoodTargetRevision)
        {
            return false;
        }

        if (left.AllowYuumaControlledProgression != right.AllowYuumaControlledProgression)
        {
            return false;
        }

        if (left.Kind == CookingCollectionTargetKind.RareOrder)
        {
            return HasSameRuntimeOrderBindingIdentity(left.OrderBinding, right.OrderBinding)
                && RareOrderIdentityMatcher.IsSameCookingTarget(
                left.TraceId,
                left.FoodId,
                new RareOrderIdentity(left.DeskCode >= 0 ? left.DeskCode : null, left.RuntimeGuestId, left.FoodTagId, left.BeverageTagId),
                right.TraceId,
                right.FoodId,
                new RareOrderIdentity(right.DeskCode >= 0 ? right.DeskCode : null, right.RuntimeGuestId, right.FoodTagId, right.BeverageTagId));
        }

        if (left.Kind != CookingCollectionTargetKind.NormalOrder) return false;
        if (left.FoodId != right.FoodId) return false;
        if (!HasSameRuntimeOrderBindingIdentity(left.OrderBinding, right.OrderBinding)) return false;
        if (!string.IsNullOrWhiteSpace(left.OrderKey) && !string.IsNullOrWhiteSpace(right.OrderKey))
        {
            return string.Equals(left.OrderKey, right.OrderKey, StringComparison.Ordinal);
        }

        return true;
    }

    private static bool HasSameRuntimeOrderBindingIdentity(
        RuntimeOrderBindingToken? left,
        RuntimeOrderBindingToken? right)
    {
        return left.HasValue
            && right.HasValue
            && left.Value.BusinessGeneration == right.Value.BusinessGeneration
            && left.Value.OrderKind == right.Value.OrderKind
            && left.Value.OrderPointer == right.Value.OrderPointer
            && left.Value.ControllerPointer == right.Value.ControllerPointer
            && left.Value.LifecycleSequence == right.Value.LifecycleSequence;
    }

    /// <summary>
    /// 从当前物理厨具目录重新绑定一个自动料理 job。
    /// </summary>
    /// <remarks>
    /// 返回的 controller 只允许在当前同步调用栈使用；job 不保存 IL2CPP wrapper。
    /// </remarks>
    private static bool TryReacquireAutomationCooker(
        AutomationCookingJob job,
        out RuntimeAutomationCookerBinding binding,
        out AutomationCookerReacquireFailureKind failureKind,
        out string diagnostic,
        RuntimeCookingContentMutation? expectedCompletedMutation = null,
        long minimumContentRevision = 0)
    {
        using var timing = RuntimePerformanceDiagnostics.MeasureStage("action.collect.reacquire");
        binding = null!;
        failureKind = AutomationCookerReacquireFailureKind.TransientUnavailable;

        YuumaCookerTopologyLease? yuumaTopologyLease = null;
        if (IsYuumaBossTarget(job.Target)
            && !YuumaCookerTopologyObserver.TryAcquireFreshLease(
                out yuumaTopologyLease,
                out var topologyLeaseDiagnostic))
        {
            diagnostic = $"yuuma-topology-lease-unavailable; {topologyLeaseDiagnostic}";
            return false;
        }

        var cookSystem = RuntimeCookerReflection.GetCookSystemManager();
        if (cookSystem == null)
        {
            diagnostic = "cook-system-manager-unavailable";
            return false;
        }

        if (!RuntimeCookerReflection.TryReadLockedCookerPositions(
                out var lockedPositions,
                out var lockedStatus))
        {
            diagnostic = $"locked-cookers-unavailable; {lockedStatus}";
            return false;
        }

        if (!RuntimeCookerReflection.TryReadCookerControllerEntriesFromCookSystem(
                cookSystem,
                lockedPositions,
                out var entries,
                out var entriesStatus))
        {
            diagnostic = $"all-cookers-unavailable; {entriesStatus}; {lockedStatus}";
            return false;
        }

        if (!job.CookerReservation.TryMatch(entries, out var entry, out var reservationError))
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            diagnostic = $"reservation-invalidated; {reservationError}; {entriesStatus}; {lockedStatus}";
            return false;
        }

        if (lockedPositions.Contains(job.CookerReservation.GridPosition))
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            diagnostic = $"controller-challenge-locked; reservation={job.CookerReservation}; "
                + $"{entriesStatus}; {lockedStatus}";
            return false;
        }

        if (!TryReadNativeObjectPointer(entry.Controller, out var controllerPointer))
        {
            diagnostic = $"controller-pointer-unavailable; reservation={job.CookerReservation}; {entriesStatus}";
            return false;
        }

        if (controllerPointer != job.ControllerPointer)
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            diagnostic = $"controller-pointer-changed; expected=0x{(long)job.ControllerPointer:X}; "
                + $"actual=0x{(long)controllerPointer:X}; reservation={job.CookerReservation}";
            return false;
        }

        if (!RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(
                entry.Controller,
                out var ownershipBefore,
                out var ownershipBeforeDiagnostic))
        {
            diagnostic = $"ownership-before-unavailable; {ownershipBeforeDiagnostic}";
            return false;
        }

        if (!RuntimeCookerReflection.TryReadCookerControllerState(
                entry.Controller,
                out var state,
                out var stateStatus))
        {
            diagnostic = $"controller-state-unavailable; {stateStatus}; {entriesStatus}; {lockedStatus}";
            return false;
        }

        var challengeGate = job.CookerReservation.EvaluateChallengeGate(
            lockedPositions,
            state.CouldOpen);
        if (challengeGate == RuntimeCookerChallengeGateState.Inconsistent)
        {
            diagnostic = $"challenge-gate-inconsistent; reservation={job.CookerReservation}; "
                + $"couldOpen={state.CouldOpen}; {stateStatus}; {lockedStatus}";
            return false;
        }

        if (state.IsEmptyDesk)
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            diagnostic = $"controller-became-empty-slot; reservation={job.CookerReservation}; {stateStatus}";
            return false;
        }

        object? rawProgress;
        try
        {
            rawProgress = TryInvokeInstanceValue(entry.Controller, "get_CookingProgress")
                ?? ReadMember(entry.Controller, "CookingProgress");
        }
        catch (Exception ex)
        {
            diagnostic = $"cooking-progress-unavailable; {ex.GetBaseException().Message}";
            return false;
        }

        if (rawProgress == null)
        {
            diagnostic = "cooking-progress-missing";
            return false;
        }

        var progress = ToFloat(rawProgress, float.NaN);
        if (float.IsNaN(progress) || float.IsInfinity(progress))
        {
            diagnostic = $"cooking-progress-invalid; value={rawProgress}";
            return false;
        }

        if (!RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(
                entry.Controller,
                out var ownershipAfter,
                out var ownershipAfterDiagnostic))
        {
            diagnostic = $"ownership-after-unavailable; {ownershipAfterDiagnostic}";
            return false;
        }

        if (ownershipBefore != ownershipAfter)
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            diagnostic = $"ownership-changed-during-rebind; before={ownershipBeforeDiagnostic}; "
                + $"after={ownershipAfterDiagnostic}";
            return false;
        }

        var ownershipMatches = expectedCompletedMutation.HasValue
            ? ownershipAfter.Generation == job.Generation
                && ownershipAfter.ContentRevision > minimumContentRevision
                && ownershipAfter.LastMutation == expectedCompletedMutation.Value
                && ownershipAfter.MutationCompleted
            : ownershipAfter.Generation == job.Generation
                && ownershipAfter.ContentRevision == job.ContentRevision;
        if (!ownershipMatches)
        {
            failureKind = AutomationCookerReacquireFailureKind.Invalidated;
            var expected = expectedCompletedMutation.HasValue
                ? $"generation={job.Generation}; mutation={expectedCompletedMutation}; "
                    + $"completed=true; contentRevision>{minimumContentRevision}"
                : $"generation={job.Generation}; contentRevision={job.ContentRevision}";
            diagnostic = $"ownership-invalidated; expected={expected}; "
                + $"actual={ownershipAfter.Generation}/{ownershipAfter.ContentRevision}; "
                + $"mutation={ownershipAfter.LastMutation}; completed={ownershipAfter.MutationCompleted}; "
                + $"{ownershipAfterDiagnostic}";
            return false;
        }

        if (yuumaTopologyLease != null
            && !YuumaCookerTopologyObserver.TryValidateFreshLease(
                yuumaTopologyLease,
                out var topologyValidationDiagnostic))
        {
            failureKind = AutomationCookerReacquireFailureKind.TransientUnavailable;
            diagnostic = $"yuuma-topology-lease-invalidated; {topologyValidationDiagnostic}";
            return false;
        }

        binding = new RuntimeAutomationCookerBinding(
            entry.Controller,
            state,
            ownershipAfter,
            progress);
        failureKind = AutomationCookerReacquireFailureKind.None;
        diagnostic = $"fresh-binding-ok; reservation={job.CookerReservation}; "
            + $"ownership={ownershipAfter.Generation}/{ownershipAfter.ContentRevision}; "
            + $"{stateStatus}; {entriesStatus}; {lockedStatus}";
        return true;
    }

    private static (bool Remove, string Message, string Code) HandleAutomationCookerReacquireFailure(
        AutomationCookingJob job,
        DateTime observedAtUtc,
        AutomationCookerReacquireFailureKind failureKind,
        string diagnostic)
    {
        var failureCode = failureKind == AutomationCookerReacquireFailureKind.Invalidated
            ? "cooking-cooker-invalidated"
            : "cooking-cooker-rebind-unavailable";
        var changed = !string.Equals(job.CookerBindingFailureCode, failureCode, StringComparison.Ordinal)
            || !string.Equals(job.CookerBindingDiagnostic, diagnostic, StringComparison.Ordinal);
        job.CookerBindingFailureCode = failureCode;
        job.CookerBindingDiagnostic = diagnostic;
        job.DeliveryTimeoutClock.Observe(observedAtUtc, eligible: false);
        job.Tracker.Suspend(observedAtUtc);

        if (failureKind != AutomationCookerReacquireFailureKind.Invalidated)
        {
            return (
                false,
                changed
                    ? $"{job.RecipeName} 的物理厨具快照暂不可完整复核，本轮不会读取成品、送达、入箱或复位厨具：{diagnostic}"
                    : "",
                OrderPreparationStepCodes.CookingPending);
        }

        var message = $"{job.RecipeName} 的原厨具已被挑战锁定、移除、替换或进入其他锅次；"
            + "旧自动料理任务已退出且不会访问旧厨具对象，将由当前物理厨具快照重新规划。"
            + diagnostic;
        RecordAutomationRuntimeEvent(
            OrderPreparationStepCodes.CookingOwnershipLost,
            job,
            message,
            outcome: "interrupted",
            reasonCode: failureCode,
            terminal: true);
        return (true, message, OrderPreparationStepCodes.CookingOwnershipLost);
    }

    /// <summary>
    /// 读取一个自动料理 job 的本锅成品并按场景策略处理。
    /// </summary>
    /// <returns>
    /// <c>Remove</c> 表示该 job 是否应从集合删除；<c>Message</c> 是需要展示或记录的处理结果。
    /// </returns>
    /// <remarks>
    /// 游戏完成料理后，CookController 的阶段和 Result 字段并不总是在同一帧稳定，因此这里同时看阶段、成品对象和等待时间。
    /// </remarks>
    private static (bool Remove, string Message, string Code) TryProcessAutomationCookingJob(
        AutomationCookingJob job,
        bool timeoutEligible = true)
    {
        var nowUtc = DateTime.UtcNow;
        // 终态是纯托管证据；先于暂停、控制权和厨具对象读取，且不改动现场料理。
        if (AutomationCookingTerminalReceiptPolicy.TryFindOrderTerminatedBeforeDelivery(
                job.FoodDeliveryCommitted, job.Target.OrderBinding, out var terminalReceipt))
            return RetireCookingJobForOrderTerminatedBeforeDelivery(job, terminalReceipt, nowUtc);
        if (!timeoutEligible)
        {
            job.DeliveryTimeoutClock.Observe(nowUtc, eligible: false);
            job.FoodDeliveryEvaluationCloseoutTracker?.Suspend(nowUtc);
            job.ManualHandoffMissingOrderClock.Observe(nowUtc, eligible: false);
            job.ManualHandoffReadFailureClock.Observe(nowUtc, eligible: false);
            job.Tracker.Suspend(nowUtc);
            return (false, "", OrderPreparationStepCodes.CookingPending);
        }

        if (job.ManualHandoffObserved)
        {
            if (TryGetUnresolvedAutomationSafetyBarrier(job.Target, out var manualHandoffBarrier))
            {
                job.ManualHandoffMissingOrderClock.Observe(nowUtc, eligible: false);
                job.ManualHandoffReadFailureClock.Observe(nowUtc, eligible: false);
                job.Tracker.Suspend(nowUtc);
                return (
                    false,
                    $"同一订单存在未确认安全事件 #{manualHandoffBarrier!.Sequence}，手动交接回执已暂停。",
                    OrderPreparationStepCodes.CookingPending);
            }

            return TryProcessManualHandoffReceipt(job, nowUtc);
        }

        if (job.FoodDeliveryCommitted
            && (job.FoodDeliveryCleanupCompleted || job.FoodDeliveryCleanupTerminal))
        {
            return TryCompleteCommittedFoodDeliveryTransaction(job);
        }

        var controlStage = GetPendingCookingJobControlStage(job);
        var controlDecision = ObserveAutomationCookingJobControl(job, controlStage, nowUtc);
        var controlChanged = ApplyAutomationCookingJobControlDecision(
            job,
            controlStage,
            controlDecision,
            nowUtc);
        var sideEffectTimeoutEligible = timeoutEligible && controlDecision.Allowed;

        if (!TryReacquireAutomationCooker(
                job,
                out var cookerBinding,
                out var reacquireFailure,
                out var reacquireDiagnostic))
        {
            return HandleAutomationCookerReacquireFailure(
                job,
                nowUtc,
                reacquireFailure,
                reacquireDiagnostic);
        }

        job.CookerBindingFailureCode = "";
        job.CookerBindingDiagnostic = reacquireDiagnostic;
        var contentState = new RuntimeCookerContentState
        {
            Phase = cookerBinding.State.Phase,
            Result = cookerBinding.State.Result,
            ChosenRecipe = cookerBinding.State.ChosenRecipe,
        };
        var contentDiagnostic = reacquireDiagnostic;
        var phase = contentState.Phase;
        var progress = cookerBinding.Progress;
        var ownershipAfter = cookerBinding.Ownership;
        var invalidResultDiagnostic = "";

        job.DeliveryTimeoutClock.Observe(
            nowUtc,
            sideEffectTimeoutEligible && phase == 3);
        if (job.WarmerStoreCommitUncertain)
        {
            return BlockUncertainWarmerStore(job, "保温箱提交状态无法确认，禁止继续处理厨具。");
        }

        if (job.FoodDeliveryCommitUncertain)
        {
            return BlockUncertainFoodDelivery(job, "订单送达提交状态无法确认，禁止继续处理厨具。");
        }

        if (job.WarmerStoreCommitted)
        {
            return timeoutEligible
                ? TryCompleteCommittedWarmerReset(job)
                : (false, "", OrderPreparationStepCodes.CookingPending);
        }

        if (job.FoodDeliveryCommitted)
        {
            return timeoutEligible
                ? TryCompleteCommittedFoodDeliveryTransaction(job)
                : (false, "", OrderPreparationStepCodes.CookingPending);
        }

        if (TryGetUnresolvedAutomationSafetyBarrier(job.Target, out var activeBarrier))
        {
            job.DeliveryTimeoutClock.Observe(nowUtc, eligible: false);
            job.Tracker.Suspend(nowUtc);
            return (
                false,
                $"同一订单存在未确认安全事件 #{activeBarrier!.Sequence}，料理 job 已暂停，不会送达、入箱或复位厨具。",
                OrderPreparationStepCodes.CookingPending);
        }

        object? cookedFood = null;
        var observedGeneration = ownershipAfter.Generation;
        AutomationCookingObservationKind observationKind;
        if (contentState.IsExactReset)
        {
            observationKind = AutomationCookingObservationKind.OwnershipLost;
            invalidResultDiagnostic = $"{contentDiagnostic}; exact native cooker reset observed";
        }
        else if (contentState.ChosenRecipe == null)
        {
            observationKind = AutomationCookingObservationKind.Unreadable;
            invalidResultDiagnostic = $"{contentDiagnostic}; non-idle cooker has no chosen recipe";
        }
        else if (!TryReadNativeObjectPointer(contentState.ChosenRecipe, out var chosenRecipePointer))
        {
            observationKind = AutomationCookingObservationKind.Unreadable;
            invalidResultDiagnostic = $"{contentDiagnostic}; chosen recipe pointer unavailable";
        }
        else if (chosenRecipePointer != job.ChosenRecipePointer)
        {
            observationKind = AutomationCookingObservationKind.OwnershipLost;
            invalidResultDiagnostic = $"{contentDiagnostic}; expectedRecipe=0x{(long)job.ChosenRecipePointer:X}; "
                + $"actualRecipe=0x{(long)chosenRecipePointer:X}";
        }
        else if (contentState.Result == null)
        {
            observationKind = AutomationCookingObservationKind.Missing;
            invalidResultDiagnostic = contentDiagnostic;
        }
        else if (TryAcceptCookControllerFoodResult(
                     contentState.Result,
                     "CookController.get_Result",
                     out cookedFood,
                     out invalidResultDiagnostic))
        {
            observationKind = AutomationCookingObservationKind.Owned;
        }
        else
        {
            observationKind = AutomationCookingObservationKind.Unreadable;
        }

        if (cookedFood != null && TryReadNativeObjectPointer(cookedFood, out var resultPointer))
        {
            job.CurrentResultPointer = resultPointer;
        }

        var transition = job.Tracker.Observe(new AutomationCookingObservation(
            nowUtc,
            observedGeneration,
            observationKind,
            phase,
            progress,
            invalidResultDiagnostic,
            sideEffectTimeoutEligible));

        if (transition.Terminal)
        {
            if (job.ControlSuspended
                && transition.ReasonCode is "cooking-controller-reused" or "cooking-ownership-lost")
            {
                return EnterManualHandoff(job, nowUtc);
            }

            var (code, message) = transition.ReasonCode switch
            {
                "cooking-controller-reused" => (
                    OrderPreparationStepCodes.CookingControllerReused,
                    $"{job.RecipeName} 自动料理任务检测到同一厨具已开始新一锅，旧任务已退出且不会操作新成品。"),
                "cooking-ownership-lost" => (
                    OrderPreparationStepCodes.CookingOwnershipLost,
                    $"{job.RecipeName} 的厨具成品已离开 Mod 所有的厨具内容或被外部替换；"
                    + "旧任务已释放，并将在订单仍未送达时重新准备。"),
                "cooking-result-missing" => (
                    OrderPreparationStepCodes.CookingResultUnreadable,
                    $"{job.RecipeName} 的厨具成品在非空闲阶段持续缺失，无法确认当前锅次状态；"
                    + "自动料理任务已停止并保留厨具当前状态，请人工确认。"),
                "cooking-progress-stalled" => (
                    OrderPreparationStepCodes.CookingProgressStalled,
                    $"{job.RecipeName} 的制作进度长时间未变化，无法确认锅次是否仍可安全推进；自动料理任务已停止并保留厨具当前状态，请人工确认。"),
                "cooking-progress-regressed" => (
                    OrderPreparationStepCodes.CookingProgressRegressed,
                    $"{job.RecipeName} 的厨具制作进度连续回退，无法确认当前锅次状态；自动料理任务已停止且保留厨具当前状态。"),
                _ => (
                    OrderPreparationStepCodes.CookingResultUnreadable,
                    $"{job.RecipeName} 的厨具成品连续无法安全读取，自动料理任务已停止且保留厨具当前状态：{invalidResultDiagnostic}"),
            };
            RecordAutomationRuntimeEvent(
                code,
                job,
                message,
                outcome: transition.Outcome,
                reasonCode: transition.ReasonCode,
                terminal: true);
            return (true, message, code);
        }

        if (transition.Directive == AutomationCookingJobDirective.DeliverOwnedResult && cookedFood != null)
        {
            if (!controlDecision.Allowed)
            {
                return (
                    false,
                    controlChanged ? controlDecision.Message : "",
                    OrderPreparationStepCodes.CookingPending);
            }

            using var permit = AcquireAutomationCookingJobControlPermit(
                job,
                controlStage,
                DateTime.UtcNow);
            if (!permit.Allowed)
            {
                return (
                    false,
                    permit.Decision.Message,
                    OrderPreparationStepCodes.CookingPending);
            }

            return TryDeliverAutomationCookedFood(job, cookedFood);
        }

        return (false, "", OrderPreparationStepCodes.CookingPending);
    }

    /// <summary>订单在Mod送达前结束时只释放逻辑预约，不送达、不入箱、不退款，也不复位游戏厨具。</summary>
    private static (bool Remove, string Message, string Code)
        RetireCookingJobForOrderTerminatedBeforeDelivery(
            AutomationCookingJob job,
            RuntimeOrderTerminalReceipt terminalReceipt,
            DateTime observedAtUtc)
    {
        var code = OrderPreparationStepCodes.OrderTerminatedBeforeDelivery;
        var message = $"{job.RecipeName} 的目标订单已在 Mod 送达前由游戏结束"
            + $"（结果={terminalReceipt.Disposition}; 来源={terminalReceipt.Source}; 编号={terminalReceipt.Sequence}）；"
            + "旧自动料理任务已结束并释放厨具预约，锅内料理和厨具现场保持原状，"
            + "不会送达、评价、移入保温箱或复位厨具。";
        var leaseReleased = job.ControllerLease.Release(
            AutomationCookingControllerLeaseReleaseReason.OrderTerminatedBeforeDelivery,
            observedAtUtc);
        job.FoodDeliveryEvaluationState = AutomationFoodDeliveryEvaluationState.OrderTerminated;
        job.FoodDeliveryEvaluationMessage = message;
        job.FoodDeliveryEvaluationCode = code;
        if (leaseReleased)
        {
            AppendAutomationLog(
                "controller-lease-release",
                job.Target,
                job.FormatLogContext($"reason={code}"));
        }
        RecordAutomationRuntimeEvent(
            code,
            job,
            message,
            outcome: "interrupted",
            reasonCode: code,
            terminal: true);
        return (true, message, code);
    }

    private static (bool Remove, string Message, string Code) EnterManualHandoff(
        AutomationCookingJob job,
        DateTime observedAtUtc)
    {
        job.ManualHandoffObserved = true;
        var leaseReleased = job.ControllerLease.Release(
            AutomationCookingControllerLeaseReleaseReason.ManualHandoff,
            observedAtUtc);
        job.Tracker.EnterManualHandoff(observedAtUtc);
        if (leaseReleased)
        {
            AppendAutomationLog(
                "controller-lease-release",
                job.Target,
                job.FormatLogContext("reason=manual-handoff"));
        }
        return (
            false,
            $"{job.RecipeName} 已进入手动交接；Mod 只保留同订单防重复开锅回执，不会送达、入箱或复位当前厨具。",
            OrderPreparationStepCodes.CookingPending);
    }

    private static (bool Remove, string Message, string Code) TryProcessManualHandoffReceipt(
        AutomationCookingJob job,
        DateTime observedAtUtc)
    {
        try
        {
            var targetChangedMessage = "";
            if (IsYuumaBossTarget(job.Target)
                && !job.ManualHandoffExpired)
            {
                var targetChanged = TryDetectSpecialFoodTargetPolicyChanged(
                    job,
                    out var originalSignature,
                    out var currentSignature,
                    out var originalTags,
                    out var currentTags,
                    out var originalRevision,
                    out var currentRevision,
                    out var targetComparisonAvailable);
                if (targetComparisonAvailable && targetChanged)
                {
                    job.ManualHandoffExpired = true;
                    job.Tracker.MarkManualHandoffExpired(observedAtUtc);
                    targetChangedMessage =
                        $"桌 {job.Target.DeskCode + 1} 的 {job.RecipeName} 已成为过期交接成品："
                        + $"开锅目标 revision={originalRevision} "
                        + $"{FormatSpecialFoodTargetForMessage(originalSignature, originalTags)}，"
                        + $"当前目标 revision={currentRevision} "
                        + $"{FormatSpecialFoodTargetForMessage(currentSignature, currentTags)}。"
                        + "同一订单在该成品处理完前不会重复开锅；请勿将它作为当前目标料理送达。"
                        + "Mod 未操作托盘、厨具或成品。";
                    RecordAutomationRuntimeEvent(
                        OrderPreparationStepCodes.CookingManualHandoffExpired,
                        job,
                        targetChangedMessage,
                        outcome: "waiting",
                        reasonCode: "cooking-manual-handoff-expired",
                        terminal: false);
                }
            }

            var request = BuildOrderRequestFromCookingJob(job);
            var runtimeOrder = IsYuumaBossTarget(job.Target)
                ? FindYuumaRuntimeOrder(job.Target, request)
                : job.Target.Kind == CookingCollectionTargetKind.NormalOrder
                    ? FindRuntimeNormalOrder(request)
                    : FindRuntimeOrder(request, RuntimeOrderLookupPurpose.Completion);
            if (runtimeOrder.Order == null)
            {
                job.ManualHandoffReadFailureCount = 0;
                job.ManualHandoffReadFailureClock.Reset(observedAtUtc, eligible: false);
                job.ManualHandoffMissingOrderCount++;
                job.ManualHandoffMissingOrderClock.Observe(observedAtUtc, eligible: true);
                if (job.ManualHandoffMissingOrderCount < MissingTargetRetireAttempts
                    || job.ManualHandoffMissingOrderClock.Elapsed < MissingTargetRetireDelay)
                {
                    return (false, targetChangedMessage, OrderPreparationStepCodes.CookingPending);
                }

                var missingMessage = $"{job.RecipeName} 的手动交接目标订单已连续不可见，防重复开锅回执已释放；Mod 未操作厨具或成品。";
                RecordAutomationRuntimeEvent(
                    OrderPreparationStepCodes.CookingManualHandoffCompleted,
                    job,
                    missingMessage,
                    outcome: "completed",
                    reasonCode: "cooking-manual-handoff-order-finished",
                    terminal: true);
                return (true, missingMessage, OrderPreparationStepCodes.CookingManualHandoffCompleted);
            }

            job.ManualHandoffMissingOrderCount = 0;
            job.ManualHandoffMissingOrderClock.Reset(observedAtUtc, eligible: true);
            if (!TryReadOrderServedItem(
                    runtimeOrder.Order,
                    RuntimeDeliveryItemKind.Food,
                    out var servedFood,
                    out var servedFoodDiagnostic))
            {
                return HandleManualHandoffReadFailure(job, observedAtUtc, servedFoodDiagnostic);
            }

            job.ManualHandoffReadFailureCount = 0;
            job.ManualHandoffReadFailureClock.Reset(observedAtUtc, eligible: false);
            if (servedFood == null)
            {
                return (false, targetChangedMessage, OrderPreparationStepCodes.CookingPending);
            }

            var servedPointerReadable = TryReadNativeObjectPointer(servedFood, out var servedPointer);
            var exactJobResult = servedPointerReadable
                && job.CurrentResultPointer != 0
                && servedPointer == job.CurrentResultPointer;
            var actualIdentityReadable = TryReadCookControllerFoodResultIdentity(
                servedFood,
                "OrderBase.ServFood",
                out var actualIdentity,
                out _);
            var resolution = exactJobResult
                ? "本 job 的精确成品"
                : servedPointerReadable && actualIdentityReadable
                    ? actualIdentity.FoodId == job.Target.FoodId
                        ? "同料理的其他原生对象"
                        : $"其他料理（id={actualIdentity.FoodId}）"
                    : "来源身份未知的最终料理";
            var deliveredMessage =
                $"桌 {job.Target.DeskCode + 1} 的目标订单已存在最终料理，手动交接槽已释放；"
                + $"完成来源：{resolution}；expectedResult=0x{(long)job.CurrentResultPointer:X}; "
                + $"actualResult={(servedPointerReadable ? $"0x{(long)servedPointer:X}" : "unavailable")}。"
                + "Mod 未送达、评价、操作托盘、入箱或复位厨具。";
            var completionCode = exactJobResult
                ? OrderPreparationStepCodes.CookingManualHandoffCompleted
                : OrderPreparationStepCodes.CookingManualHandoffResolved;
            var completionReason = exactJobResult
                ? "cooking-manual-handoff-delivered-exact"
                : servedPointerReadable && actualIdentityReadable
                    ? actualIdentity.FoodId == job.Target.FoodId
                        ? "cooking-manual-handoff-equivalent-food"
                        : "cooking-manual-handoff-different-food"
                    : "cooking-manual-handoff-food-identity-unavailable";
            RecordAutomationRuntimeEvent(
                completionCode,
                job,
                deliveredMessage,
                outcome: "completed",
                reasonCode: completionReason,
                terminal: true);
            return (true, deliveredMessage, completionCode);
        }
        catch (Exception ex)
        {
            return HandleManualHandoffReadFailure(job, observedAtUtc, ex.GetBaseException().Message);
        }
    }

    private static (bool Remove, string Message, string Code) HandleManualHandoffReadFailure(
        AutomationCookingJob job,
        DateTime observedAtUtc,
        string diagnostic)
    {
        job.ManualHandoffReadFailureCount++;
        job.ManualHandoffReadFailureClock.Observe(observedAtUtc, eligible: true);
        if (job.ManualHandoffReadFailureCount < ManualHandoffReadFailureLimit
            || job.ManualHandoffReadFailureClock.Elapsed < ManualHandoffReadFailureGrace)
        {
            return (false, "", OrderPreparationStepCodes.CookingPending);
        }

        var message = $"{job.RecipeName} 已进入手动交接，但连续无法确认目标订单料理状态；为避免重复扣料开锅，已停止该制作任务并等待人工确认，请检查游戏现场：{diagnostic}";
        RecordAutomationRuntimeEvent(
            OrderPreparationStepCodes.CookingManualHandoffUnreadable,
            job,
            message,
            outcome: "blocked",
            reasonCode: "cooking-manual-handoff-unreadable",
            terminal: true);
        return (true, message, OrderPreparationStepCodes.CookingManualHandoffUnreadable);
    }

    private static object? ReadCookControllerResult(object cookController, out string invalidResultDiagnostic)
    {
        invalidResultDiagnostic = "";
        if (!TryReadExactMemberValue(
                cookController,
                out var rawResult,
                out var readDiagnostic,
                "Result",
                "<Result>k__BackingField"))
        {
            invalidResultDiagnostic = $"Result 读取失败：{readDiagnostic}";
            return null;
        }

        if (TryAcceptCookControllerFoodResult(
                rawResult,
                "Result",
                out var cookedFood,
                out invalidResultDiagnostic))
        {
            return cookedFood;
        }

        return null;
    }

    private static bool TryAcceptCookControllerFoodResult(
        object? value,
        string source,
        out object? cookedFood,
        out string invalidResultDiagnostic)
    {
        cookedFood = null;
        invalidResultDiagnostic = "";
        if (value == null) return false;

        if (TryReadCookControllerFoodResultIdentity(
                value,
                source,
                out _,
                out invalidResultDiagnostic))
        {
            cookedFood = value;
            return true;
        }

        invalidResultDiagnostic =
            $"{invalidResultDiagnostic}; object={SpecialBusinessDiagnostics.DescribeObject(value)}; managedType={value.GetType().FullName}";
        return false;
    }

    private static bool TryReadCookControllerFoodResultIdentity(
        object value,
        string source,
        out CookControllerFoodResultIdentity identity,
        out string diagnostic)
    {
        identity = default;
        diagnostic = "";
        var managedTypeName = value.GetType().FullName;
        if (!string.Equals(
                managedTypeName,
                CookControllerFoodResultIdentity.ExactManagedTypeName,
                StringComparison.Ordinal))
        {
            diagnostic =
                $"{source} 类型无效：expected={CookControllerFoodResultIdentity.ExactManagedTypeName}; actual={managedTypeName ?? "null"}";
            return false;
        }

        if (!TryReadExactMemberValue(
                value,
                out var rawType,
                out var typeDiagnostic,
                "Type"))
        {
            diagnostic = $"{source}.Type 读取失败：{typeDiagnostic}";
            return false;
        }

        if (!TryReadIntValue(rawType, out var sellableType))
        {
            diagnostic = $"{source}.Type 值无效：managedType={rawType?.GetType().FullName ?? "null"}";
            return false;
        }

        if (!TryReadExactMemberValue(
                value,
                out var rawId,
                out var idDiagnostic,
                "Id"))
        {
            diagnostic = $"{source}.Id 读取失败：{idDiagnostic}";
            return false;
        }

        if (!TryReadIntValue(rawId, out var foodId))
        {
            diagnostic = $"{source}.Id 值无效：managedType={rawId?.GetType().FullName ?? "null"}";
            return false;
        }

        if (!CookControllerFoodResultIdentityPolicy.TryCreate(
                managedTypeName,
                sellableType,
                foodId,
                out identity,
                out var identityDiagnostic))
        {
            diagnostic = $"{source} 身份无效：{identityDiagnostic}";
            return false;
        }

        return true;
    }

    private static object? ReadCookControllerChosenRecipe(object cookController)
    {
        try
        {
            return TryInvokeInstanceValue(cookController, "get_ChosenRecipe")
                ?? ReadMember(cookController, "ChosenRecipe");
        }
        catch
        {
            return null;
        }
    }

    private static bool TryRememberObject(object value, HashSet<nint> seen)
    {
        try
        {
            return seen.Add(ReadObjectPointer(value));
        }
        catch
        {
            return seen.Add(new IntPtr(RuntimeHelpers.GetHashCode(value)));
        }
    }

    private static int GetBeverageQuantity(int beverageId)
    {
        var value = InvokeStatic(RuntimeStorageTypeName, "GetBeverageCountById", new object?[] { beverageId });
        return ToInt(value);
    }

    /// <summary>
    /// 调用运行时库存扣减方法。
    /// </summary>
    /// <remarks>
    /// 当前游戏签名固定为 (int, bool)，第二个参数显式传 false。
    /// </remarks>
    private static void InvokeRuntimeStorageOut(string methodName, int itemId)
    {
        var type = FindType(RuntimeStorageTypeName)
            ?? throw new InvalidOperationException("RunTimeStorage type is not loaded.");
        // 多个基础材料、加料及酒水共用有界声明缓存，仍按旧顺序选择首个精确签名。
        // 不复用宽松 IConvertible 匹配；真实扣除仍在当前安全检查之后调用一次，异常不重试。
        var method = InvocationMetadata.FindExactMethod(
            type, methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
            StorageOutParameterTypes)
            ?? throw new MissingMethodException(RuntimeStorageTypeName, methodName);
        method.Invoke(null, new object?[] { itemId, false });
    }

    private static object? CreateFoodFromRecipe(object recipe)
    {
        var foodId = ToInt(ReadMember(recipe, "foodID"));
        if (foodId < 0) return null;
        return InvokeStatic(DataBaseCoreTypeName, "AsNewFood", new object?[] { foodId });
    }

    /// <summary>
    /// 创建能体现额外加料结果的料理对象。
    /// </summary>
    /// <remarks>
    /// 推荐算法可能为满足 Tag 选择额外食材，必须通过游戏的 MatchedCookCombo 生成最终成品，
    /// 否则 UI 推荐与游戏实际料理效果会不一致。
    /// </remarks>
    private static object? CreateCookResult(object recipe, IReadOnlyList<int> extraIngredientIds, object cooker)
    {
        var combo = CreateMatchedCookCombo(recipe, extraIngredientIds);
        return combo == null ? null : InvokeInstance(combo, "GetResult", new[] { cooker });
    }

    private static object? CreateMatchedCookCombo(object recipe, IReadOnlyList<int> extraIngredientIds)
    {
        var type = FindType(MatchedCookComboTypeName);
        if (type == null) return null;

        // 仅缓存构造声明及参数类型。配方 wrapper、额外材料数组和生成的 combo 都属于本次动作，
        // 每次仍按原构造器顺序、原数组候选顺序进行实时匹配，不能把上次命中绑定到新配方。
        var constructor = InvocationMetadata.FindConstructor(
            type, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            parameters =>
            {
                if (parameters.Length != 2 || !parameters[0].ParameterType.IsInstanceOfType(recipe)) return null;
                // 已核实的游戏签名为 (Recipe, int[])，interop 用 Il2CppStructArray<int> 表示。
                // 当前构造器已通过实际配方类型复核，精确数组一次创建即满足参数；仅未知兼容
                // 声明继续原候选顺序与逐参检查。由外层遍历维持构造器之间的原优先级。
                var modifiersType = parameters[1].ParameterType;
                if (modifiersType == typeof(Il2CppStructArray<int>))
                    return new object?[] { recipe, BuildIl2CppIntArray(extraIngredientIds) };
                if (modifiersType == typeof(int[]))
                    return new object?[] { recipe, extraIngredientIds.ToArray() };
                foreach (var modifiers in BuildIntArrayArgumentCandidates(modifiersType, extraIngredientIds))
                {
                    var values = new object?[] { recipe, modifiers };
                    if (CanUseParameters(parameters, values)) return values;
                }
                return null;
            }, out var arguments);
        return constructor?.Invoke(arguments);
    }

    /// <summary>
    /// 从当前厨具系统的精确 AllCookers 集合复核前端已预约的控制器。
    /// </summary>
    private static (
        bool Ok,
        bool Waiting,
        object? CookController,
        RuntimeCookerControllerState? ControllerState,
        string Message) TryGetCookerFromCookSystem(
        int recipeCookerType,
        RuntimeCookerReservation reservation)
    {
        using var resolutionScope = RuntimePerformanceDiagnostics.MeasureStage("action.cook.resolveCooker");
        if (recipeCookerType <= 0)
        {
            return (false, false, null, null, $"配方厨具类型无效：{recipeCookerType}。");
        }

        var cookSystem = RuntimeCookerReflection.GetCookSystemManager();
        if (cookSystem == null)
        {
            return (false, true, null, null, "当前厨具管理器暂不可用，自动化将等待经营厨具完成初始化。");
        }

        if (!RuntimeCookerReflection.TryReadLockedCookerPositions(
                out var lockedPositions,
                out var lockedStatus))
        {
            return (false, true, null, null,
                $"挑战锁定厨具来源暂时无法读取，自动化将等待状态恢复，不计入失败重试"
                + $"（{lockedStatus}）。");
        }

        if (!RuntimeCookerReflection.TryReadCookerControllerEntriesFromCookSystem(
                cookSystem,
                lockedPositions,
                out var controllerEntries,
                out var controllerStatus))
        {
            return (false, true, null, null,
                $"经营厨具来源暂时无法读取，自动化将等待状态恢复，不计入失败重试"
                + $"（{controllerStatus}；{lockedStatus}）。");
        }

        if (!reservation.TryMatch(
                controllerEntries,
                out var controllerEntry,
                out var reservationError))
        {
            return (false, true, null, null,
                $"预约的厨具控制器已发生身份或位置漂移，自动化不会改选其他厨具，将等待最新快照重新调度"
                + $"（{reservationError}；{controllerStatus}；{lockedStatus}）。");
        }

        if (lockedPositions.Contains(reservation.GridPosition))
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + $"在位置 {reservation.GridPosition} 已被挑战机制锁定，"
                + "自动化不会读取该控制器，将等待最新快照重新调度"
                + $"（{controllerStatus}；{lockedStatus}）。");
        }

        var cookController = controllerEntry.Controller;
        if (!RuntimeCookerReflection.TryReadCookerControllerState(
                cookController,
                out var controllerState,
                out var stateStatus))
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + "状态无法完整读取，自动化将等待最新快照重新调度"
                + $"（{stateStatus}；{controllerStatus}；{lockedStatus}）。");
        }

        var challengeGate = reservation.EvaluateChallengeGate(
            lockedPositions,
            controllerState.CouldOpen);
        if (challengeGate == RuntimeCookerChallengeGateState.Inconsistent)
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + $"在位置 {reservation.GridPosition} 的 LockedCookers 与 CouldCookerOpen 结果互相矛盾，"
                + "自动化将等待同一轮完整状态恢复"
                + $"（{stateStatus}；{controllerStatus}；{lockedStatus}）。");
        }

        if (controllerState.IsEmptyDesk)
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + $"在位置 {reservation.GridPosition} 已变为空厨具位，"
                + "自动化不会改选其他厨具，将等待最新快照重新调度"
                + $"（{stateStatus}；{controllerStatus}；{lockedStatus}）。");
        }

        // 初选与扣料前的二次重读都经过此处。先排除空格与锁位，避免解引用已撤走的厨具。
        if (reservation.ExpectedCookerId is int expected &&
            (ReadMember(controllerState.Cooker, "Id") is not int actual || actual != expected))
            return (false, true, null, null, "预约厨具的实物型号已变化，等待重新调度。");
        var cookerTypeName = RuntimeCookerReflection.ResolveCookerTypeName(recipeCookerType);
        if (!controllerState.TypeIds.Contains(recipeCookerType))
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + "已不再支持配方厨具类型 "
                + $"{cookerTypeName}（{recipeCookerType}），自动化不会改选其他厨具，将等待最新快照重新调度"
                + $"（{stateStatus}；{controllerStatus}；{lockedStatus}）。");
        }

        if (IsCookControllerReserved(cookController, out var reservationDiagnostic))
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + "已被另一个 Mod 自动料理任务预约，"
                + "自动化不会改选其他厨具，将等待最新快照重新调度"
                + $"（{reservationDiagnostic}）。");
        }

        var startAvailability = RuntimeCookerStartAvailabilityService.Classify(
            cookController,
            controllerState,
            out var startAvailabilityDiagnostic);
        if (startAvailability == AutomationCookerStartAvailability.Unavailable)
        {
            return (false, true, null, null,
                $"预约的厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
                + "已不再可用于自动开锅，"
                + "自动化不会改选其他厨具，将等待最新快照重新调度"
                + $"（{stateStatus}；{startAvailabilityDiagnostic}；{controllerStatus}；{lockedStatus}）。");
        }

        return (true, false, cookController, controllerState,
            $"已复核预约厨具控制器 #{reservation.ControllerIndex}/{reservation.ControllerIdentity} "
            + $"@{reservation.GridPosition}，支持 {cookerTypeName}（{recipeCookerType}），"
            + $"startAvailability={startAvailability}"
            + $"（{stateStatus}；{controllerStatus}；{lockedStatus}）。");
    }

    private static bool TryRevalidateCookerBeforeStart(
        RuntimeCookerReservation reservation,
        object cookController,
        object selectedCooker,
        int recipeCookerType,
        out bool waiting,
        out string message)
    {
        waiting = false;
        if (recipeCookerType <= 0)
        {
            message = $"配方厨具类型无效：{recipeCookerType}。";
            return false;
        }

        var current = TryGetCookerFromCookSystem(
            recipeCookerType,
            reservation);
        waiting = current.Waiting;
        if (!current.Ok
            || current.CookController == null
            || current.ControllerState == null)
        {
            message = current.Message;
            return false;
        }

        if (!IsSameObject(cookController, current.CookController))
        {
            waiting = true;
            message = "精确预约的厨具控制器原生对象已发生变化，自动化不会改选其他厨具。";
            return false;
        }

        if (!IsSameObject(selectedCooker, current.ControllerState.Cooker))
        {
            waiting = true;
            message = "精确预约的厨具控制器已经换绑到其他厨具，自动化不会改选其他厨具。";
            return false;
        }

        message = current.Message;
        return true;
    }

    private static bool IsCookControllerReserved(
        object cookController,
        out string diagnostic)
    {
        if (!TryReadNativeObjectPointer(cookController, out var controllerPointer))
        {
            diagnostic = "controller native identity unreadable; fail-closed";
            return true;
        }

        lock (AutomationCookingJobLock)
        {
            var owner = AutomationCookingJobs.FirstOrDefault(job =>
                job.HoldsControllerReservation
                && job.ControllerPointer == controllerPointer);
            if (owner == null)
            {
                diagnostic = "no active Mod controller lease";
                return false;
            }

            diagnostic = $"ownerJob={owner.JobId}; traceId={owner.Target.TraceId}; "
                + $"desk={owner.Target.DeskCode}; transactionStage={owner.TransactionStage}; lease=held";
            return true;
        }
    }

    private static string DescribeCookController(object cookController)
    {
        try
        {
            var cooker = TryInvokeInstanceValue(cookController, "get_Cooker");
            var cookerId = cooker == null ? -1 : ToInt(ReadMember(cooker, "id") ?? ReadMember(cooker, "Id"), -1);
            var pointer = (long)ReadObjectPointer(cookController);
            return cookerId >= 0 ? $"#{cookerId}@0x{pointer:X}" : $"0x{pointer:X}";
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>
    /// 读取配方基础材料列表。
    /// </summary>
    /// <remarks>
    /// 重复材料必须按原始数组保留，因为游戏材料上限和库存扣减都按槽位计算。
    /// </remarks>
    private static int[] ReadRecipeIngredientIds(object recipe)
    {
        var ingredients = ReadMember(recipe, "ingredients");
        return ReadIntEnumerable(ingredients).ToArray();
    }

    /// <summary>
    /// 检查库存是否足以扣除基础材料和额外加料。
    /// </summary>
    /// <remarks>
    /// 相同材料会先聚合数量再比较库存，避免重复材料配方被误判为只需一份材料。
    /// </remarks>
    private static bool HasEnoughIngredients(int[] ingredientIds, int baseSlots, CookingPayment payment, out int missingIngredientId)
    {
        // 原生料理上限为五槽。直接在本单的短数组中统计同种材料，首次遇到时读取一次
        // 当场库存。-1 表示无限供应，其他负库存视为无法确认。
        // 原生已解锁的当日菜单配方可在免费状态直接导入，cookCount 为零也能带入基础料。
        // 手选食材区的数据源为 InStorageOnly。菜单外未确认固定配方时，按可手选的事实核对。
        var firstSlot = payment.Free && payment.OnMenu ? baseSlots : 0;
        for (var i = firstSlot; i < ingredientIds.Length; i++)
        {
            var ingredientId = ingredientIds[i];
            if (Array.IndexOf(ingredientIds, ingredientId, firstSlot, i - firstSlot) >= 0) continue;
            var count = 1;
            for (var j = i + 1; j < ingredientIds.Length; j++)
                if (ingredientIds[j] == ingredientId) count++;
            var current = GetIngredientQuantity(ingredientId);
            // 免费制作可重用已持有的食材；即使免耗也不把未解锁/无库存的加料虚构成拥有。
            if (current < -1 || current >= 0 && current < (payment.Free ? 1 : count * payment.IngredientMultiplier))
            {
                missingIngredientId = ingredientId;
                return false;
            }
        }

        missingIngredientId = -1;
        return true;
    }

    private static int GetIngredientQuantity(int ingredientId)
    {
        var value = InvokeStatic(RuntimeStorageTypeName, "GetIngredientCountById", new object?[] { ingredientId });
        // 原生签名返回 int。未知值使用 -2，准入时仍拒绝，费用诊断可以区分未知、零和无限供应。
        return ToInt(value, -2);
    }

    private static IEnumerable<object> BuildIntArrayArgumentCandidates(Type parameterType, IReadOnlyList<int> ids)
    {
        if (parameterType.IsArray && parameterType.GetElementType() == typeof(int))
        {
            yield return ids.ToArray();
            yield break;
        }

        if (parameterType == typeof(Il2CppStructArray<int>) || parameterType.FullName?.Contains("Il2CppStructArray") == true)
        {
            yield return BuildIl2CppIntArray(ids);
            yield break;
        }

        if (typeof(IEnumerable).IsAssignableFrom(parameterType)
            || parameterType.FullName?.Contains("IEnumerable", StringComparison.Ordinal) == true)
        {
            yield return ids.ToArray();
            yield return BuildIl2CppIntArray(ids);
        }
    }

    private static Il2CppStructArray<int> BuildIl2CppIntArray(IReadOnlyList<int> ids)
    {
        var array = new Il2CppStructArray<int>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            array[i] = ids[i];
        }

        return array;
    }
}
