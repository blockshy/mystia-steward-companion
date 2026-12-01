using System.Reflection;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 订单和座位视觉在绑定、换代、脉冲和释放时均需要复核 Unity 对象。只缓存精确的
/// m_CachedPtr 成员访问方式；托管包装指针和原生存活值每次重新读取，请求结果不缓存。
/// </summary>
internal static class RuntimeHighlightObjectLifetime
{
    private static readonly Func<UnityEngine.Object, IntPtr>? ReadCachedPointer = BindCachedPointer();

    internal static bool IsLiveUnityObject(object target)
    {
        try
        {
            return ReadCachedPointer != null && target is UnityEngine.Object unityObject
                && RuntimeReflectionUtility.TryReadNativeObjectPointer(unityObject, out _)
                && ReadCachedPointer(unityObject) != IntPtr.Zero;
        }
        catch
        {
            // 回收中的原生对象可能在桥接读取时失效，该次绑定或释放应立即按失效处理。
            return false;
        }
    }

    private static Func<UnityEngine.Object, IntPtr>? BindCachedPointer()
    {
        try
        {
            var property = typeof(UnityEngine.Object).GetProperty("m_CachedPtr",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (property?.PropertyType != typeof(IntPtr) || property.GetMethod is not { IsStatic: false } getter
                || property.GetIndexParameters().Length != 0) return null;
            try
            {
                return (Func<UnityEngine.Object, IntPtr>)getter.CreateDelegate(typeof(Func<UnityEngine.Object, IntPtr>));
            }
            catch
            {
                // 部分互操作包装允许读取但不能建立开放实例委托；复用已验证的成员声明。
                return instance => property.GetValue(instance) is IntPtr pointer ? pointer : IntPtr.Zero;
            }
        }
        catch
        {
            // 缺失精确声明时不能将“有包装地址”误认为 Unity 对象仍活跃。
            return null;
        }
    }
}
