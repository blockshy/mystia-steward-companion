using MystiaStewardCompanion.Save;

/// <summary>替换游戏对象、单例与 IL2CPP 接口边界；集合形状检查、五类成品许可映射、
/// 签名及最终动作门禁均直接运行生产代码。夹具不加载 Unity，也不执行扣费或游戏回调。</summary>
internal static class NightRuleReaderFixtures
{
    private const string Elite = "DayScene.UI.RogueLike.DLC5_RogueLikeEliteChallenge.DLC5_RogueLikeEliteChallenge_";
    internal static object Menu(params int[] ids) => new { DailyRecipes = ids.Select(id => new { Id = id }).ToList() };
    internal sealed record Closure(string TypeName, object Members);
    internal static object Manager = null!;
    internal static object MenuOwner = Menu(0, 8);
    private sealed class TimingManager
    {
        public Dictionary<NightScene.EventUtility.EventManager.BuffType, int> registeredTimedBuff { get; } = new();
        public List<object> registeredCookTimeModifier { get; } = new();
        public List<object> registeredAdditiveContinueProbabilityModifier { get; } = new();
        public List<object> registeredBaseLineEvalModifier { get; } = new();
        public List<object> registeredCountedEvalModifier { get; } = new();
        public List<float> registeredBestEvalRateModifier { get; } = new();
        public float CurrentOrderCycleRate { get; set; } = 1;
        public List<object> registeredOutputCheckers { get; } = new();
        public List<object> lockedDailyRecipeIndexes { get; } = new();
        public List<int> ExtraCookTags { get; } = new() { 25, -1 };
        public int ExtraCostIngredients => 2;
        public int ExtraCostBevs => 3;
        public bool IsFreeCook => true;
        public bool IsFreeBevServe => false;
        public int QuickCount;
        public int TryGetCountedBuffValue(NightScene.EventUtility.EventManager.BuffType type)
            => (int)type == 18 ? QuickCount : throw new ArgumentOutOfRangeException(nameof(type));
    }
    private enum CookerType { Board = 5 }
    private enum EvalMode { Maximum, Minimum, Random, Locked }
    private enum EvalSource { Food, Beverage }

    internal static void Verify(Action<bool, string> check)
    {
        var host = new TimingManager();
        var timers = host.registeredTimedBuff;
        timers[(NightScene.EventUtility.EventManager.BuffType)24] = 30;
        timers[(NightScene.EventUtility.EventManager.BuffType)5] = 100;
        var checkers = host.registeredOutputCheckers;
        var locked = new Il2CppSystem.Collections.Generic.IEnumerable<int>(new[] { 13 });
        host.lockedDailyRecipeIndexes.Add(locked);
        Manager = host;
        void Add(string name, object value) =>
            checkers.Add(new { OutputCheckFunc = new { Target = new Closure(name, value) } });
        RuntimeNightBusinessLifecycle.IsActive = false;
        check(RuntimeNightCookingRuleReader.Read().Status == "inactive", "停业不应尝试读取单例");
        RuntimeNightBusinessLifecycle.IsActive = true;
        var ordinary = RuntimeNightCookingRuleReader.Read();
        check(ordinary.Status == "ready" && ordinary.ActiveTimedBuffIds.SequenceEqual(new[] { 24 })
            && ordinary.MenuRecipeIds.SequenceEqual(new[] { 0, 8 }) && ordinary.ExtraCookTagIds.SequenceEqual(new[] { -1, 25 })
            && ordinary.IngredientCostMultiplier == 2 && ordinary.BeverageCostMultiplier == 3 && ordinary.FreeCook && !ordinary.FreeBeverage,
            "现场规则读取丢失值、零号菜单或负标签");
        timers[(NightScene.EventUtility.EventManager.BuffType)24]--;
        check(RuntimeNightCookingRuleReader.Read().Signature == ordinary.Signature, "倒计时进入了现场签名");
        var entry = new { Tag = -100, CookerType = CookerType.Board, ModifyValue = .001f, ExtraCheck = (object?)null };
        host.registeredCookTimeModifier.Add(entry);
        host.registeredCookTimeModifier.Add(entry);
        host.registeredCookTimeModifier.Add(new { Tag = 8, CookerType = CookerType.Board, ModifyValue = .5f,
            ExtraCheck = (Action)(() => throw new Exception("禁止执行现场条件")) });
        var timed = RuntimeNightCookingRuleReader.Read();
        MystiaStewardCompanion.Core.NightCookingRules RoundTrip(MystiaStewardCompanion.Core.NightCookingRules value)
            => System.Text.Json.JsonSerializer.Deserialize<MystiaStewardCompanion.Core.NightCookingRules>(
                System.Text.Json.JsonSerializer.Serialize(value))!;
        check(RoundTrip(timed).Signature == timed.Signature && RoundTrip(ordinary).CookTimingAvailable
            && !RoundTrip(new("ready")).CookTimingAvailable, "已读空表、已读非空表和旧协议未知在序列化后发生混淆");
        check(timed.CookTimingAvailable && timed.CookTimeModifiers.Count == 3 && timed.CookTimeModifiers[2].Conditional
            && timed.CookTimeModifiers[0].Multiplier == .001f && timed.Signature != ordinary.Signature, "实际倍率、条件或叠加次数丢失");
        host.registeredCookTimeModifier.Reverse();
        check(timed.Signature == RuntimeNightCookingRuleReader.Read().Signature, "纯登记顺序改变触发了全场排序");
        host.QuickCount = 1;
        check(RuntimeNightCookingRuleReader.Read().QuickCook, "快煮独立计次未覆盖锅类耗时");
        var charged = RuntimeNightCookingRuleReader.Read().Signature;
        host.QuickCount = 4;
        check(RuntimeNightCookingRuleReader.Read().Signature == charged, "同为全场瞬时却因次数变化触发重算");
        host.QuickCount = 0;
        host.registeredCookTimeModifier.Clear();
        var reorder = host.registeredAdditiveContinueProbabilityModifier;
        var anyTag = new { Tag = -100, CookerType = CookerType.Board, ModifyValue = .3f, ExtraCheck = (object?)null };
        reorder.Add(anyTag);
        reorder.Add(anyTag);
        reorder.Add(new { Tag = 8, CookerType = CookerType.Board, ModifyValue = -.1f,
            ExtraCheck = (Action)(() => throw new Exception("续单预览不得运行游戏谓词")) });
        var observedReorder = RuntimeNightCookingRuleReader.Read();
        check(observedReorder.ReorderAvailable && observedReorder.OrderCycleRate == 1
            && observedReorder.ReorderModifiers.Count == 3 && observedReorder.ReorderModifiers[2].Conditional
            && observedReorder.ReorderModifiers[2].Bonus == -.1f && observedReorder.Signature != ordinary.Signature
            && RoundTrip(observedReorder).Signature == observedReorder.Signature, "续单登记缺失、丢失负数或重复叠加");
        reorder.Reverse();
        check(RuntimeNightCookingRuleReader.Read().Signature == observedReorder.Signature, "续单登记顺序变化引起重算");
        host.CurrentOrderCycleRate = 0;
        check(RuntimeNightCookingRuleReader.Read().OrderCycleRate == 0, "全店续单倍率零不能当作缺失");
        reorder.Add(new { Tag = 1, CookerType = CookerType.Board, ModifyValue = .1f });
        var partial = RuntimeNightCookingRuleReader.Read();
        check(partial.Status == "ready" && !partial.ReorderAvailable && partial.OrderCycleRate == null
            && partial.CookTimingAvailable, "未知谓词不能默认为无条件，也不应撤回其他已知域");
        reorder.Clear();
        host.CurrentOrderCycleRate = 1;
        // 不提供任何对应的活动 BUFF 编号，直接按原生评价登记读取。重复同标签只保留最高有效下限。
        object Floor(int minimum, Action? guest = null) => new { modifierType = EvalMode.Minimum,
            checkType = EvalSource.Beverage, ContainsOrNot = true, Tag = 1, ModifyValue = minimum,
            EvalGuestExtraCheck = guest, BaseResultExtraCheck = (object?)null };
        host.registeredBaseLineEvalModifier.Add(Floor(2));
        host.registeredBaseLineEvalModifier.Add(Floor(4));
        var withFloor = RuntimeNightCookingRuleReader.Read();
        check(withFloor.EvaluationFloors is { Count: 1 } && withFloor.EvaluationFloors[0] == new MystiaStewardCompanion.Core.EvaluationFloorRule(1, true, 4)
            && RoundTrip(withFloor).Signature == withFloor.Signature && withFloor.Signature != ordinary.Signature, "通用评价保底未按实际标签和档位读回");
        host.registeredBaseLineEvalModifier.Reverse();
        check(RuntimeNightCookingRuleReader.Read().Signature == withFloor.Signature, "等价保底登记顺序变化引起重算");
        host.registeredBaseLineEvalModifier.Add(Floor(3, () => throw new Exception("不得试执行评价谓词")));
        check(RuntimeNightCookingRuleReader.Read().EvaluationFloors == null, "把未知客人谓词当作全桌保底");
        host.registeredBaseLineEvalModifier.Clear();
        host.registeredCountedEvalModifier.Add(new object());
        check(RuntimeNightCookingRuleReader.Read().EvaluationFloors == null, "忽略有扣次副作用的后续改判");
        host.registeredCountedEvalModifier.Clear();
        Add("DayScene.UI.RogueLike.DLC5_RogueLikeCardPersistentSlaanesh+__c__DisplayClass0_0",
            new { rogueLikeManager = new { BossDataContext = new { IzakayaConfigureInstance = Menu(13, 17) } } });
        Add("GameData.Core.Collections.NightSceneUtility.SkillCollection.Spell_Yorihime+__c", new object());
        Add(Elite + "Youmu+__c__DisplayClass17_0", new { tagId = 4 });
        Add("GameData.Profile.DLC5_MizuchiChallengeBossData+__c__DisplayClass66_6",
            new { allUsedIngredients = new Il2CppSystem.Collections.Generic.IEnumerable<int>(new[] { 20, 23 }) });
        Add(Elite + "Yukari+__c__DisplayClass8_1", new { allUsedIngredients = new HashSet<int> { 23, 26 } });
        var challenge = RuntimeNightCookingRuleReader.Read();
        check(challenge.Status == "ready" && challenge.MenuRecipeIds.SequenceEqual(new[] { 13, 17 })
            && challenge.ActiveTimedBuffIds.SequenceEqual(new[] { 24, 152, 162, 167, 194 })
            && challenge.SealedIngredientIds.SequenceEqual(new[] { 20, 23, 26 })
            && challenge.SealedIngredientTagIds.SequenceEqual(new[] { 4 }), "实际挑战菜单或多重封印映射错误");
        bool Allowed(int recipe, int ingredient, string signature = "") =>
            RuntimeNightCookingRuleReader.IsRecipeAllowedNow(recipe, new[] { ingredient }, out _, out _, signature);
        check(!Allowed(13, 1) && !Allowed(8, 1), "锁配方和仅日菜单均应独立生效");
        check(!Allowed(17, 23) && !Allowed(17, 4) && Allowed(17, 1, challenge.Signature),
            "封印未同时约束食材编号及实际标签");
        check(!Allowed(17, 1, ordinary.Signature), "无法再达成原评价时允许使用旧签名开锅");
        checkers.Add(new { OutputCheckFunc = new { Target = new Closure("unrecognized", new object()) } });
        check(RuntimeNightCookingRuleReader.Read().Status == "unavailable" && !Allowed(17, 1),
            "未知许可不应伪装为无禁制");
    }
}

// 保留生产代码所要求的最小原生类型名；强制类型转换、枚举器推进和释放都走独立接口。
namespace NightScene.EventUtility { internal sealed class EventManager { public enum BuffType { } } }
namespace Il2CppSystem { internal interface IDisposable { void Dispose(); } }
namespace Il2CppSystem.Collections { internal interface IEnumerator { bool MoveNext(); } }
namespace Il2CppSystem.Collections.Generic
{
    internal sealed class IEnumerable<T>
    {
        private readonly T[] _items;
        public IEnumerable(T[] items) => _items = items;
        public Enumerator<T> GetEnumerator() => new(((System.Collections.Generic.IEnumerable<T>)_items).GetEnumerator());
    }
    internal sealed class Enumerator<T> : Il2CppSystem.IDisposable, Collections.IEnumerator
    {
        private readonly System.Collections.Generic.IEnumerator<T> _source;
        internal Enumerator(System.Collections.Generic.IEnumerator<T> source) => _source = source;
        public T Current => _source.Current;
        public TView Cast<TView>() => (TView)(object)this;
        public bool MoveNext() => _source.MoveNext();
        public void Dispose() => _source.Dispose();
    }
}

namespace MystiaStewardCompanion.Save
{
    internal static class RuntimeNightBusinessLifecycle { internal static bool IsActive; }
    internal static class RuntimeCookerReflection
    {
        internal static bool TryGetExactSingletonInstance(Type type, string baseName, out object value)
        {
            value = type == typeof(NightScene.EventUtility.EventManager) ? NightRuleReaderFixtures.Manager : NightRuleReaderFixtures.MenuOwner;
            return true;
        }
    }
    internal static class RuntimeReflectionUtility
    {
        internal static Type? FindType(string type) => type switch {
            "NightScene.EventUtility.EventManager" => typeof(NightScene.EventUtility.EventManager),
            "NightScene.EventUtility.EventManager+BuffType" => typeof(NightScene.EventUtility.EventManager.BuffType),
            "GameData.RunTime.NightSceneUtility.IzakayaConfigure" => typeof(NightRuleReaderFixtures),
            "GameData.Core.Collections.DataBaseCore" => typeof(RuntimeReflectionUtility),
            _ => null,
        };
        public static object RefIngredient(int id) => new { Id = id, Tags = new[] { id } };
        internal static object? TryCastRuntimeObject(object value, string type) =>
            value is NightRuleReaderFixtures.Closure closure && closure.TypeName == type ? closure.Members : null;
        internal static object? GetMemberValue(object value, string name) => value.GetType().GetProperty(name)?.GetValue(value);
    }
}
