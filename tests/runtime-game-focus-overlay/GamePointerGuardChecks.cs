using System.Reflection;
using MystiaStewardCompanion.Ui;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;

// 此夹具模拟 #783 的原生对象身份与 CallbackContext 值类型包装，而非模拟全局 Mouse.current。
// Harmony 仅记录实际生产代码请求的两个具体方法和前缀；调用入口后仍由生产桥接完成设备识别和坐标读取。
namespace Il2CppInterop.Runtime.InteropTypes
{
    public class Il2CppObjectBase { public IntPtr Pointer { get; init; } }
}
namespace Il2CppSystem { public class ValueType : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase { } }
namespace UnityEngine.InputSystem
{
    public class InputControl : Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase { public InputDevice device { get; set; } = null!; }
    public class InputDevice : InputControl { }
    public sealed class Mouse : InputDevice
    {
        public ButtonControl leftButton { get; } = new() { Pointer = (IntPtr)100 };
        public Vector2Control position { get; } = new();
    }
    public sealed class InputAction
    {
        public sealed class CallbackContext : Il2CppSystem.ValueType
        {
            public InputControl control { get; init; } = null!;
        }
    }
}
namespace UnityEngine.InputSystem.Controls
{
    public sealed class ButtonControl : InputControl { public bool isPressed { get; set; } }
    public sealed class Vector2Control : InputControl
    {
        public int Reads; public Vector2 Value;
        public Vector2 ReadValue() { Reads++; return Value; }
    }
}
namespace NightScene.Input
{
    internal sealed class WorkScenePlayerInputGenerator { private void Interact(InputAction.CallbackContext _) { } }
}
namespace NightScene.CookingUtility
{
    internal sealed class QTERewardManager { private void TryOpenRemotePanel(InputAction.CallbackContext _) { } }
}
namespace HarmonyLib
{
    internal static class Priority { internal const int First = 800; }
    internal sealed class HarmonyMethod { internal HarmonyMethod(MethodInfo method) => Method = method; internal MethodInfo Method; public int priority; }
    internal sealed class Harmony
    {
        internal static readonly Dictionary<string, MethodInfo> Hooks = new();
        internal Harmony(string id) { }
        internal void Patch(MethodInfo method, HarmonyMethod prefix) => Hooks.Add(method.DeclaringType!.FullName + "." + method.Name, prefix.Method);
        internal void UnpatchSelf() => Hooks.Clear();
    }
}

internal static class GamePointerGuardChecks
{
    internal static int Run(RuntimeGameFocusOverlay window)
    {
        var checks = 0;
        void Check(bool pass, string message)
        {
            if (!pass) throw new InvalidOperationException(message);
            checks++;
        }
        Check(RuntimeFocusGamePointerGuard.TryInstall(message => throw new InvalidOperationException(message)), "原生鼠标桥安装失败");
        var hooks = HarmonyLib.Harmony.Hooks;
        var interact = hooks["NightScene.Input.WorkScenePlayerInputGenerator.Interact"];
        var deliver = hooks["NightScene.CookingUtility.QTERewardManager.TryOpenRemotePanel"];
        Check(hooks.Count == 2 && interact == deliver, "应只拦截已核对的夜间动作");
        bool Permit(MethodInfo method, InputControl control) =>
            (bool)method.Invoke(null, new object[] { new InputAction.CallbackContext { control = control } })!;
        var mouse = new Mouse();
        mouse.leftButton.device = mouse;
        mouse.leftButton.isPressed = true;
        var right = new ButtonControl { Pointer = (IntPtr)101, device = mouse };
        var key = new ButtonControl { Pointer = (IntPtr)102, device = new InputDevice() };
        var leftAlias = new ButtonControl { Pointer = mouse.leftButton.Pointer, device = mouse };
        RuntimeFocusGamePointerGuard.Owner = null;
        Check(Permit(interact, leftAlias) && mouse.position.Reads == 0, "退营业时不应读取鼠标");
        RuntimeFocusGamePointerGuard.Owner = window;
        Check(Permit(interact, key) && Permit(deliver, right) && mouse.position.Reads == 0,
            "键盘、手柄或右键动作应直接放行，即使左键正按住");
        Check(Task.Run(() => Permit(interact, leftAlias)).GetAwaiter().GetResult() && mouse.position.Reads == 0,
            "非 Unity 线程不能读取原生设备");
        mouse.position.Value = new(300, Screen.height - 150);
        Check(Permit(interact, leftAlias), "点击正文应保留原游戏动作");
        // 第二只鼠标可停在把手处；本次动作仍须只读取触发控件所属的那只设备。
        var otherMouse = new Mouse();
        otherMouse.leftButton.device = otherMouse;
        otherMouse.leftButton.isPressed = true;
        otherMouse.position.Value = new(800, 15);
        mouse.position.Value = new(480, Screen.height - 103);
        var firstReads = mouse.position.Reads;
        Check(Permit(interact, otherMouse.leftButton) && mouse.position.Reads == firstReads && otherMouse.position.Reads == 1,
            "使用了另一只鼠标的位置判断当前游戏动作");
        var trigger = Probe.Objects.Single(node => node.name == "FocusWindowHandles").Get<EventTrigger>();
        foreach (var target in new[] { interact, deliver })
        {
            // 两个 CLR 包装可以指向同一个按钮；故意使用带原生同指针的另一实例。第二个动作模拟改绑左键。
            mouse.position.Value = new(480, Screen.height - 103);
            Check(!Permit(target, leftAlias), "UGUI 收到按下之前，把手所在位置的游戏动作也必须被拦截");
            var pointer = new PointerEventData { position = mouse.position.Value, button = PointerEventData.InputButton.Left, pointerId = -1 };
            trigger.Send(EventTriggerType.PointerDown, pointer);
            // 已按住把手时跨出窗口释放，独立游戏动作仍不能抢到释放；右键和键盘继续放行。
            mouse.leftButton.isPressed = false;
            mouse.position.Value = new(50, 12);
            Check(!Permit(target, leftAlias) && Permit(deliver, right) && Permit(interact, key), "拖出窗口的左键与其它输入未正确区分");
            trigger.Send(EventTriggerType.PointerUp, pointer);
            Check(Permit(target, leftAlias), "结束手势后普通鼠标输入仍被吞掉");
            mouse.leftButton.isPressed = true;
        }
        return checks;
    }
}
