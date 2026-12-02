using System.Reflection;
using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在 Unity 主线程读取本晚的制作许可、扣料规则和评价开关。只复制托管数值，绝不试做菜品、
/// 触发评价回调、推进概率判定或扣除次数。任一必需事实无法完整读取时撤回整个规则快照。
/// </summary>
internal static class RuntimeNightCookingRuleReader
{
    private const string Manager = "NightScene.EventUtility.EventManager";
    private const string Configure = "GameData.RunTime.NightSceneUtility.IzakayaConfigure";
    private const string Elite = "DayScene.UI.RogueLike.DLC5_RogueLikeEliteChallenge.DLC5_RogueLikeEliteChallenge_";
    private const string Slaanesh = "DayScene.UI.RogueLike.DLC5_RogueLikeCardPersistentSlaanesh+__c__DisplayClass0_0";
    private const string Yorihime = "GameData.Core.Collections.NightSceneUtility.SkillCollection.Spell_Yorihime+__c";
    private const string Mizuchi = "GameData.Profile.DLC5_MizuchiChallengeBossData+__c__DisplayClass66_6";

    internal static NightCookingRules Read() => Read(out _);

    private static NightCookingRules Read(out string diagnostic)
    {
        diagnostic = "";
        if (!RuntimeNightBusinessLifecycle.IsActive) return NightCookingRules.Inactive;
        try
        {
            var manager = Singleton(Manager, "DEYU.Singletons.MonoSingleton`1");
            var menuOwner = Singleton(Configure, "DEYU.Singletons.Singleton`1");
            var active = new HashSet<int>();
            var sealedIds = new HashSet<int>();
            var sealedTags = new HashSet<int>();
            // CheckTimedBuffExists 在 native 中使用 registeredTimedBuff 的外层键。在界面计时下降、
            // 同类计时实例更替等情形下，只要规则仍然生效，这里发布的内容就保持相同。
            if (!RuntimeConcreteCollectionReader.TryReadDictionary(Member(manager, "registeredTimedBuff"), out var buffs, out var failure))
                throw new InvalidOperationException("registeredTimedBuff: " + failure);
            foreach (var entry in buffs)
            {
                if (entry.Key is not Enum key || key.GetType().FullName != Manager + "+BuffType")
                    throw new InvalidOperationException("registeredTimedBuff 键类型不匹配");
                var id = Convert.ToInt32(key);
                // 输出限制由下面的真实 checker 决定是否生效；其余仅投影本阶段参与决策的状态。
                if (id is 24 or 62 or 110 or 127 or 141 or 163 or 173) active.Add(id);
            }
            foreach (var checker in Items(manager, "registeredOutputCheckers"))
            {
                var target = Member(Member(checker!, "OutputCheckFunc"), "Target");
                if (Cast(target, Slaanesh) is { } menuClosure)
                {
                    active.Add(162);
                    // 此挑战过滤器持有自己的上下文。使用回调实际读取的配置对象，避免与挑战菜单不一致。
                    menuOwner = Member(Member(Member(menuClosure, "rogueLikeManager"), "BossDataContext"), "IzakayaConfigureInstance");
                }
                else if (Cast(target, Yorihime) != null) active.Add(152);
                else if (Cast(target, Elite + "Youmu+__c__DisplayClass17_0") is { } youmu)
                {
                    active.Add(194);
                    sealedTags.Add((int)Member(youmu, "tagId"));
                }
                else if (Cast(target, Mizuchi) is { } mizuchi)
                {
                    active.Add(167);
                    sealedIds.UnionWith(ReadSequence(Member(mizuchi, "allUsedIngredients")));
                }
                else if (Cast(target, Elite + "Yukari+__c__DisplayClass8_1") is { } yukari)
                {
                    active.Add(167);
                    if (!RuntimeConcreteCollectionReader.TryReadHashSet(Member(yukari, "allUsedIngredients"), out var ids, out failure))
                        throw new InvalidOperationException("allUsedIngredients: " + failure);
                    sealedIds.UnionWith(ids.Cast<int>());
                }
                else throw new InvalidOperationException("存在未识别的成品许可检查器");
            }
            // LockedDailyRecipes 的原生 getter 将 lockedDailyRecipeIndexes 中各实际序列展开、去重；
            // 从同一字段取得完整序列，空表时避免为每次观察创建原生 LINQ 枚举器。
            var locked = Items(manager, "lockedDailyRecipeIndexes").SelectMany(item => ReadSequence(item!)).ToArray();
            var menu = Items(menuOwner, "DailyRecipes").Where(recipe => recipe != null)
                .Select(recipe => (int)Member(recipe!, "Id")).ToArray();
            var ingredientCost = (int)Member(manager, "ExtraCostIngredients");
            var beverageCost = (int)Member(manager, "ExtraCostBevs");
            if (ingredientCost < 1 || beverageCost < 1) throw new InvalidOperationException("扣料倍率无效");
            var timeRules = ReadTiming(manager, out var quick);
            var reorderRules = ReadReorder(manager, out var cycle);
            return new NightCookingRules("ready", active.ToArray(), locked, menu, sealedIds.ToArray(), sealedTags.ToArray(),
                Items(manager, "ExtraCookTags").Cast<int>().ToArray(), (bool)Member(manager, "IsFreeCook"),
                ingredientCost, (bool)Member(manager, "IsFreeBevServe"), beverageCost, timeRules, quick,
                cookTimingAvailable: timeRules != null, reorderModifiers: reorderRules, orderCycleRate: cycle,
                reorderAvailable: reorderRules != null, evaluationFloors: ReadEvaluationFloors(manager));
        }
        catch (Exception ex)
        {
            diagnostic = ex.GetBaseException().Message;
            return NightCookingRules.Unavailable;
        }
    }

    /// <summary>GetTrueCookingTime 使用登记的成品标签、配方锅类与乘数。仅从已声明的属性读取裸值；
    /// 不运行 ExtraCheck 或动态全局委托，也不调用可能返料的原生厨具倍率函数。时间读取失败时
    /// 只撤回速度预测，菜单、扣料与成品等已核实的安全门禁继续生效。</summary>
    private static IReadOnlyList<CookTimeRule>? ReadTiming(object manager, out bool quick)
    {
        quick = false;
        try
        {
            var buffType = RuntimeReflectionUtility.FindType(Manager + "+BuffType");
            if (buffType == null || manager.GetType().GetMethod("TryGetCountedBuffValue", new[] { buffType })?
                .Invoke(manager, new[] { Enum.ToObject(buffType, 18) }) is not int count) return null;
            quick = count != 0;
            return ReadModifiers(manager, "registeredCookTimeModifier", 1, static (tag, type, value, conditional) =>
                value >= 0 ? new CookTimeRule(tag, type, value, conditional) : throw new InvalidDataException("负耗时倍率"));
        }
        catch { return null; }
    }

    /// <summary>
    /// CurrentOrderCycleRate 的原生 getter 只聚合已登记的浮点倍率，不执行抽取。
    /// 原生续单使用上桌料理的实际来源锅，和耗时规则共享登记字段，但目标与运算不同。
    /// 此域读取失败只撤回续单估算，不影响开锅许可与已核实的其他规则。
    /// </summary>
    private static IReadOnlyList<ReorderRule>? ReadReorder(object manager, out float? cycle)
    {
        cycle = null;
        try
        {
            if (Member(manager, "CurrentOrderCycleRate") is not float rate || !float.IsFinite(rate)) return null;
            var result = ReadModifiers(manager, "registeredAdditiveContinueProbabilityModifier", 0,
                static (tag, type, value, conditional) => new ReorderRule(tag, type, value, conditional));
            cycle = rate;
            return result;
        }
        catch { return null; }
    }

    /// <summary>两个标准登记表均直接提供标签、锅类、数值和可选谓词。读到的每一条都独立保留，
    /// 无需知道注册它的 BUFF 编号。仅排除没有数值影响的项，绝不调用谓词或把未知条件当成真。</summary>
    private static List<T> ReadModifiers<T>(object manager, string collection, float identity,
        Func<int, int, float, bool, T> project)
    {
        var result = new List<T>();
        foreach (var item in Items(manager, collection))
        {
            if (item == null || Member(item, "Tag") is not int tag || Member(item, "CookerType") is not Enum type
                || Member(item, "ModifyValue") is not float value || !float.IsFinite(value))
                throw new InvalidDataException(collection + " 登记字段无效");
            var cookerType = Convert.ToInt32(type);
            if (cookerType is < 0 or > 5) throw new InvalidDataException(collection + " 锅类无效");
            if (value == identity) continue;
            // 缺失成员与确认读到空委托不等价，否则会将有条件效果错计到全部候选。
            var check = item.GetType().GetProperty("ExtraCheck") ?? throw new MissingMemberException("ExtraCheck");
            result.Add(project(tag, cookerType, value, check.GetValue(item) != null));
        }
        return result;
    }

    /// <summary>开锅前重读现场，以传入的真实配方 ID 和全部基础/追加食材核对原生按钮限制。
    /// 152 的成品标签由调用方随后对本次产物执行原生 CheckThisOutputCanBeMade 一并核对。</summary>
    internal static bool IsRecipeAllowedNow(int recipeId, IReadOnlyList<int> ingredientIds,
        out bool menuRecipe, out string diagnostic, string expectedSignature = "")
    {
        var rules = Read(out diagnostic);
        menuRecipe = rules.MenuRecipeIds.Contains(recipeId);
        if (rules.Status != "ready")
        {
            diagnostic = "当前经营制作规则不可用。" + diagnostic;
            return false;
        }
        // 推荐计算、空闲锅预约与主线程实际开锅可能跨帧。即便配方仍可做，评价保底、
        // 厨具特殊效果或免耗切换也会使旧推荐不再成立，必须由新一轮计算重新确认。
        if (expectedSignature.Length != 0 && !string.Equals(expectedSignature, rules.Signature, StringComparison.Ordinal))
        {
            diagnostic = "经营制作或评价规则已经改变，等待本单推荐刷新。";
            return false;
        }
        if (rules.LockedRecipeIds.Contains(recipeId) || rules.ActiveTimedBuffIds.Contains(162) && !menuRecipe
            || ingredientIds.Any(rules.SealedIngredientIds.Contains))
        {
            diagnostic = "当前菜单或封印禁止该配方或其食材。";
            return false;
        }
        if (rules.SealedIngredientTagIds.Count == 0) return true;
        try
        {
            var database = RuntimeReflectionUtility.FindType("GameData.Core.Collections.DataBaseCore");
            var method = database?.GetMethod("RefIngredient", BindingFlags.Static | BindingFlags.Public,
                null, new[] { typeof(int) }, null) ?? throw new MissingMethodException("DataBaseCore.RefIngredient");
            foreach (var id in ingredientIds.Distinct())
            {
                var ingredient = method.Invoke(null, new object[] { id });
                if (ingredient == null || (int)Member(ingredient, "Id") != id ||
                    !RuntimeConcreteCollectionReader.TryReadIntArray(Member(ingredient, "Tags"), out var tags, out _))
                    throw new InvalidOperationException("无法核实食材标签");
                if (!tags.Any(rules.SealedIngredientTagIds.Contains)) continue;
                diagnostic = "当前挑战封印了该食材的标签。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = ex.GetBaseException().Message;
            return false;
        }
    }

    internal static bool IsRecipeAllowedNow(int recipeId, IReadOnlyList<int> ingredientIds, out string diagnostic)
        => IsRecipeAllowedNow(recipeId, ingredientIds, out _, out diagnostic);

    /// <summary>GetFinalEval 先处理登记的评价界限，再处理限次覆写和概率升档。只有整个阶段
    /// 可以化简为“命中后的下限取最大值”才发布；不为候选执行宾客谓词、扣次或随机分支。</summary>
    private static IReadOnlyList<EvaluationFloorRule>? ReadEvaluationFloors(object manager)
    {
        try
        {
            if (Items(manager, "registeredCountedEvalModifier").Count != 0 || Items(manager, "registeredBestEvalRateModifier").Count != 0)
                return null;
            var result = new List<EvaluationFloorRule>();
            foreach (var item in Items(manager, "registeredBaseLineEvalModifier"))
            {
                if (item == null || Member(item, "modifierType") is not Enum mode || Convert.ToInt32(mode) != 1
                    || Member(item, "checkType") is not Enum source || Convert.ToInt32(source) is < 0 or > 1
                    || Member(item, "ContainsOrNot") is not true || Member(item, "Tag") is not int tag
                    || Member(item, "ModifyValue") is not int minimum || minimum is < 0 or > 4)
                    return null;
                var type = item.GetType();
                var guest = type.GetProperty("EvalGuestExtraCheck") ?? throw new MissingMemberException("EvalGuestExtraCheck");
                var grade = type.GetProperty("BaseResultExtraCheck") ?? throw new MissingMemberException("BaseResultExtraCheck");
                if (guest.GetValue(item) != null || grade.GetValue(item) != null) return null;
                if (minimum > 0) result.Add(new(tag, Convert.ToInt32(source) == 1, minimum));
            }
            return result;
        }
        catch { return null; }
    }

    private static object Singleton(string name, string genericDefinition)
        => RuntimeReflectionUtility.FindType(name) is { } type
            && RuntimeCookerReflection.TryGetExactSingletonInstance(type, genericDefinition, out var instance)
            ? instance : throw new InvalidOperationException("无法读取单例 " + name);

    private static object? Cast(object target, string name) => RuntimeReflectionUtility.TryCastRuntimeObject(target, name);
    private static object Member(object source, string name) =>
        RuntimeReflectionUtility.GetMemberValue(source, name) ?? throw new MissingMemberException(source.GetType().Name, name);
    private static IReadOnlyList<object?> Items(object source, string name) =>
        RuntimeConcreteCollectionReader.TryReadList(Member(source, name), out var items, out var failure)
            ? items : throw new InvalidOperationException(name + ": " + failure);

    /// <summary>只接受原生 getter 已声明的整数泛型接口。MoveNext、Dispose 经实际 IL2CPP 接口视图调用；
    /// 有界遍历全部成功或明确报错，绝不在超限后发布部分封印集合。</summary>
    private static IReadOnlyList<int> ReadSequence(object value)
    {
        if (value is not Il2CppSystem.Collections.Generic.IEnumerable<int> sequence)
            throw new InvalidOperationException("食材/配方序列类型不匹配");
        var enumerator = sequence.GetEnumerator();
        var disposable = enumerator.Cast<Il2CppSystem.IDisposable>();
        try
        {
            var iterator = enumerator.Cast<Il2CppSystem.Collections.IEnumerator>();
            var ids = new List<int>();
            while (iterator.MoveNext())
            {
                if (ids.Count >= 4096) throw new InvalidOperationException("食材/配方序列超限");
                ids.Add(enumerator.Current);
            }
            return ids;
        }
        finally { disposable.Dispose(); }
    }
}
