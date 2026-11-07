using System.Collections;
using System.Reflection;
using MystiaStewardCompanion.Save;
using NightScene.GuestManagementUtility;
using NormalOrder = NightScene.GuestManagementUtility.GuestsManager.NormalOrder;
using SpecialOrder = NightScene.GuestManagementUtility.GuestsManager.SpecialOrder;

/// <summary>
/// 复现共用 OrderBase 手动点单入口同时触发两类捕获器的情形。
/// 直接调用生产 postfix，并检查失败计数、捕获结果及生命周期；夹具不模拟原生动作，
/// 因而这里证明的是捕获适用性与失败保留边界，不等价于实机 Harmony 安装验证。
/// </summary>
internal static class ManualSetterApplicabilityTests
{
    internal static void Run()
    {
        var assertions = 0;
        foreach (var capture in new[] { typeof(NormalOrderRuntimeCapture), typeof(SpecialOrderRuntimeCapture) })
        {
            var kind = capture == typeof(NormalOrderRuntimeCapture)
                ? RuntimeOrderKind.Normal : RuntimeOrderKind.Special;
            var otherKind = kind == RuntimeOrderKind.Normal
                ? RuntimeOrderKind.Special : RuntimeOrderKind.Normal;
            var setter = capture.GetMethod("OnManualControllerOrderSet", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException($"{capture.Name} 的生产 setter postfix 缺失。");
            var failures = capture.GetField("_parseFailures", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new InvalidOperationException($"{capture.Name} 的失败计数缺失。");
            var orders = (IList)(capture.GetField("Orders", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null)
                ?? throw new InvalidOperationException($"{capture.Name} 的捕获集合缺失。"));

            orders.Clear();
            RuntimeOrderTerminalReceiptStore.Clear();
            try
            {
                // 另一已解析类型无论 ManualOrder 为真或假，都不属于本捕获器。
                // 尤其不能把 ParseOrder 因“不适用”返回的 null 解释成 setter 写入失败。
                foreach (var manual in new[] { true, false })
                {
                    var order = Create(otherKind, manual);
                    var controller = new GuestGroupController { CurrentOrder = order };
                    var before = (int)failures.GetValue(null)!;
                    setter.Invoke(null, new object?[] { controller, new object(), order, true });
                    Check((int)failures.GetValue(null)! == before,
                        $"{capture.Name} 把另一已解析类型 {otherKind}（ManualOrder={manual}）误记为解析失败。");
                    Check(orders.Count == 0, $"{capture.Name} 捕获了另一订单类型。");
                    Check(!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                        RuntimeNightBusinessLifecycle.Generation, otherKind, order.Pointer, controller.Pointer, out _),
                        $"{capture.Name} 为另一订单类型建立了生命周期。");
                }

                // 本类型真实的 false 必须继续失败，不能以“未捕获”一概静默忽略。
                var nonManual = Create(kind, false);
                var ownController = new GuestGroupController { CurrentOrder = nonManual };
                var beforeFalse = (int)failures.GetValue(null)!;
                setter.Invoke(null, new object?[] { ownController, new object(), nonManual, true });
                Check((int)failures.GetValue(null)! > beforeFalse,
                    $"{capture.Name} 吞掉了适用类型 ManualOrder=false 的失败。");
                Check(orders.Count == 0, $"{capture.Name} 接受了 ManualOrder=false 的手动订单。");

                // 可识别为 OrderBase 但没有具体 Normal/Special 证据的对象不是“另一类型”。
                // 这条验证防止实现为了消除误报而把所有解析 null 都提前跳过。
                var unresolved = new UnresolvedOrder();
                var unresolvedController = new GuestGroupController { CurrentOrder = unresolved };
                var beforeUnresolved = (int)failures.GetValue(null)!;
                setter.Invoke(null, new object?[] { unresolvedController, new object(), unresolved, true });
                Check((int)failures.GetValue(null)! > beforeUnresolved,
                    $"{capture.Name} 吞掉了无法解析具体类型的失败。");
                Check(orders.Count == 0, $"{capture.Name} 捕获了具体类型无法解析的订单。");

                // null 同样是损坏输入，不能被当作另一合法类型而隐藏。
                var beforeNull = (int)failures.GetValue(null)!;
                setter.Invoke(null, new object?[] { unresolvedController, new object(), null, true });
                Check((int)failures.GetValue(null)! > beforeNull,
                    $"{capture.Name} 吞掉了空订单输入的失败。");

                if (kind == RuntimeOrderKind.Special)
                {
                    // 具体类型已确定，但必需的原始 Tag 字段损坏，仍应由原解析路径报告。
                    var missingTags = new SpecialOrder(null, -1, "", manualOrder: true);
                    var missingController = new GuestGroupController { CurrentOrder = missingTags };
                    var beforeMissing = (int)failures.GetValue(null)!;
                    setter.Invoke(null, new object?[] { missingController, new object(), missingTags, true });
                    Check((int)failures.GetValue(null)! > beforeMissing,
                        "稀客 setter 吞掉了适用类型的原始 Tag 缺损。");
                    Check(orders.Count == 0, "稀客 setter 接受了原始 Tag 缺损的订单。");
                }
            }
            finally
            {
                orders.Clear();
                RuntimeOrderTerminalReceiptStore.Clear();
            }
        }
        Console.WriteLine($"PASS: manual setter applicability and preserved failures ({assertions} assertions).");

        void Check(bool condition, string message)
        {
            assertions++;
            if (!condition) throw new InvalidOperationException(message);
        }
    }

    private static GuestsManager.OrderBase Create(RuntimeOrderKind kind, bool manual) =>
        kind == RuntimeOrderKind.Normal ? new NormalOrder(manual) : new SpecialOrder(17, -1, "", manual);

    /// <summary>保留 OrderBase 形态，但不提供具体类型或 discriminator，模拟解析不完整的输入。</summary>
    private sealed class UnresolvedOrder : GuestsManager.OrderBase
    {
        internal UnresolvedOrder() : base(2, manualOrder: true, freeOrder: false) { }
    }
}
