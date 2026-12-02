using System.Reflection;

namespace MystiaStewardCompanion.Save;

internal static partial class RuntimeOrderPreparationService
{
    /// <summary>本次同步开锅的费用和计次依据，只在主线程当前调用中借用 EventManager。</summary>
    private sealed record CookingPayment(object Manager, object FreeType, object QuickType, int FreeCount,
        int QuickCount, bool Free, bool OnMenu, int IngredientMultiplier)
    {
        public bool Quick => QuickCount != 0;
    }

    /// <summary>
    /// 仅聚合日志开启时采样本锅的（至多五个）食材 ID。扣料前、已付足待返还、结算结束都处于同一主线程提交调用；
    /// 三段库存及计次都是读回值。诊断读取失败显示问号，绝不改变原生支付、开火或不确定性屏障的判断。
    /// </summary>
    private sealed class CookingPaymentAudit
    {
        private readonly int[] _ids;
        private readonly int[] _slots;
        private readonly int?[] _before;
        private int?[]? _beforeRefund;
        private (int Percent, int Before, int After, bool Hit)? _draw;

        private CookingPaymentAudit(int[] ingredients)
        {
            _ids = ingredients.Distinct().ToArray();
            _slots = _ids.Select(id => ingredients.Count(slot => slot == id)).ToArray();
            _before = ReadStock();
        }

        public static CookingPaymentAudit? Begin(int[] ingredients)
        {
            try { return AggregateModLogService.Enabled ? new CookingPaymentAudit(ingredients) : null; }
            catch { return null; }
        }

        private int?[] ReadStock()
        {
            var amounts = new int?[_ids.Length];
            for (var i = 0; i < _ids.Length; i++)
            {
                // -1 是游戏的无限库存。取数失败与库存为零须在日志中分开。
                try
                {
                    var count = GetIngredientQuantity(_ids[i]);
                    if (count >= -1) amounts[i] = count;
                }
                catch { /* 保留空值，继续读取本锅其他食材。 */ }
            }
            return amounts;
        }

        public void ObserveDraw(int percent, int before, int after, bool hit)
        {
            _draw = (percent, before, after, hit);
            // 仅命中时额外采样一次，留下真实付过材料的证据，避免净库存相同被误判成确定免耗。
            if (hit)
            {
                try { _beforeRefund = ReadStock(); }
                catch { /* 诊断分配或读取失败时仍应正常进行原生返还。 */ }
            }
        }

        private static int? ReadCount(CookingPayment payment, object buff)
        {
            try { return InvokeInstance(payment.Manager, "TryGetCountedBuffValue", new[] { buff }) as int?; }
            catch { return null; }
        }

        private static string Number(int? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?";

        /// <summary>
        /// 一笔费用对应一条日志，以订单追踪号、配方、格位和控制器与后续 start-ok 关联。
        /// settled 表示费用步骤已返回，开火是否成功必须另看锅次；uncertain 只列已观察到的数据。
        /// </summary>
        public void Finish(ref CookingStartFrame frame, CookingPayment payment, bool settled)
        {
            try
            {
                var after = ReadStock();
                var freeAfter = ReadCount(payment, payment.FreeType);
                var quickAfter = ReadCount(payment, payment.QuickType);
                var stock = new string[_ids.Length];
                for (var i = 0; i < _ids.Length; i++)
                {
                    var middle = _draw is { Hit: true } ? $">{Number(_beforeRefund?[i])}" : "";
                    stock[i] = $"{_ids[i]}*{_slots[i]}:{Number(_before[i])}{middle}>{Number(after[i])}";
                }
                var draw = payment.Free ? "skipped-free" : "?";
                if (_draw is { } d) draw = $"{d.Percent}%/{d.Before}>{d.After}/{d.Hit}";
                var mode = payment.Free ? "free" : "paid";
                if (settled && _draw is { Hit: true }) mode = "paid-refunded";
                AppendAutomationLog("cooking-payment", frame.CollectionTarget,
                    $"settlement={(settled ? "settled" : "uncertain")}; recipe={frame.RecipeId}; slot={frame.CookerControllerIndex}; "
                    + $"controller={frame.CookerControllerIdentity}; mode={mode}; multiplier={payment.IngredientMultiplier}; "
                    + $"stock=[{string.Join(",", stock)}]; freeCount={payment.FreeCount}>{Number(freeAfter)}; "
                    + $"quickCount={payment.QuickCount}>{Number(quickAfter)}; prd={draw}");
            }
            catch { /* 包括日志写入失败在内，诊断不得参与游戏的事务成败或重试。 */ }
        }
    }

    /// <summary>
    /// 复核原生面板对真实配方和初始成品的限制，读取计次但不消费。概率返还只有在实际
    /// 支付后才可能发生，不能据此预先放宽材料门槛。快煮与免费为独立状态，可同时成立。
    /// </summary>
    private static bool TryPrepareCookingPayment(int recipeId, object recipe, object food, int[] ingredients,
        string expectedSignature, out CookingPayment? payment, out string diagnostic)
    {
        payment = null;
        if (!RuntimeNightCookingRuleReader.IsRecipeAllowedNow(recipeId, ingredients, out var onMenu, out diagnostic, expectedSignature))
            return false;
        try
        {
            var manager = GetExactSingletonInstance(EventManagerTypeName)
                ?? throw new InvalidOperationException("夜间事件管理器不可用。");
            if (InvokeInstance(manager, "CheckThisOutputCanBeMade", new[] { recipe, food }) is not true)
            {
                diagnostic = "当前游戏规则禁止制作这份成品，尚未扣料。";
                return false;
            }
            var enumType = FindType(EventManagerTypeName + "+BuffType")
                ?? throw new InvalidOperationException("未取得游戏 BUFF 类型。");
            var freeType = Enum.Parse(enumType, "FreeCook");
            var quickType = Enum.Parse(enumType, "QuickCook");
            if (Convert.ToInt32(freeType) != 5 || Convert.ToInt32(quickType) != 18
                || InvokeInstance(manager, "TryGetCountedBuffValue", new[] { freeType }) is not int freeCount
                || InvokeInstance(manager, "TryGetCountedBuffValue", new[] { quickType }) is not int quickCount
                || InvokeInstance(manager, "get_IsFreeCook", Array.Empty<object?>()) is not bool free
                || InvokeInstance(manager, "get_ExtraCostIngredients", Array.Empty<object?>()) is not int multiplier
                || multiplier < 1 || multiplier > int.MaxValue / MaxFoodIngredientCount || (freeCount != 0 && !free))
                throw new InvalidOperationException("原生费用或剩余次数无法可靠识别。");
            payment = new CookingPayment(manager, freeType, quickType, freeCount, quickCount, free, onMenu, multiplier);
            diagnostic = "";
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"无法确认游戏制作许可与费用，尚未扣料：{ex.GetBaseException().Message}";
            return false;
        }
    }

    /// <summary>
    /// 与选择面板的导入、加料及提交顺序一致。先支付基础配方的各轮材料，再支付每个加料槽；
    /// 免费分支不扣材料，但有限免费次数要递减。概率返还是已支付材料的原生返还，且排除任务材料。
    /// 返回值直接传给 SetCook，避免已免耗/已返还的锅再领取厨具完工返料。异常交由外层锁存。
    /// </summary>
    private static bool CommitCookingPayment(CookingPayment payment, int[] ingredients, int baseIngredientIdsCount, CookingPaymentAudit? audit)
    {
        var couldReturn = !payment.Free;
        if (payment.Free)
        {
            if (payment.FreeCount > 0) DeductCookingCharge(payment.Manager, payment.FreeType, payment.FreeCount);
        }
        else
        {
            // 与面板 IngredientOutRange 的批次及槽位顺序相同，批内的无限供应判断和
            // ObjectOut/库存回调由游戏执行。加料按玩家逐个选择槽位的顺序分别支付。
            if (baseIngredientIdsCount > 0)
                ApplyCookingIngredientRange("IngredientOutRange", ingredients[..baseIngredientIdsCount], payment.IngredientMultiplier);
            for (var slot = baseIngredientIdsCount; slot < ingredients.Length; slot++)
                ApplyCookingIngredientRange("IngredientOutRange", new[] { ingredients[slot] }, payment.IngredientMultiplier);
            RecordPaidCookingIngredients(ingredients);
            // 0% 时 Lookup 不改 tries，但 Get/Record 仍会初始化或写回记录，必须遵循实际提交次序。
            if (RollNativeCookingRefund(payment, audit))
            {
                couldReturn = false;
                var refundable = ingredients.Where(id => !IsMissionCookingIngredient(id)).ToArray();
                ApplyCookingIngredientRange("IngredientInRange", refundable, payment.IngredientMultiplier);
            }
        }
        if (payment.QuickCount > 0) DeductCookingCharge(payment.Manager, payment.QuickType, payment.QuickCount);
        return couldReturn;
    }

    /// <summary>沿用游戏实际经营统计，只记录原料理槽位各一份，不按支付倍率放大统计。</summary>
    private static void RecordPaidCookingIngredients(int[] slots)
    {
        var tracker = GetExactSingletonInstance(StatusTrackerTypeName)
            ?? throw new InvalidOperationException("料理消耗统计入口不可用。");
        var realSlots = BuildIl2CppIntArray(slots).Cast<Il2CppSystem.Collections.Generic.IEnumerable<int>>();
        InvokeInstance(tracker, "AddBussinessIngredientConsumes", new object?[] { realSlots });
    }

    /// <summary>游戏的概率返料会排除任务食材，需要区分查不到分类和已确认普通食材。</summary>
    private static bool IsMissionCookingIngredient(int id) =>
        InvokeStatic("GameData.Core.Collections.DaySceneUtility.DataBaseDay", "IsMissionIngredient", new object?[] { id })
            is bool mission ? mission : throw new InvalidOperationException("无法识别任务材料。");

    /// <summary>同原生 Repeat(slots, multiplier).SelectMany 展开，通过一次 Range 入口交给游戏逐项结算。</summary>
    private static void ApplyCookingIngredientRange(string methodName, int[] slots, int multiplier)
    {
        var ids = new int[checked(slots.Length * multiplier)];
        for (var i = 0; i < ids.Length; i += slots.Length) slots.CopyTo(ids, i);
        InvokeNativeCookingIngredientRange(methodName, ids);
    }

    /// <summary>固定绑定 IL2CPP 整数序列和 suppressCallbacks=false；外层任何异常均进入单次事务屏障。</summary>
    private static void InvokeNativeCookingIngredientRange(string methodName, int[] ids)
    {
        var values = BuildIl2CppIntArray(ids).Cast<Il2CppSystem.Collections.Generic.IEnumerable<int>>();
        var storage = FindType(RuntimeStorageTypeName) ?? throw new InvalidOperationException("库存类型不可用。");
        var method = InvocationMetadata.FindExactMethod(storage, methodName, BindingFlags.Public | BindingFlags.Static,
            new[] { typeof(Il2CppSystem.Collections.Generic.IEnumerable<int>), typeof(bool) })
            ?? throw new MissingMethodException(RuntimeStorageTypeName, methodName);
        method.Invoke(null, new object?[] { values, false });
    }

    /// <summary>同一帧内的扣料/扣次回调也可能改变另一效果，复读层数后只调用一次扣次入口。</summary>
    private static void DeductCookingCharge(object manager, object type, int expected)
    {
        if (InvokeInstance(manager, "TryGetCountedBuffValue", new[] { type }) is not int current || current != expected)
            throw new InvalidOperationException("当前开锅事务中 BUFF 次数发生变化，停止后续提交。");
        InvokeInstance(manager, "TryDeductCountedBuffValue", new object?[] { type, true });
        // 此原生方法返回 void。最后一次扣除会删除键，TryGetCountedBuffValue 对缺键返回 0。
        if (InvokeInstance(manager, "TryGetCountedBuffValue", new[] { type }) is not int after || after != expected - 1)
            throw new InvalidOperationException("原生扣次后的剩余次数与预期不符，停止后续提交。");
    }

    /// <summary>沿用原生面板的 FreeCookSetRate 计数器与 PRD.Lookup(ref tries)，不会在候选评分时抽签。</summary>
    private static bool RollNativeCookingRefund(CookingPayment payment, CookingPaymentAudit? audit)
    {
        const string label = "FreeCookSetRate";
        var prd = GetExactSingletonInstance("DEYU.Utils.PRD") ?? throw new InvalidOperationException("游戏 PRD 未就绪。");
        var lookup = InvocationMetadata.FindExactMethod(prd.GetType(), "Lookup", BindingFlags.Public | BindingFlags.Instance,
            new[] { typeof(int), typeof(int).MakeByRefType() }) ?? throw new MissingMethodException("DEYU.Utils.PRD", "Lookup");
        if (InvokeInstance(payment.Manager, "GetPRDTryTime", new object?[] { label }) is not int tries)
            throw new InvalidOperationException("无法读取原生免费料理概率计数。");
        // 游戏在支付与写统计之后取实时费率；仅在这一份实际订单中推进原生 PRD。
        if (InvokeInstance(payment.Manager, "get_FreeCookRate", Array.Empty<object?>()) is not float rate || !float.IsFinite(rate))
            throw new InvalidOperationException("无法确认本锅原生返还概率。");
        var percent = checked((int)MathF.Round(rate * 100f, MidpointRounding.ToEven));
        object?[] arguments = { percent, tries };
        if (lookup.Invoke(prd, arguments) is not bool refund || arguments[1] is not int next)
            throw new InvalidOperationException("原生返料概率结算结果无法确认。");
        InvokeInstance(payment.Manager, "RecordPRDTryTime", new object?[] { label, next });
        audit?.ObserveDraw(percent, tries, next, refund);
        return refund;
    }

    /// <summary>
    /// 原生快煮参数为 null 配方，SetCook 因此得到 0.01 秒且不会调用普通耗时计算。
    /// 随后的原生倒计时需要 ChosenRecipe.cookerType。仅对本次新锅和同一个实际成品补回精确配方，
    /// 然后严格验证属性读回，不写计时、不伪造完成、不重复开锅或触发额外开锅回调。
    /// </summary>
    private static bool TryBindQuickCookingRecipe(object controller, object food, object recipe,
        RuntimeCookingOwnershipSnapshot owned, out string error)
    {
        try
        {
            if (RuntimeCookingGenerationTracker.TryGetOwnershipSnapshot(controller, out var current, out _)
                && current == owned
                && ToInt(ReadMember(controller, "Phase"), -1) == 1
                && ReadExactMember(controller, "cookTime") is float seconds && seconds == 0.01f
                && TryReadExactMemberValue(controller, out var chosen, out _, "ChosenRecipe") && chosen == null
                && ReadExactMember(controller, "Result") is { } result && IsSameObject(result, food)
                && WriteMember(controller, "ChosenRecipe", recipe)
                && ReadExactMember(controller, "ChosenRecipe") is { } confirmed && IsSameObject(confirmed, recipe))
            {
                error = "";
                return true;
            }
            error = "快煮已提交，但无法确认同一锅次的初态与精确配方，已停止后续自动操作。";
        }
        catch (Exception ex)
        {
            error = $"快煮已提交，但恢复本锅配方身份时发生异常：{ex.GetBaseException().Message}";
        }
        return false;
    }
}
