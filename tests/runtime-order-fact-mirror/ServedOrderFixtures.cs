namespace GameData.Core.Collections
{
    // 只模拟已证实的 interop 成员与枚举，真实生产读取器仍需通过商品种类和精确重载验证。
    internal sealed record Sellable(int Id, Sellable.SellableType Type, int[]? Tags)
    {
        public enum SellableType { Food, Beverage }
        internal bool FailAdditiveRead { get; init; }
        internal Il2CppSystem.Collections.Generic.List<int>? RawAdditive { get; init; }
        public Il2CppSystem.Collections.Generic.List<int>? additiveTags =>
            FailAdditiveRead ? throw new InvalidOperationException("模拟字段暂不可读") : RawAdditive;
        public Il2CppSystem.Collections.Generic.List<int> AdditiveTags =>
            throw new InvalidOperationException("禁止触发游戏的懒初始化 getter");
    }
    internal sealed record Cooker(int Id);
}

namespace MystiaStewardCompanion.Save
{
    internal static class RuntimeCookerReflection
    {
        internal static TestCookSystem? Manager;
        internal static object? GetCookSystemManager() => Manager;
    }

    internal sealed class TestCookSystem
    {
        internal GameData.Core.Collections.Cooker? Source;
        public bool GetCooker(GameData.Core.Collections.Sellable result, out GameData.Core.Collections.Cooker? source)
        {
            source = Source;
            return source != null;
        }
    }
}
// 与 interop 中声明回调的所有者及嵌套类型同形。夹具只检查委托存在性，
// 实际执行会抛出异常，用来证明没有为了评分试调用结算代码。
namespace NightScene.GuestManagementUtility
{
    internal sealed class GuestGroupController
    {
        internal delegate float ContinueOrderProbabilityDelegate(GuestGroupController guest, float current);
        public ContinueOrderProbabilityDelegate? ContinueOrderProbabilityCallback { get; set; }
        public Il2CppSystem.Collections.Generic.Queue<GuestsManager.OrderProperty>? ExtraOrderVariableSource { get; set; } = new();
    }
    internal static class GuestsManager { internal sealed record OrderProperty(bool IsFree); }
}

namespace Il2CppSystem.Collections.Generic
{
    internal sealed class List<T>
    {
        private readonly T[] _items;
        internal List(params T[] items) => _items = items;
        public int Count => _items.Length;
        public T this[int index] => _items[index];
    }
    /// <summary>委托成员和队列观察仅模拟经核对的 interop 形状；空队列若被 Peek 会主动抛错。</summary>
    internal sealed class Queue<T>
    {
        internal readonly System.Collections.Generic.Queue<T> Items = new();
        internal int Peeks;
        public int Count => Items.Count;
        public T Peek() { Peeks++; return Items.Peek(); }
    }
}
