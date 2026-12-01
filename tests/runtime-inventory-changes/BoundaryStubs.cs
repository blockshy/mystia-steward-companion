using System.Reflection;

// 这里不运行Unity或原生库存。可观察的Hook安装替身保存生产观察器实际选择的MethodInfo，
// 使测试能驱动同一prefix/postfix/finalizer，而不是复制库存日志实现。
namespace BepInEx.Logging { public sealed class ManualLogSource { public void LogWarning(object value) { } } }
namespace HarmonyLib
{
    public static class Priority { public const int First = 800, Last = 0; }
    public sealed class HarmonyMethod { public MethodInfo Method; public int priority; public HarmonyMethod(MethodInfo method) => Method = method; }
    public sealed class Harmony
    {
        public Harmony(string id) { }
        public static readonly Dictionary<string, (MethodInfo Target, MethodInfo Prefix, MethodInfo Postfix, MethodInfo Finalizer)> Hooks = new();
        public void Patch(MethodInfo original, HarmonyMethod prefix, HarmonyMethod postfix, HarmonyMethod finalizer)
            => Hooks.Add(original.Name, (original, prefix.Method, postfix.Method, finalizer.Method));
    }
}
namespace Il2CppSystem
{
    public class Action<T> { }
    public class Action<T1,T2> { }
    public class Func<T1,T2> { }
    public class Predicate<T> { }
}
namespace Il2CppSystem.Collections.Generic
{
    public class IEnumerable<T> { }
    public class Dictionary<T1,T2> { }
    public class KeyValuePair<T1,T2> { }
}
namespace Il2CppInterop.Runtime.InteropTypes.Arrays { public class Il2CppStructArray<T> { } }
namespace GameData.CoreLanguage { public class ObjectLanguageBase { } }
namespace GameData.RunTime.Common { public class PlayerSaveFile { public class RunTimeStorageSaveDataPartial { } } }
namespace GameData.RunTime.Common
{
    using Il2CppSystem.Collections.Generic;
    using GameData.CoreLanguage;
    using Il2CppInterop.Runtime.InteropTypes.Arrays;
    public static class RunTimeStorage
    {
        public static void IngredientOut(int id, bool suppressCallbacks) { }
        public static void BeverageOut(int id, bool suppressCallbacks) { }
        public static void IngredientInRange(IEnumerable<int> ids, bool suppressCallbacks) { }
        public static void IngredientOutRange(IEnumerable<int> ids, bool suppressCallbacks) { }
        public static void BeverageInRange(IEnumerable<int> ids, bool suppressCallbacks) { }
        public static void BeverageOutRange(IEnumerable<int> ids, bool suppressCallbacks) { }
        public static void ClearAllIngredients() { }
        public static void ClearAllBeverage() { }
        public static void ClearForChallenge() { }
        public static void Initialize(PlayerSaveFile.RunTimeStorageSaveDataPartial data, Dictionary<string,PlayerSaveFile.RunTimeStorageSaveDataPartial> dlc) { }
        public static void InitializeForChallenge(IEnumerable<KeyValuePair<int,int>> food, IEnumerable<KeyValuePair<int,int>> beverage, IEnumerable<KeyValuePair<int,int>> ingredient) { }
        public static void ForceObjectsNum(Dictionary<int,int> pool, Il2CppStructArray<int> ignore) { }
        public static void ObjectOut(Dictionary<int,int> pool, int id, bool suppress, Il2CppSystem.Predicate<int> resolver) { }
        public static void ObjectOutRange(Dictionary<int,int> pool, IEnumerable<int> id, bool suppress, Il2CppSystem.Predicate<int> resolver) { }
        public static void ObjectInRange(Dictionary<int,int> pool, IEnumerable<int> ids, Il2CppSystem.Func<int,ObjectLanguageBase> map,
            Il2CppSystem.Action<int> record, bool suppress, Il2CppSystem.Action<ObjectLanguageBase,int> notify, Il2CppSystem.Predicate<int> resolver) { }
    }
}
namespace MystiaStewardCompanion.Save
{
    internal static class RuntimeNightBusinessLifecycle { public static long Generation = 1; }
    internal static class RuntimeReflectionUtility
    {
        internal static bool Available = true;
        internal static Type? FindType(string name) => Available ? typeof(GameData.RunTime.Common.RunTimeStorage) : null;
    }
}

internal static class HookHarness
{
    internal static object? Begin(string name, int id = 0)
    {
        var hook = HarmonyLib.Harmony.Hooks[name];
        var args = hook.Prefix.GetParameters().Length switch
        { 3 => new object?[] { hook.Target, id, null }, 2 => new object?[] { id, null }, _ => new object?[] { null } };
        hook.Prefix.Invoke(null, args);
        return args[^1];
    }
    internal static void Complete(string name, object? state, bool originalRan = true)
        => HarmonyLib.Harmony.Hooks[name].Postfix.Invoke(null, new[] { state, (object)originalRan });
    internal static Exception? Finish(string name, object? state, Exception? error)
        => (Exception?)HarmonyLib.Harmony.Hooks[name].Finalizer.Invoke(null, new[] { state, error });
}
