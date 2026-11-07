using System.Reflection;
using MystiaStewardCompanion.Save;

/// <summary>
/// 直接使用生产捕获变更入口验证精确索引：同桌相同原订单值的不同生命周期不得混用，
/// 版本更新、过期、退场和只读集合所有权均覆盖；原生执行权限仍由既有归属测试验证。
/// </summary>
internal static class LifecycleIndexTests
{
    internal static void Run()
    {
        var originalActive = RuntimeNightBusinessLifecycle.IsActive;
        RuntimeNightBusinessLifecycle.IsActive = true;
        var now = DateTime.UtcNow;
        NormalOrderRuntimeCapture.ClearOrders("index-test");
        SpecialOrderRuntimeCapture.ClearOrders("index-test");
        // 不在索引测试里重新安装 Harmony；只隔离已有重试时钟，生产读取/变更方法不被替换。
        foreach (var type in new[] { typeof(NormalOrderRuntimeCapture), typeof(SpecialOrderRuntimeCapture) })
            type.GetField("_lastAttachAttemptUtc", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, now);
        var normal = new CapturedRuntimeNormalOrder("ptr:a", 1, "same guest", 10, 20, now, now, "fixture")
        { OrderObject = new object(), ControllerObject = new object(), OrderLifecycleSequence = 101 };
        var rare = new CapturedRuntimeSpecialOrder(1, 2000, "same guest", 30, 40, false, false, now, now, "ptr:b", "fixture")
        { OrderObject = new object(), ControllerObject = new object(), OrderLifecycleSequence = 102 };
        try
        {
            Add(typeof(NormalOrderRuntimeCapture), normal);
            Add(typeof(SpecialOrderRuntimeCapture), rare);
            var n = NormalOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6));
            var r = SpecialOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6));
            Check(n.Count == 1 && r.Count == 1, "精确生命周期未命中。");
            Check(ReferenceEquals(n, NormalOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6)))
                && ReferenceEquals(r, SpecialOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6))), "无变更命中重复构造了快照。");
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6)).Count == 0
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6)).Count == 0, "跨kind或未知生命周期回退匹配。");
            Check(((IList<CapturedRuntimeNormalOrder>)n).IsReadOnly && ((IList<CapturedRuntimeSpecialOrder>)r).IsReadOnly, "缓存集合可被调用方改写。");
            // 稳定命中只读版本与时间，不构建LINQ排序或迭代器；预热仅调用纯托管测试夹具。
            for (var i = 0; i < 100; i++)
            {
                NormalOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6));
                SpecialOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6));
            }
            var beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            {
                NormalOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6));
                SpecialOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6));
            }
            Check(GC.GetAllocatedBytesForCurrentThread() == beforeBytes, "稳定精确索引命中产生额外托管分配。");
            Add(typeof(NormalOrderRuntimeCapture), normal with { OrderLifecycleSequence = 103 });
            Add(typeof(SpecialOrderRuntimeCapture), rare with { OrderLifecycleSequence = 104 });
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(101, TimeSpan.FromHours(6)).Count == 0
                && NormalOrderRuntimeCapture.SnapshotForLifecycle(103, TimeSpan.FromHours(6)).Count == 1, "普客ABA保留了旧生命周期。");
            Check(SpecialOrderRuntimeCapture.SnapshotForLifecycle(102, TimeSpan.FromHours(6)).Count == 0
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(104, TimeSpan.FromHours(6)).Count == 1, "稀客ABA保留了旧生命周期。");
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(103, TimeSpan.FromTicks(-1)).Count == 0
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(104, TimeSpan.FromTicks(-1)).Count == 0, "索引忽略时间流逝。");
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(null, TimeSpan.FromHours(6)).Count == 1
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(-1, TimeSpan.FromHours(6)).Count == 1, "兼容请求未保留原快照路径。");
            RuntimeNightBusinessLifecycle.IsActive = false;
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(103, TimeSpan.FromHours(6)).Count == 0
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(104, TimeSpan.FromHours(6)).Count == 0, "非经营期返回旧对象。");
            RuntimeNightBusinessLifecycle.IsActive = true;
            NormalOrderRuntimeCapture.ClearOrders("index-test-end");
            SpecialOrderRuntimeCapture.ClearOrders("index-test-end");
            Check(NormalOrderRuntimeCapture.SnapshotForLifecycle(103, TimeSpan.FromHours(6)).Count == 0
                && SpecialOrderRuntimeCapture.SnapshotForLifecycle(104, TimeSpan.FromHours(6)).Count == 0, "Clear后保留旧索引。");
            Console.WriteLine("PASS: exact lifecycle indexes preserve kind, ABA, age, immutable ownership, compatibility and teardown.");
        }
        finally
        {
            NormalOrderRuntimeCapture.ClearOrders("index-test-finally");
            SpecialOrderRuntimeCapture.ClearOrders("index-test-finally");
            RuntimeNightBusinessLifecycle.IsActive = originalActive;
        }
    }
    private static void Add(Type type, object order) => type.GetMethod("AddOrder", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new[] { order });
    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
}
