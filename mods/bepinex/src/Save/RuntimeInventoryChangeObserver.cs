using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 对已核验的RunTimeStorage变更入口作被动观察。无需覆盖游戏OnAnyObjectIn/Out委托，
/// 因而suppression不会造成漏记；无限材料仍只标脏，不把方法调用推算成数量差。
/// 批量参数可能是有副作用的惰性原生枚举器，绝不提前或再次枚举，改为请求完整库存读。
/// </summary>
internal static class RuntimeInventoryChangeObserver
{
    private const string StorageType = "GameData.RunTime.Common.RunTimeStorage";
    private const string IntEnumerable = "Il2CppSystem.Collections.Generic.IEnumerable`1";
    private const string IntDictionary = "Il2CppSystem.Collections.Generic.Dictionary`2";
    private static readonly RuntimeInventoryChangeJournal Journal = new();
    private static readonly HashSet<string> Patched = new(StringComparer.Ordinal);
    private static Harmony? _harmony;
    private static ManualLogSource? _log;
    private static long _nextAttachTicks;
    private static int _mainThread;
    private static long _observedGeneration = long.MinValue;
    private static string _status = "not attached";
    [ThreadStatic] private static int _typedDepth;
    [ThreadStatic] private static int _helperDepth;
    [ThreadStatic] private static int _typedItemId;
    [ThreadStatic] private static RuntimeInventoryDomain _typedDomain;

    // 只列具体、非泛型入口。原生泛型实例/任意Dictionary setter不做全局补丁，
    // 第三方直接改字段或版本新增入口由低频完整对账兜底，不能宣称纯事件绝对完整。
    private static readonly string[] Required =
    {
        "IngredientOut", "BeverageOut", "IngredientInRange", "IngredientOutRange", "BeverageInRange", "BeverageOutRange",
        "ClearAllIngredients", "ClearAllBeverage", "Initialize", "InitializeForChallenge", "ClearForChallenge", "ForceObjectsNum",
        "ObjectOut", "ObjectOutRange", "ObjectInRange",
    };

    internal static long ChangeVersion => Journal.Revision;
    internal static string Status => _status;
    internal static void Attach(ManualLogSource log)
    {
        _log = log;
        if (_mainThread == 0) _mainThread = Environment.CurrentManagedThreadId;
        Journal.ResetForSession(RuntimeNightBusinessLifecycle.Generation, _mainThread);
        EnsureAttached(force: true);
    }
    internal static void ResetForSession(long generation)
    {
        Journal.ResetForSession(generation, Environment.CurrentManagedThreadId);
        if (_observedGeneration != generation)
        { _observedGeneration = generation; _typedDepth = 0; _helperDepth = 0; _typedDomain = RuntimeInventoryDomain.Unknown; }
    }
    internal static RuntimeInventoryChangeSnapshot Capture(long sessionGeneration) =>
        Journal.Capture(sessionGeneration, Environment.CurrentManagedThreadId);
    internal static bool TryAcknowledge(RuntimeInventoryChangeSnapshot ticket, bool fullRead) =>
        Journal.TryAcknowledge(ticket, fullRead, Environment.CurrentManagedThreadId);
    internal static void RequireFullRefresh(string reason) => Journal.RequireFullRefresh(reason);

    internal static bool EnsureAttached(bool force = false)
    {
        if (Environment.CurrentManagedThreadId != _mainThread || _mainThread == 0) return false;
        if (Journal.HooksReady) return true;
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (!force && now < _nextAttachTicks) return false;
        _nextAttachTicks = now + 5 * System.Diagnostics.Stopwatch.Frequency;
        try
        {
            var type = RuntimeReflectionUtility.FindType(StorageType);
            var methods = type?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                ?? Array.Empty<MethodInfo>();
            _harmony ??= new Harmony("com.tyukki.mystia-steward-companion.inventory-changes");
            foreach (var name in Required)
            {
                if (Patched.Contains(name)) continue;
                var matches = methods.Where(method => IsExactMutation(method, name)).ToArray();
                if (matches.Length != 1) continue;
                var single = name is "IngredientOut" or "BeverageOut";
                var helper = name is "ObjectOut" or "ObjectOutRange" or "ObjectInRange";
                var prefix = typeof(RuntimeInventoryChangeObserver).GetMethod(single ? nameof(OnSinglePrefix)
                    : name == "ObjectOut" ? nameof(OnSingleHelperPrefix)
                    : helper ? nameof(OnHelperPrefix) : nameof(OnFullPrefix), BindingFlags.NonPublic | BindingFlags.Static)!;
                var postfix = typeof(RuntimeInventoryChangeObserver).GetMethod(nameof(OnPostfix), BindingFlags.NonPublic | BindingFlags.Static)!;
                var finalizer = typeof(RuntimeInventoryChangeObserver).GetMethod(nameof(OnFinalizer), BindingFlags.NonPublic | BindingFlags.Static)!;
                _harmony.Patch(matches[0], prefix: new HarmonyMethod(prefix) { priority = Priority.First },
                    postfix: new HarmonyMethod(postfix) { priority = Priority.Last }, finalizer: new HarmonyMethod(finalizer));
                Patched.Add(name);
            }
            Journal.SetHooksReady(Patched.Count == Required.Length);
            _status = Journal.HooksReady ? $"ready={Patched.Count}/{Required.Length}"
                : $"partial={Patched.Count}/{Required.Length}; periodic full-read fallback";
            return Journal.HooksReady;
        }
        catch (Exception exception)
        {
            Journal.SetHooksReady(false); Journal.RequireFullRefresh("inventory observer attach failed");
            _status = "attach failed; periodic full-read fallback: " + exception.GetType().Name;
            try { _log?.LogWarning(_status); } catch { }
            return false;
        }
    }

    internal static bool IsExactMutation(MethodInfo method, string name)
    {
        if (method.Name != name || !method.IsStatic || method.IsGenericMethod || method.ContainsGenericParameters
            || method.ReturnType != typeof(void)) return false;
        var p = method.GetParameters().Select(value => value.ParameterType).ToArray();
        if (name is "IngredientOut" or "BeverageOut") return p.Length == 2 && p[0] == typeof(int) && p[1] == typeof(bool);
        if (name is "IngredientInRange" or "IngredientOutRange" or "BeverageInRange" or "BeverageOutRange")
            return p.Length == 2 && IsGeneric(p[0], IntEnumerable, typeof(int)) && p[1] == typeof(bool);
        if (name is "ClearAllIngredients" or "ClearAllBeverage" or "ClearForChallenge") return p.Length == 0;
        if (name == "Initialize") return p.Length == 2
            && p[0].FullName == "GameData.RunTime.Common.PlayerSaveFile+RunTimeStorageSaveDataPartial"
            && p[1].IsGenericType && p[1].GetGenericTypeDefinition().FullName == IntDictionary
            && p[1].GetGenericArguments()[0] == typeof(string) && p[1].GetGenericArguments()[1] == p[0];
        if (name == "InitializeForChallenge") return p.Length == 3 && p.All(IsPairEnumerable);
        if (name == "ForceObjectsNum") return p.Length == 2 && IsGeneric(p[0], IntDictionary, typeof(int), typeof(int))
            && IsGeneric(p[1], "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray`1", typeof(int));
        if (name is "ObjectOut" or "ObjectOutRange") return p.Length == 4
            && IsGeneric(p[0], IntDictionary, typeof(int), typeof(int))
            && (name == "ObjectOut" ? p[1] == typeof(int) : IsGeneric(p[1], IntEnumerable, typeof(int)))
            && p[2] == typeof(bool) && IsGeneric(p[3], "Il2CppSystem.Predicate`1", typeof(int));
        if (name == "ObjectInRange") return p.Length == 7 && IsGeneric(p[0], IntDictionary, typeof(int), typeof(int))
            && IsGeneric(p[1], IntEnumerable, typeof(int)) && p[2].IsGenericType
            && p[2].GetGenericTypeDefinition().FullName == "Il2CppSystem.Func`2"
            && p[2].GetGenericArguments()[0] == typeof(int)
            && p[2].GetGenericArguments()[1].FullName == "GameData.CoreLanguage.ObjectLanguageBase"
            && IsGeneric(p[3], "Il2CppSystem.Action`1", typeof(int)) && p[4] == typeof(bool)
            && p[5].IsGenericType && p[5].GetGenericTypeDefinition().FullName == "Il2CppSystem.Action`2"
            && p[5].GetGenericArguments()[0] == p[2].GetGenericArguments()[1] && p[5].GetGenericArguments()[1] == typeof(int)
            && IsGeneric(p[6], "Il2CppSystem.Predicate`1", typeof(int));
        return false;
    }

    private static bool IsGeneric(Type type, string name, params Type[] arguments) => type.IsGenericType
        && type.GetGenericTypeDefinition().FullName == name && type.GetGenericArguments().SequenceEqual(arguments);
    private static bool IsPairEnumerable(Type type) => type.IsGenericType && type.GetGenericTypeDefinition().FullName == IntEnumerable
        && IsGeneric(type.GetGenericArguments()[0], "Il2CppSystem.Collections.Generic.KeyValuePair`2", typeof(int), typeof(int));

    private static void OnSinglePrefix(MethodBase __originalMethod, int __0, out Observation __state)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        __state = Begin(__originalMethod.Name == "IngredientOut" ? RuntimeInventoryDomain.Ingredient : RuntimeInventoryDomain.Beverage, __0, typed: true);
    }
    private static void OnFullPrefix(out Observation __state)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        __state = Begin(RuntimeInventoryDomain.Unknown, null, typed: true);
    }
    private static void OnHelperPrefix(out Observation __state)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        // 批量helper不遍历参数；即使位于单项通知的重入链中也必须全域失效。
        __state = Begin(RuntimeInventoryDomain.Unknown, null, typed: false, helper: true);
    }
    private static void OnSingleHelperPrefix(int __1, out Observation __state)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        // 原生IngredientOut/BeverageOut直接调用同ID的ObjectOut。只在该首层明确关系内保留
        // 单项脏集；OnAnyObjectOut回调中的再次ObjectOut、错ID或未知来源均保守全量核对。
        var known = _typedDepth > 0 && _helperDepth == 0 && _typedDomain != RuntimeInventoryDomain.Unknown && _typedItemId == __1;
        __state = Begin(known ? _typedDomain : RuntimeInventoryDomain.Unknown, known ? __1 : null, typed: false, helper: true);
    }
    private static Observation Begin(RuntimeInventoryDomain domain, int? itemId, bool typed, bool helper = false)
    {
        try
        {
            var token = Journal.Begin(domain, itemId, Environment.CurrentManagedThreadId);
            if (token.Sequence <= 0) return default;
            var previousDomain = _typedDomain; var previousItem = _typedItemId;
            if (typed) { _typedDepth++; _typedDomain = domain; _typedItemId = itemId ?? -1; }
            if (helper) _helperDepth++;
            return new Observation(token, typed, Environment.CurrentManagedThreadId, helper, previousDomain, previousItem);
        }
        catch { Journal.RequireFullRefresh("inventory prefix failed"); return default; }
    }
    private static void OnPostfix(Observation __state, bool __runOriginal)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        Finish(__state, __runOriginal, failed: false);
    }
    private static Exception? OnFinalizer(Observation __state, Exception? __exception)
    {
        using var measured = RuntimeHookPerformanceDiagnostics.Measure("hook.inventory", RuntimeNightBusinessLifecycle.Generation);
        if (__exception != null)
        {
            // 其它postfix可能在本观察器成功完成之后抛错；仍要求全量对账，但不能二次减少外层深度。
            if (Journal.IsPending(__state.Token)) Finish(__state, originalRan: false, failed: true);
            else Journal.RequireFullRefresh("inventory postfix/finalizer exception; reconcile required");
        }
        return __exception;
    }
    private static void Finish(Observation observation, bool originalRan, bool failed)
    {
        try
        {
            if (!Journal.IsPending(observation.Token)) return;
            if (observation.Thread == Environment.CurrentManagedThreadId)
            {
                if (observation.Typed && _typedDepth > 0)
                { _typedDepth--; _typedDomain = observation.PreviousDomain; _typedItemId = observation.PreviousItem; }
                if (observation.Helper && _helperDepth > 0) _helperDepth--;
            }
            Journal.Complete(observation.Token, originalRan, failed, Environment.CurrentManagedThreadId);
        }
        catch { Journal.RequireFullRefresh("inventory completion failed"); }
    }
    private readonly record struct Observation(RuntimeInventoryMutationToken Token, bool Typed, int Thread,
        bool Helper, RuntimeInventoryDomain PreviousDomain, int PreviousItem);
}
