param([Parameter(Mandatory)][string]$GameRoot)
$ErrorActionPreference = 'Stop'

# 直接读取目标安装的程序集元数据和 CIL。此脚本不启动游戏、不执行 interop 包装成员，
# 与托管输入夹具分别检验本机的确切签名和事件行为。
$bep = Join-Path $GameRoot 'BepInEx'
[void][Reflection.Assembly]::LoadFrom((Resolve-Path (Join-Path $bep 'core/Mono.Cecil.dll')).Path)
$opened = @()
$script:checks = 0
function Check([bool]$condition, [string]$message) {
    $script:checks++
    if (-not $condition) { throw $message }
}
function Read-Method($type, [string]$name, [string[]]$parameters = @()) {
    $matchesList = @($type.Methods | Where-Object {
        $_.Name -ceq $name -and ($_.Parameters.ParameterType.FullName -join ',') -ceq ($parameters -join ',')
    })
    Check ($matchesList.Count -eq 1) "缺少唯一的方法 $($type.FullName).$name"
    $matchesList[0]
}
try {
    foreach ($location in 'interop/Assembly-CSharp', 'interop/Unity.InputSystem', 'interop/UnityEngine.UI',
        'interop/UnityEngine.CoreModule', 'core/Il2CppInterop.HarmonySupport') {
        $opened += [Mono.Cecil.ModuleDefinition]::ReadModule((Resolve-Path (Join-Path $bep ($location + '.dll'))).Path)
    }
    $game, $input, $ui, $core, $harmony = $opened
    $context = $input.GetType('UnityEngine.InputSystem.InputAction/CallbackContext')
    Check ($context.BaseType.FullName -ceq 'Il2CppSystem.ValueType') 'CallbackContext 不再使用 IL2CPP 装箱包装'
    foreach ($pair in @(
        @('NightScene.Input.WorkScenePlayerInputGenerator', 'Interact'),
        @('NightScene.CookingUtility.QTERewardManager', 'TryOpenRemotePanel')
    )) {
        $method = Read-Method ($game.GetType($pair[0])) $pair[1] @($context.FullName)
        Check ($method.ReturnType.FullName -ceq 'System.Void' -and $method.Body.Instructions.Operand.Name -ccontains 'il2cpp_object_unbox') '游戏动作参数拆箱方式发生变化'
    }
    foreach ($entry in @(
        @($context, 'get_control', 'UnityEngine.InputSystem.InputControl'),
        @(($input.GetType('UnityEngine.InputSystem.InputControl')), 'get_device', 'UnityEngine.InputSystem.InputDevice'),
        @(($input.GetType('UnityEngine.InputSystem.Mouse')), 'get_leftButton', 'UnityEngine.InputSystem.Controls.ButtonControl'),
        @(($input.GetType('UnityEngine.InputSystem.Controls.ButtonControl')), 'get_isPressed', 'System.Boolean'),
        @(($input.GetType('UnityEngine.InputSystem.Pointer')), 'get_position', 'UnityEngine.InputSystem.Controls.Vector2Control')
    )) {
        Check ((Read-Method $entry[0] $entry[1]).ReturnType.FullName -ceq $entry[2]) "设备成员发生变化：$($entry[1])"
    }
    $vector = $input.GetType('UnityEngine.InputSystem.Controls.Vector2Control')
    Check ($vector.BaseType.GenericArguments[0].FullName -ceq 'UnityEngine.Vector2') '坐标不再使用 UnityEngine.Vector2'
    $read = Read-Method ($input.GetType('UnityEngine.InputSystem.InputControl`1')) 'ReadValue'
    Check ($read.ReturnType.IsGenericParameter) 'ReadValue 不再返回控件的泛型参数'
    $convert = $harmony.GetType('Il2CppInterop.HarmonySupport.Il2CppDetourMethodPatcher').Methods |
        Where-Object Name -ceq 'EmitConvertArgumentToManaged'
    Check ($convert.Body.Instructions.Operand -ccontains 'il2cpp_value_box') '本机 Harmony trampoline 无包装原生值类型参数的路径'
    $trigger = $ui.GetType('UnityEngine.EventSystems.EventTrigger')
    foreach ($name in 'OnPointerDown', 'OnDrag', 'OnPointerUp') {
        [void](Read-Method $trigger $name 'UnityEngine.EventSystems.PointerEventData')
    }
    $entry = $ui.GetType('UnityEngine.EventSystems.EventTrigger/Entry')
    Check ($entry.Properties.Name -ccontains 'eventID' -and $entry.Properties.Name -ccontains 'callback') 'EventTrigger.Entry 缺少可填充的事件字段'
    $action = $core.GetType('UnityEngine.Events.UnityAction`1')
    Check (@($action.Methods | Where-Object { $_.Name -ceq 'op_Implicit' -and $_.Parameters[0].ParameterType.FullName -like 'System.Action*' }).Count -eq 1) 'UnityAction 无法从托管委托构造'
    Write-Output "PASS: $script:checks native input metadata/CIL checks; no game or interop methods executed."
}
finally {
    foreach ($module in $opened) { $module.Dispose() }
}
