using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using MystiaStewardCompanion.Save;
using UnityEngine;

namespace MystiaStewardCompanion.Ui;

/// <summary>
/// 夜间角色交互和远程投掷通过 InputAction.performed 直接执行。真实游戏两者分别默认绑定鼠标左、
/// 右键；玩家还可重新绑定。UGUI 的 PointerDown 到达时，原生角色可能已经收到同一次按下。
/// 因此同时在两个确切的夜间动作入口检查实际触发控件，只为自有把手消费物理左键。
/// </summary>
internal static class RuntimeFocusGamePointerGuard
{
    private const string ContextName = "UnityEngine.InputSystem.InputAction+CallbackContext";
    private const string MouseName = "UnityEngine.InputSystem.Mouse";
    private static Harmony? _harmony;
    private static Accessors? _access;
    private static Action<string>? _warning;
    private static int _unityThread;
    private static bool _attempted;
    internal static bool Available => _access != null;
    internal static RuntimeGameFocusOverlay? Owner { get; set; }

    /// <summary>在启动主线程只安装一次。先核对两个方法和全部设备读取签名；任一项失败只禁用
    /// 游戏内把手。所有 Hook 的目标均是游戏的具体动作，不触及全局输入分发，也无需逐帧读鼠标。</summary>
    internal static bool TryInstall(Action<string>? warning)
    {
        if (_attempted) return Available;
        _attempted = true;
        _unityThread = Environment.CurrentManagedThreadId;
        _warning = warning;
        try
        {
            var context = RequireType(ContextName);
            // #783 将原生 CallbackContext 值类型投影为此包装类。HarmonySupport 在原生到托管
            // 的 trampoline 内对传入的结构体装箱；前缀只调用包装 getter，不自行猜测偏移或解引用。
            if (context.BaseType?.FullName != "Il2CppSystem.ValueType") throw new MissingMemberException(ContextName);
            var control = RequireProperty(context, "control");
            var device = RequireProperty(control.PropertyType, "device");
            var mouse = RequireType(MouseName);
            var left = RequireProperty(mouse, "leftButton");
            var pressed = RequireProperty(left.PropertyType, "isPressed");
            var position = RequireProperty(mouse, "position");
            var read = RequireMethod(position.PropertyType, "ReadValue");
            if (device.PropertyType.FullName != "UnityEngine.InputSystem.InputDevice"
                || !device.PropertyType.IsAssignableFrom(mouse) || !control.PropertyType.IsAssignableFrom(left.PropertyType)
                || pressed.PropertyType != typeof(bool) || read.ReturnType != typeof(Vector2))
                throw new MissingMemberException("鼠标按钮或坐标读取签名不一致");
            var targets = new[]
            {
                RequireMethod(RequireType("NightScene.Input.WorkScenePlayerInputGenerator"), "Interact", context),
                RequireMethod(RequireType("NightScene.CookingUtility.QTERewardManager"), "TryOpenRemotePanel", context),
            };
            if (targets.Any(target => target.ReturnType != typeof(void))) throw new MissingMemberException("夜间鼠标动作返回类型不一致");
            var hook = new HarmonyMethod(typeof(RuntimeFocusGamePointerGuard).GetMethod(nameof(BeforeAction),
                BindingFlags.NonPublic | BindingFlags.Static)!) { priority = Priority.First };
            _harmony = new Harmony("com.tyukki.mystia-steward-companion.focus-window-input");
            foreach (var target in targets) _harmony.Patch(target, prefix: hook);
            _access = new Accessors(control, device, left, pressed, position, read);
            return true;
        }
        catch (Exception error)
        {
            // 已安装的部分前缀在 _access 为空时直接放行，且只撤回本组件自己的补丁。
            RemovePatches();
            warning?.Invoke("游戏内专注把手未启用，夜间鼠标交互绑定失败：" + error.GetBaseException().Message);
            return false;
        }
    }

    /// <summary>优先判断所有者和线程，离开经营后原生动作直接放行。不要用 Mouse.current 或
    /// “左键当前按住”推断触发来源，否则拖动中同时按键盘、手柄或另一只鼠标会误吞游戏操作。</summary>
    private static bool BeforeAction(object __0)
    {
        var owner = Owner;
        var access = _access;
        if (owner == null || access == null || Environment.CurrentManagedThreadId != _unityThread) return true;
        try
        {
            if (access.Control.GetValue(__0) is not Il2CppObjectBase control) return true;
            var mouse = RuntimeReflectionUtility.TryCastRuntimeObject(access.Device.GetValue(control), MouseName);
            if (mouse == null || access.Left.GetValue(mouse) is not Il2CppObjectBase left
                || left.Pointer == IntPtr.Zero || control.Pointer != left.Pointer) return true;
            var pressed = (bool)access.Pressed.GetValue(left)!;
            if (access.Position.GetValue(mouse) is not { } position) return true;
            var point = (Vector2)access.Read.Invoke(position, null)!;
            return !owner.BlocksGameLeftButton(pressed, point.x, point.y);
        }
        catch (Exception error)
        {
            // 原生回调内不能卸载正在执行的补丁。撤回把手资格后放行本次动作，直到插件卸载再清理。
            _access = null;
            _warning?.Invoke("游戏内专注把手已停用，无法核对鼠标来源：" + error.GetBaseException().Message);
            return true;
        }
    }

    private static Type RequireType(string name) => RuntimeReflectionUtility.FindType(name) ?? throw new TypeLoadException(name);
    private static PropertyInfo RequireProperty(Type type, string name) =>
        type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance) is { CanRead: true } member
            ? member : throw new MissingMemberException(type.FullName, name);
    private static MethodInfo RequireMethod(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, parameters, null) ?? throw new MissingMethodException(type.FullName, name);

    private static void RemovePatches()
    {
        try { _harmony?.UnpatchSelf(); }
        catch (Exception error) { _warning?.Invoke("夜间鼠标交互补丁撤回失败：" + error.GetBaseException().Message); }
        _harmony = null;
    }

    /// <summary>仅插件退出时卸载。退营业或关闭专注仅撤回 Owner，避免每次进入经营重新安装补丁。</summary>
    internal static void Uninstall()
    {
        Owner = null; _access = null;
        RemovePatches();
        _warning = null; _attempted = false;
    }

    private sealed record Accessors(PropertyInfo Control, PropertyInfo Device, PropertyInfo Left,
        PropertyInfo Pressed, PropertyInfo Position, MethodInfo Read);
}
