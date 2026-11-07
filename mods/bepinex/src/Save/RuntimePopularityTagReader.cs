using System.Globalization;
using System.Reflection;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 一次主线程读取产生的完整流行规则；四个集合只含脱离 IL2CPP 对象的不可变标签名称。
/// Available=false 表示规则未知，不能将失败后留下的空集合解释为「当前没有流行」。
/// </summary>
internal sealed record RuntimePopularitySnapshot(
    bool Available,
    IReadOnlyList<string> FoodLikes,
    IReadOnlyList<string> FoodHates,
    IReadOnlyList<string> BeverageLikes,
    IReadOnlyList<string> BeverageHates,
    string Error)
{
    internal static RuntimePopularitySnapshot Unavailable(string error) => new(
        false, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), error);
}

/// <summary>
/// 精确读取 RunTimePlayerData.GetPopFoodTags/GetPopBevTags(PopType) 的四个完整数组。
/// metadata/interop 对应 Int32 枚举 Like=0、Hate=1 和 Il2CppStructArray&lt;int&gt;；
/// 原生 RVA 0x630000/0x62FF00 返回各自当前列表的副本，不能只保留首项或假定酒水始终为空。
/// 本类不缓存游戏对象；调用者必须在 Unity 主线程、当前存档已加载的生命周期内调用。
/// </summary>
internal static class RuntimePopularityTagReader
{
    private const string PopTypeName = "GameData.RunTime.Common.RunTimePlayerData+PopType";
    private const string StructArrayName = "Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray`1";

    /// <summary>只验证精确入口形状；不调用 getter，也不据此宣称当前规则已读到。</summary>
    internal static bool HasExactGetters(Type type) =>
        FindGetter(type, "GetPopFoodTags") != null && FindGetter(type, "GetPopBevTags") != null;

    /// <summary>
    /// 四次读取和全部 ID 翻译均成功才发布规则。任何一项失败即撤销整组，避免沿用旧流行规则；
    /// 此失败不会使本帧已经成功读取的库存失效，provider 会继续交付 Available=false 的新状态。
    /// </summary>
    internal static RuntimePopularitySnapshot Read(
        Type playerDataType,
        IReadOnlyDictionary<string, string> foodTags,
        IReadOnlyDictionary<string, string> beverageTags)
    {
        try
        {
            var foodGetter = FindGetter(playerDataType, "GetPopFoodTags")
                ?? throw new MissingMethodException(playerDataType.FullName, "GetPopFoodTags(PopType): int[]");
            var beverageGetter = FindGetter(playerDataType, "GetPopBevTags")
                ?? throw new MissingMethodException(playerDataType.FullName, "GetPopBevTags(PopType): int[]");
            var foodLikes = ReadNames(foodGetter, 0, foodTags);
            var foodHates = ReadNames(foodGetter, 1, foodTags);
            var beverageLikes = ReadNames(beverageGetter, 0, beverageTags);
            var beverageHates = ReadNames(beverageGetter, 1, beverageTags);
            return new(true, foodLikes, foodHates, beverageLikes, beverageHates, "");
        }
        catch (Exception exception)
        {
            var cause = exception is TargetInvocationException { InnerException: not null } invocation
                ? invocation.InnerException! : exception;
            return RuntimePopularitySnapshot.Unavailable($"{cause.GetType().Name}: {cause.Message}");
        }
    }

    private static IReadOnlyList<string> ReadNames(
        MethodInfo getter, int popType, IReadOnlyDictionary<string, string> names)
    {
        var value = getter.Invoke(null, new[] { Enum.ToObject(getter.GetParameters()[0].ParameterType, popType) });
        if (!RuntimeConcreteCollectionReader.TryReadIntArray(value, out var ids, out var failure))
            throw new InvalidOperationException($"{getter.Name}({popType}) returned an unreadable array: {failure}.");

        var result = new List<string>(ids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (!names.TryGetValue(id.ToString(CultureInfo.InvariantCulture), out var name)
                || string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException($"{getter.Name}({popType}) tag ID {id} has no runtime translation.");
            // 目录与业务侧约定统一使用这两个显示名称；其余真实标签原样保留，不能按硬编码白名单丢弃。
            var normalized = name switch { "流行·喜爱" => "流行喜爱", "流行·厌恶" => "流行厌恶", _ => name };
            if (seen.Add(normalized)) result.Add(normalized);
        }
        return Array.AsReadOnly(result.ToArray());
    }

    private static MethodInfo? FindGetter(Type type, string name)
    {
        var matches = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name == name && !method.ContainsGenericParameters && IsIntArray(method.ReturnType))
            .Where(method => method.GetParameters() is var parameters && parameters.Length == 1
                && IsPopType(parameters[0].ParameterType))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool IsIntArray(Type type) => type == typeof(int[])
        || (type.IsGenericType && type.GetGenericTypeDefinition().FullName == StructArrayName
            && type.GetGenericArguments().SequenceEqual(new[] { typeof(int) }));

    private static bool IsPopType(Type type) => type.IsEnum && type.FullName == PopTypeName
        && Enum.GetUnderlyingType(type) == typeof(int)
        && Enum.GetNames(type).SequenceEqual(new[] { "Like", "Hate" })
        && Enum.GetValues(type).Cast<object>().Select(Convert.ToInt32).SequenceEqual(new[] { 0, 1 });
}
