using MystiaStewardCompanion.Save;
using Native = GameData.RunTime.Common.RunTimePlayerData;
using PopType = GameData.RunTime.Common.RunTimePlayerData.PopType;
using Il2CppInterop.Runtime.InteropTypes.Arrays;

/// <summary>运行生产读取器的托管形状替身；不把反射签名测试误称为游戏 IL2CPP 调用测试。</summary>
internal static class RuntimePopularityTests
{
    internal static int Run()
    {
        var assertions = 0;
        void Check(bool value, string detail) { assertions++; if (!value) throw new InvalidOperationException(detail); }
        var food = new Dictionary<string, string> { ["1"] = "肉", ["2"] = "招牌", ["3"] = "流行·喜爱", ["4"] = "新游戏标签" };
        var beverage = new Dictionary<string, string> { ["1"] = "低酒精", ["2"] = "高酒精", ["3"] = "流行·厌恶" };
        Native.Reset();
        Check(RuntimePopularityTagReader.HasExactGetters(typeof(Native)), "精确 PopType 和 int[] 入口未识别。");
        var first = RuntimePopularityTagReader.Read(typeof(Native), food, beverage);
        Check(first.Available && first.Error == "", "四集合完整读取未发布。");
        Check(first.FoodLikes.SequenceEqual(new[] { "肉", "招牌", "新游戏标签" }), "料理只读了首项、丢招牌或按旧白名单丢未知名称。");
        Check(first.FoodHates.SequenceEqual(new[] { "流行喜爱" }), "料理名称别名未归一。");
        Check(first.BeverageLikes.SequenceEqual(new[] { "低酒精", "高酒精" }), "酒水流行集合未完整读取。");
        Check(first.BeverageHates.SequenceEqual(new[] { "流行厌恶" }), "酒水厌恶集合未完整读取。");
        Check(Native.Calls == 4, "四个入口未全部调用。");
        Native.Values[0][0] = 99; food["1"] = "篡改";
        Check(first.FoodLikes[0] == "肉", "输出与源数组或映射共享可变数据。");
        Check(first.FoodLikes is IList<string> { IsReadOnly: true }, "读取结果不是只读集合。");
        food["1"] = "肉";

        for (var failedCall = 1; failedCall <= 4; failedCall++)
        {
            Native.Reset(); Native.ThrowOnCall = failedCall;
            var failed = RuntimePopularityTagReader.Read(typeof(Native), food, beverage);
            Check(!failed.Available && failed.Error.Contains("模拟读取失败", StringComparison.Ordinal), $"第{failedCall}次异常未撤销。");
            Check(failed.FoodLikes.Count + failed.FoodHates.Count + failed.BeverageLikes.Count + failed.BeverageHates.Count == 0,
                $"第{failedCall}次失败交付了部分规则。");
            Native.Reset(); Native.Values[failedCall - 1] = null!;
            Check(!RuntimePopularityTagReader.Read(typeof(Native), food, beverage).Available, $"第{failedCall}个 null 被当作空数组。");
            Native.Reset(); Native.Values[failedCall - 1] = new[] { 999 };
            Check(!RuntimePopularityTagReader.Read(typeof(Native), food, beverage).Available, $"第{failedCall}个未知 ID 被忽略。");
        }

        Native.Reset(); Native.Values = new[] { Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>(), Array.Empty<int>() };
        var empty = RuntimePopularityTagReader.Read(typeof(Native), food, beverage);
        Check(empty.Available && empty.FoodLikes.Count + empty.FoodHates.Count + empty.BeverageLikes.Count + empty.BeverageHates.Count == 0,
            "真实四空数组与未知规则混淆。");
        Native.Reset();
        Check(RuntimePopularityTagReader.Read(typeof(Native), food, beverage).Available, "读取失败后不能恢复。");
        foreach (var invalid in new[] { typeof(WrongEnumGetter), typeof(WrongReturnGetter), typeof(MissingBeverageGetter) })
        {
            Check(!RuntimePopularityTagReader.HasExactGetters(invalid), "未知签名被探针接受。");
            Check(!RuntimePopularityTagReader.Read(invalid, food, beverage).Available, "未知签名取得推荐许可。");
        }

        // 使用与 interop 相同的封闭泛型全名及 Length/get_Item，执行生产具体集合读取分支。
        Il2CppGetter.Broken = false;
        Check(RuntimePopularityTagReader.HasExactGetters(typeof(Il2CppGetter)), "真实 Il2CppStructArray<int> 形状未识别。");
        var il2cpp = RuntimePopularityTagReader.Read(typeof(Il2CppGetter), food, beverage);
        Check(il2cpp.Available && il2cpp.BeverageLikes.SequenceEqual(new[] { "低酒精", "高酒精" }), "IL2CPP 形状集合未全读。");
        Il2CppGetter.Broken = true;
        Check(!RuntimePopularityTagReader.Read(typeof(Il2CppGetter), food, beverage).Available, "IL2CPP 索引器异常被当作空集合。");
        Check(!RuntimePopularityTagReader.HasExactGetters(typeof(WrongStructArrayGetter)), "Il2CppStructArray<long> 被隐式转 int。");
        return assertions;
    }

    private static class WrongEnumGetter
    {
        public static int[] GetPopFoodTags(DayOfWeek type) => Array.Empty<int>();
        public static int[] GetPopBevTags(DayOfWeek type) => Array.Empty<int>();
    }
    private static class WrongReturnGetter
    {
        public static List<int> GetPopFoodTags(PopType type) => new();
        public static List<int> GetPopBevTags(PopType type) => new();
    }
    private static class MissingBeverageGetter { public static int[] GetPopFoodTags(PopType type) => Array.Empty<int>(); }
    private static class Il2CppGetter
    {
        public static bool Broken;
        public static Il2CppStructArray<int> GetPopFoodTags(PopType type) => new(new[] { 1, 2 }, Broken);
        public static Il2CppStructArray<int> GetPopBevTags(PopType type) => new(new[] { 1, 2 }, Broken);
    }
    private static class WrongStructArrayGetter
    {
        public static Il2CppStructArray<long> GetPopFoodTags(PopType type) => new(Array.Empty<long>());
        public static Il2CppStructArray<long> GetPopBevTags(PopType type) => new(Array.Empty<long>());
    }
}

namespace GameData.RunTime.Common
{
    // 只重现 metadata 已确认的精确嵌套名与枚举数值，便于拒绝随意同名枚举。
    public static class RunTimePlayerData
    {
        public enum PopType { Like = 0, Hate = 1 }
        public static int[][] Values = Array.Empty<int[]>();
        public static int Calls;
        public static int ThrowOnCall;
        public static void Reset()
        {
            Values = new[] { new[] { 1, 2, 1, 4 }, new[] { 3 }, new[] { 1, 2 }, new[] { 3 } };
            Calls = 0; ThrowOnCall = 0;
        }
        private static int[] Read(int index)
        {
            if (++Calls == ThrowOnCall) throw new InvalidOperationException("模拟读取失败");
            return Values[index];
        }
        public static int[] GetPopFoodTags(PopType type) => Read((int)type);
        public static int[] GetPopBevTags(PopType type) => Read(2 + (int)type);
    }
}

namespace Il2CppInterop.Runtime.InteropTypes.Arrays
{
    /// <summary>仅用于具体数组形状测试，不含 Unity 对象或原生指针。</summary>
    public sealed class Il2CppStructArray<T> where T : struct
    {
        private readonly T[] _items;
        private readonly bool _broken;
        public Il2CppStructArray(T[] items, bool broken = false) { _items = items; _broken = broken; }
        public int Length => _items.Length;
        public T this[int index] => _broken ? throw new InvalidOperationException("模拟索引器失败") : _items[index];
    }
}
