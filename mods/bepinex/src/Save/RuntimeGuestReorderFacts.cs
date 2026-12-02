using System.Reflection;

namespace MystiaStewardCompanion.Save;

/// <summary>在客组所属的 Unity 主线程采集续单覆盖委托的存在性。原生评价在通用续单增量之后
/// 以各委托返回值替换该增量；候选预览不能调用它。缓存仅保留类型元数据，不保留客组或委托。</summary>
internal static class RuntimeGuestReorderFacts
{
    private const string Owner = "NightScene.GuestManagementUtility.GuestGroupController";
    private static readonly Dictionary<Type, PropertyInfo?> Accessors = new();
    private sealed record QueueAccess(PropertyInfo Queue, PropertyInfo Count, MethodInfo Peek, PropertyInfo IsFree);
    private static readonly Dictionary<Type, QueueAccess?> QueueAccessors = new();

    /// <summary>冴月麟的原生奖励（Spell_Rin）可以把免单属性放进队列而不增加 FreeOrderCount。
    /// CheckOrderCount 在受理下一单时取队首。这里仅以同一主线程当前队列的 Count/Peek 观察
    /// 该项，不出队、不遍历、不把排第二的免单算到眼前的续单上。空队列已知为 false。</summary>
    internal static bool? NextQueuedFreeOrder(object? controller)
    {
        if (controller == null) return null;
        try
        {
            var type = controller.GetType();
            if (!QueueAccessors.TryGetValue(type, out var access))
            {
                access = BindQueue(type);
                QueueAccessors.Add(type, access);
            }
            if (access == null || access.Queue.GetValue(controller) is not { } queue
                || access.Count.GetValue(queue) is not int count || count < 0) return null;
            if (count == 0) return false;
            var head = access.Peek.Invoke(queue, null);
            return head == null ? null : access.IsFree.GetValue(head) as bool?;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    /// <summary>严格核对原生所有者、封闭泛型及元素，避免用不相关 Mod 或 HUD 上的同名 Peek。</summary>
    private static QueueAccess? BindQueue(Type owner)
    {
        var field = owner.GetProperty("ExtraOrderVariableSource", BindingFlags.Public | BindingFlags.Instance);
        if (field?.DeclaringType?.FullName != Owner) return null;
        var queue = field.PropertyType;
        if (!queue.IsGenericType || queue.GetGenericTypeDefinition().FullName != "Il2CppSystem.Collections.Generic.Queue`1")
            return null;
        var item = queue.GetGenericArguments().Single();
        if (item.FullName != "NightScene.GuestManagementUtility.GuestsManager+OrderProperty") return null;
        var count = queue.GetProperty("Count");
        var peek = queue.GetMethod("Peek", Type.EmptyTypes);
        var free = item.GetProperty("IsFree");
        return count?.PropertyType == typeof(int) && peek?.ReturnType == item && free?.PropertyType == typeof(bool)
            ? new(field, count, peek, free) : null;
    }

    internal static bool? HasOverride(object? controller)
    {
        if (controller == null) return null;
        try
        {
            var type = controller.GetType();
            if (!Accessors.TryGetValue(type, out var property))
            {
                // interop-783 的该属性在 GuestGroupController 上直接读取委托 backing field。
                // 缺少这项成员与明确读到 null 的含义不同，HUD 或旧快照不能声称无覆盖。
                var candidate = type.GetProperty("ContinueOrderProbabilityCallback", BindingFlags.Public | BindingFlags.Instance);
                property = candidate?.DeclaringType?.FullName == Owner
                    && candidate.PropertyType.FullName == Owner + "+ContinueOrderProbabilityDelegate" ? candidate : null;
                Accessors.Add(type, property);
            }
            return property == null ? null : property.GetValue(controller) != null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
