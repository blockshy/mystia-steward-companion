using System.Collections.Concurrent;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using static MystiaStewardCompanion.Save.RuntimeHighlightObjectLifetime;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// Owns one private visual overlay per exact rare/normal target HUD card.
/// </summary>
internal static class RuntimeOrderHighlightService
{
    private const string OrderingElementTypeName = "NightScene.UI.GuestManagementUtility.OrderingElement";
    private const string OrderControllerTypeName = "Night.UI.HUD.Ordering.OrderController";
    private const string OrderBaseTypeName = "NightScene.GuestManagementUtility.GuestsManager+OrderBase";
    private const string ImageTypeName = "UnityEngine.UI.Image";
    private const string DeskLabelTypeName = "TMPro.TextMeshProUGUI";
    private const string RectTransformTypeName = "UnityEngine.RectTransform";
    private const string CanvasRendererTypeName = "UnityEngine.CanvasRenderer";
    private const string LayoutGroupTypeName = "UnityEngine.UI.LayoutGroup";
    private const string RectMaskTypeName = "UnityEngine.UI.RectMask2D";
    private const string Il2CppActionTypeName = "Il2CppSystem.Action";
    private const int MaxTrackedElements = 64;
    private const int MaxWarningLogs = 4;
    private const int MaxVisualFailureLength = 512;
    private const float RetryIntervalSeconds = 0.5f;
    private const float HealthCheckIntervalSeconds = 0.25f;
    private static readonly TimeSpan AttachRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureMaxAge = TimeSpan.FromHours(6);
    private static readonly object PatchRoot = new();
    private static readonly object DesiredRoot = new();
    private static readonly object VisualRoot = new();
    private static readonly HashSet<string> PatchedMethods = new(StringComparer.Ordinal);
    private static readonly Dictionary<nint, RegisteredElement> RegisteredElements = new();
    private static readonly RuntimeInactiveVisualSweep InactiveElementSweep = new(HealthCheckIntervalSeconds);
    private static readonly ConcurrentDictionary<Type, ImageAccessors> ImageAccessorCache = new();
    private static readonly string[] RequiredPatchKeys =
    {
        PatchKey(OrderingElementTypeName, "Initialize", 5),
        PatchKey(OrderControllerTypeName, "CreateOrderingElement", 1),
        PatchKey(OrderingElementTypeName, "Out", 0),
        PatchKey(OrderingElementTypeName, "DestroySelf", 0),
    };

    private static Harmony? _harmony;
    private static ManualLogSource? _log;
    private static DateTime _lastAttachAttemptUtc = DateTime.MinValue;
    private static long _firstCoveredBusinessGeneration = long.MaxValue;
    private static PropertyInfo? _activeOrderProperty;
    private static PropertyInfo? _deskCodeProperty;
    private static PropertyInfo? _currentBorderImageProperty;
    private static PropertyInfo? _deskLabelProperty;
    private static Type? _rectTransformType;
    private static Type? _canvasRendererType;
    private static Type? _layoutGroupType;
    private static Type? _rectMaskType;
    private static PropertyInfo? _maskEnabled, _maskPadding, _maskSoftness;
    // 只保存 IL2CPP 元数据中的类型身份。每个真实模板、私有子图仍在使用前核验对象存活与地址。
    private sealed record NativeImageClasses(nint Rect, nint Renderer, nint Image);
    private static NativeImageClasses? _imageClasses;
    private static RuntimeUiTargetSetSnapshot _desiredTargetSet = RuntimeUiTargetSetSnapshot.Disabled;
    private static long _appliedTargetGeneration;
    private static bool _suspended = true;
    private static string _suspendReason = "night business inactive";
    private static readonly Dictionary<string, ActiveOrderVisual> ActiveVisuals = new();
    // 自有空裁剪容器仅有一个，没有父节点、图像或订单身份。下一次获准后从当前游戏
    // 重新解析订单和模板才把它挂到 HUD；非主线程退出只标记，主线程负责释放。
    private static GameObject? _preparedClipper;
    private static long _preparedClipperSession;
    private static bool _discardPreparedClipper;
    private static readonly Dictionary<string, float> NextAttemptAt = new();
    private static string _state = "disabled";
    private static string _lastFailure = "";
    // 与累计 _visualErrors 保持相同的进程生命周期，只保留最近一次失败的分类和有界文本。
    // 成功帧仍会清空当前 _lastFailure，但不能抹去已经发生过的视觉失败证据；Suspend、
    // Resume、Abandon、Dispose 也不重置本字段，便于退场后排查。进程重启才从空记录开始。
    // 不保存异常、Unity 包装或历史队列，不新增日志和主线程对象读取。
    private static string _lastVisualFailure = "";
    private static long _registrationCallbacks;
    private static long _teardownCallbacks;
    private static long _createdVisuals;
    private static long _destroyErrors;
    private static long _bindingErrors;
    private static long _visualErrors;
    private static int _warningLogs;

    public static string Status
    {
        get
        {
            string hookStatus;
            lock (PatchRoot)
            {
                var missing = RequiredPatchKeys.Count(key => !PatchedMethods.Contains(key));
                hookStatus = $"hooks={RequiredPatchKeys.Length - missing}/{RequiredPatchKeys.Length}; firstCoveredGeneration={(_firstCoveredBusinessGeneration == long.MaxValue ? "pending" : _firstCoveredBusinessGeneration)}";
            }

            var desired = Volatile.Read(ref _desiredTargetSet);
            lock (VisualRoot)
            {
                var active = string.Join(",", ActiveVisuals
                    .OrderBy(pair => pair.Key)
                    .Select(pair => $"{pair.Key}:target:{pair.Value.TargetSetGeneration}/order:{FormatPointer(pair.Value.OrderPointer)}"));
                return $"{_state}; {hookStatus}; desired={desired.Generation}/session:{desired.SessionGeneration}/targets:{desired.Targets.Count}; applied={_appliedTargetGeneration}; tracked={RegisteredElements.Count}; active={active}; suspended={_suspended}; callbacks=registered:{_registrationCallbacks},teardown:{_teardownCallbacks}; visuals=created:{_createdVisuals},destroyErrors:{_destroyErrors}; errors=binding:{_bindingErrors},visual:{_visualErrors}; warnings={_warningLogs}/{MaxWarningLogs}; lastFailure={NormalizeStatus(_lastFailure)}; lastVisualFailure={(_lastVisualFailure.Length == 0 ? "none" : _lastVisualFailure)}";
            }
        }
    }

    public static void Attach(ManualLogSource log)
    {
        _log = log;
        TryAttach(force: true);
    }

    /// <summary>
    /// Publishes managed target state. Unity objects are only reconciled later on the main thread.
    /// </summary>
    public static void UpdateTargets(RuntimeUiTargetSetSnapshot targetSet)
    {
        ArgumentNullException.ThrowIfNull(targetSet);
        lock (DesiredRoot)
        {
            Volatile.Write(ref _desiredTargetSet, targetSet);
        }
    }

    public static void Tick()
    {
        try
        {
            TickCore();
        }
        catch (Exception ex)
        {
            NoteVisualError($"main-thread reconcile failed: {ex.GetBaseException().Message}");
        }
    }

    private static void TickCore()
    {
        TryAttach(force: false);
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        var desired = Volatile.Read(ref _desiredTargetSet);
        lock (VisualRoot)
        {
            if (_preparedClipper is not null && Environment.CurrentManagedThreadId == lifecycle.ThreadId
                && (_discardPreparedClipper || _preparedClipperSession != lifecycle.Generation))
                ReleasePreparedClipperLocked();
            if (_suspended)
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Order);
                return;
            }
            if (Environment.CurrentManagedThreadId != lifecycle.ThreadId)
            {
                _state = "waiting for Unity main thread";
                return;
            }

            if (_appliedTargetGeneration != desired.Generation)
            {
                ReconcileTargetSetChangeLocked(desired);
                _appliedTargetGeneration = desired.Generation;
            }

            var orderTargets = desired.OrderHighlightTargets;
            var desiredEnabled = lifecycle.IsActive
                && desired.SessionGeneration == lifecycle.Generation
                && orderTargets.Count > 0
                && IsBusinessReady(lifecycle.Generation);
            if (!desiredEnabled)
            {
                RuntimeVisualWorkBudget.Cancel(RuntimeVisualWorkBudget.Owner.Order);
                DestroyAllActiveVisualsLocked();
                _state = orderTargets.Count == 0
                    ? "disabled"
                    : !lifecycle.IsActive
                        ? "waiting: night business inactive"
                        : desired.SessionGeneration != lifecycle.Generation
                            ? "waiting: target belongs to a different night-business session"
                            : "waiting: exact OrderingElement hooks did not cover this business session";
                return;
            }

            var now = Time.realtimeSinceStartup;
            // 未显示高亮的注册元素不需要逐帧跨 IL2CPP 反射读取 ActiveOrder；每 250ms
            // 清理一次即可。正在显示的元素仍在下面每帧校验，绑定候选也保留即时核验。
            // 先清理再着色，保证重绑或代次失效的对象不会多获得一帧脉冲颜色。
            if (InactiveElementSweep.IsDue(now, desired.Generation, desired.SessionGeneration))
                PruneInactiveElementsLocked();
            foreach (var (kind, active) in ActiveVisuals.ToList())
            {
                if (!desired.TryGetTarget(kind, out var target)
                    || !target.OrderHighlightEnabled
                    || !HasSameVisualOrderIdentity(active.Target, target)
                    || active.SessionGeneration != desired.SessionGeneration)
                {
                    DestroyActiveVisualLocked(kind);
                    NextAttemptAt[kind] = 0f;
                    continue;
                }

                if (!TryValidateRegisteredElementLocked(active.Element, out var identityFailure))
                {
                    RemoveRegisteredElementLocked(active.Element.ElementPointer, destroyActiveVisual: true);
                    // 与完整健康检查使用同一重试门闩，保留这次真实失效原因，避免同帧
                    // 再尝试绑定后用“没有候选”覆盖诊断。新建/退出 Hook 仍会清除该门闩。
                    NextAttemptAt[kind] = now + RetryIntervalSeconds;
                    SetFailureLocked($"{kind} active identity invalid: {identityFailure}");
                    continue;
                }

                if (now >= active.NextHealthCheckAt)
                {
                    if (!TryValidateActiveVisualLocked(active, target, out var healthFailure))
                    {
                        DestroyActiveVisualLocked(kind);
                        NextAttemptAt[kind] = now + RetryIntervalSeconds;
                        SetFailureLocked($"{kind} active visual invalid: {healthFailure}");
                        continue;
                    }

                    active.NextHealthCheckAt = now + HealthCheckIntervalSeconds;
                }

                if (TryApplyColorLocked(active, desired.Palette, out var pulseFailure)) continue;

                RecordVisualFailureLocked("color-update", $"{kind}: {pulseFailure}");
                DestroyActiveVisualLocked(kind);
                NextAttemptAt[kind] = now + RetryIntervalSeconds;
                SetFailureLocked($"{kind} color update failed: {pulseFailure}");
            }

            var resolved = new List<ResolvedTargetElement>();
            foreach (var target in orderTargets)
            {
                if (ActiveVisuals.ContainsKey(target.IdentityKey)
                    || NextAttemptAt.TryGetValue(target.IdentityKey, out var retryAt) && now < retryAt)
                {
                    continue;
                }

                if (!TryResolveTargetElementLocked(
                        target,
                        desired.SessionGeneration,
                        out var registration,
                        out var binding,
                        out var resolutionFailure))
                {
                    NextAttemptAt[target.IdentityKey] = now + RetryIntervalSeconds;
                    SetFailureLocked($"{target.IdentityKey}: {resolutionFailure}");
                    continue;
                }

                resolved.Add(new ResolvedTargetElement(target, registration, binding));
            }

            var conflictingKinds = new HashSet<string>();
            foreach (var candidate in resolved)
            {
                foreach (var active in ActiveVisuals.Values.Where(active =>
                             active.Target.IdentityKey != candidate.Target.IdentityKey
                             && active.OrderPointer == candidate.Binding.OrderPointer))
                {
                    conflictingKinds.Add(candidate.Target.IdentityKey);
                    conflictingKinds.Add(active.Target.IdentityKey);
                }
                foreach (var other in resolved.Where(other =>
                             other.Target.IdentityKey != candidate.Target.IdentityKey
                             && other.Binding.OrderPointer == candidate.Binding.OrderPointer))
                {
                    conflictingKinds.Add(candidate.Target.IdentityKey);
                    conflictingKinds.Add(other.Target.IdentityKey);
                }
            }
            foreach (var kind in conflictingKinds)
            {
                DestroyActiveVisualLocked(kind);
                NextAttemptAt[kind] = now + RetryIntervalSeconds;
                SetFailureLocked($"{kind}: exact native order is claimed by both target kinds");
            }

            foreach (var candidate in resolved.Where(candidate => !conflictingKinds.Contains(candidate.Target.IdentityKey)))
            {
                // 身份冲突撤回和当前注册绑定均已完成；分帧只延迟自有节点创建，不保留
                // 本次解析的游戏包装。下一Tick必须重新解析最新目标和精确原生订单。
                if (!RuntimeVisualWorkBudget.TryTake(RuntimeVisualWorkBudget.Owner.Order)) continue;
                using var createScope = RuntimePerformanceDiagnostics.MeasureStage("ui.order.create");
                if (!TryCreateActiveVisualLocked(
                        desired,
                        candidate.Target,
                        candidate.Registration,
                        candidate.Binding,
                        out var creationFailure))
                {
                    RecordVisualFailureLocked("create", $"{candidate.Target.IdentityKey}: {creationFailure}");
                    NextAttemptAt[candidate.Target.IdentityKey] = now + RetryIntervalSeconds;
                    SetFailureLocked($"{candidate.Target.IdentityKey}: {creationFailure}");
                }
            }

            var latest = Volatile.Read(ref _desiredTargetSet);
            if (latest.Generation != desired.Generation) return;
            if (ActiveVisuals.Count > 0)
            {
                _state = $"active:{ActiveVisuals.Count}/{orderTargets.Count}";
                if (ActiveVisuals.Count == orderTargets.Count) _lastFailure = "";
            }
        }
    }

    public static void Suspend(string reason)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        lock (VisualRoot)
        {
            _suspended = true;
            _suspendReason = NormalizeReason(reason);
            if (Environment.CurrentManagedThreadId == lifecycle.ThreadId)
            {
                DestroyAllActiveVisualsLocked();
            }
            else
            {
                AbandonAllActiveVisualsLocked();
            }
            RegisteredElements.Clear();
            NextAttemptAt.Clear();
            _state = HasOrderHighlightTargets(Volatile.Read(ref _desiredTargetSet))
                ? $"suspended: {_suspendReason}"
                : "disabled";
        }
    }

    public static void Resume(string reason)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        lock (VisualRoot)
        {
            if (Environment.CurrentManagedThreadId == lifecycle.ThreadId)
            {
                DestroyAllActiveVisualsLocked();
            }
            else
            {
                AbandonAllActiveVisualsLocked();
            }
            RegisteredElements.Clear();
            _suspended = false;
            _suspendReason = NormalizeReason(reason);
            NextAttemptAt.Clear();
            _state = HasOrderHighlightTargets(Volatile.Read(ref _desiredTargetSet))
                ? "waiting for exact HUD order element"
                : "disabled";
        }
    }

    /// <summary>
    /// Drops wrappers after native scene destruction without dereferencing them.
    /// </summary>
    public static void Abandon(string reason)
    {
        lock (VisualRoot)
        {
            AbandonAllActiveVisualsLocked();
            RegisteredElements.Clear();
            _suspended = true;
            _suspendReason = NormalizeReason(reason);
            NextAttemptAt.Clear();
            _state = $"abandoned: {_suspendReason}";
        }
    }

    public static void Dispose(string reason)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        lock (VisualRoot)
        {
            if (Environment.CurrentManagedThreadId == lifecycle.ThreadId)
            {
                DestroyAllActiveVisualsLocked();
            }
            else
            {
                AbandonAllActiveVisualsLocked();
            }
            RegisteredElements.Clear();
            _suspended = true;
            _suspendReason = NormalizeReason(reason);
            NextAttemptAt.Clear();
            _state = $"disposed: {_suspendReason}";
        }
    }

    private static void TryAttach(bool force)
    {
        lock (PatchRoot)
        {
            if (!force && DateTime.UtcNow - _lastAttachAttemptUtc < AttachRetryInterval) return;
            if (RequiredPatchKeys.All(PatchedMethods.Contains)) return;
            _lastAttachAttemptUtc = DateTime.UtcNow;
        }

        try
        {
            var elementType = RuntimeReflectionUtility.FindType(OrderingElementTypeName);
            var controllerType = RuntimeReflectionUtility.FindType(OrderControllerTypeName);
            if (elementType == null || controllerType == null)
            {
                if (force) TryLogWarning("Runtime order highlight is waiting for exact OrderingElement and OrderController types.");
                return;
            }

            if (!TryResolveExactElementMembers(elementType, out var activeOrder, out var currentBorder, out var memberFailure))
            {
                SetAttachFailure(memberFailure, force);
                return;
            }
            if (!TryResolveExactOrderMembers(activeOrder.PropertyType, out var deskCode, out memberFailure))
            {
                SetAttachFailure(memberFailure, force);
                return;
            }
            // 原生 Initialize(0x544400)只把 deskCode+1 写入此精确字段；不能用文字或对象名称搜桌号。
            var deskLabel = elementType.GetProperty("text",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (deskLabel?.PropertyType.FullName != DeskLabelTypeName
                || deskLabel.GetMethod?.IsStatic != false || deskLabel.GetIndexParameters().Length != 0)
            {
                SetAttachFailure("OrderingElement.text does not match the verified desk label declaration", force);
                return;
            }
            var rectTransformType = typeof(RectTransform);
            var canvasRendererType = RuntimeReflectionUtility.FindType(CanvasRendererTypeName);
            var layoutGroupType = currentBorder.PropertyType.Assembly.GetType(LayoutGroupTypeName, throwOnError: false);
            var rectMaskType = currentBorder.PropertyType.Assembly.GetType(RectMaskTypeName, throwOnError: false);
            if (!IsExactComponentType(rectTransformType, RectTransformTypeName)
                || !IsExactComponentType(canvasRendererType, CanvasRendererTypeName)
                || !IsExactComponentType(layoutGroupType, LayoutGroupTypeName)
                || !IsExactComponentType(rectMaskType, RectMaskTypeName))
            {
                SetAttachFailure("Unity UI visual component types do not match the verified Component declarations", force);
                return;
            }

            // 这里只展开已核验声明的托管成员，不创建图像或读取游戏对象。首次目标不用枚举
            // Image 的所有重载；如果当前具体实例意外使用其他包装类型，仍按其类型独立检查。
            _ = GetImageAccessors(currentBorder.PropertyType);
            _harmony ??= new Harmony("com.tyukki.mystia-steward-companion.runtime-order-highlight");
            var patchedNow = new List<string>();
            var failures = new List<string>();
            TryPatchInitialize(_harmony, elementType, patchedNow, failures);
            TryPatchCreateOrderingElement(
                _harmony,
                controllerType,
                elementType,
                activeOrder.PropertyType,
                patchedNow,
                failures);
            TryPatchTeardown(_harmony, elementType, "Out", patchedNow, failures);
            TryPatchTeardown(_harmony, elementType, "DestroySelf", patchedNow, failures);

            lock (PatchRoot)
            {
                _activeOrderProperty = activeOrder;
                _deskCodeProperty = deskCode;
                _currentBorderImageProperty = currentBorder;
                _deskLabelProperty = deskLabel;
                _rectTransformType = rectTransformType;
                _canvasRendererType = canvasRendererType;
                _layoutGroupType = layoutGroupType;
                _rectMaskType = rectMaskType;
                // 预取元数据；每次仍读真实遮罩的启用、留白与柔边，外部修改后即可撤销。
                _maskEnabled = rectMaskType!.GetProperty("enabled");
                _maskPadding = rectMaskType.GetProperty("padding");
                _maskSoftness = rectMaskType.GetProperty("softness");
                if (_firstCoveredBusinessGeneration == long.MaxValue
                    && RequiredPatchKeys.All(PatchedMethods.Contains))
                {
                    _firstCoveredBusinessGeneration = checked(RuntimeNightBusinessLifecycle.Generation + 1);
                }
            }

            if (patchedNow.Count > 0)
            {
                _log?.LogInfo($"Runtime order highlight patched: {string.Join(", ", patchedNow)}.");
            }
            if (failures.Count > 0 && force)
            {
                TryLogWarning($"Runtime order highlight exact hooks are incomplete: {string.Join(" | ", failures.Take(4))}.");
            }
        }
        catch (Exception ex)
        {
            SetAttachFailure(ex.GetBaseException().Message, force);
        }
    }

    private static bool TryResolveExactOrderMembers(
        Type orderBaseType,
        out PropertyInfo deskCode,
        out string failure)
    {
        deskCode = null!;
        if (orderBaseType.FullName != OrderBaseTypeName)
        {
            failure = "OrderingElement.ActiveOrder is not the verified OrderBase type";
            return false;
        }

        var exactDeskCode = orderBaseType.GetProperty(
            "DeskCode",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (exactDeskCode?.PropertyType != typeof(int)
            || exactDeskCode.GetMethod?.IsStatic != false
            || exactDeskCode.SetMethod != null
            || exactDeskCode.GetIndexParameters().Length != 0)
        {
            failure = "OrderBase.DeskCode does not match the verified Int32 declaration";
            return false;
        }

        deskCode = exactDeskCode;
        failure = "";
        return true;
    }

    private static bool IsExactComponentType(Type? type, string expectedFullName)
    {
        return type?.FullName == expectedFullName && typeof(Component).IsAssignableFrom(type);
    }

    private static bool TryResolveExactElementMembers(
        Type elementType,
        out PropertyInfo activeOrder,
        out PropertyInfo currentBorder,
        out string failure)
    {
        activeOrder = null!;
        currentBorder = null!;
        var exactActiveOrder = elementType.GetProperty(
            "ActiveOrder",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (exactActiveOrder?.PropertyType.FullName != OrderBaseTypeName
            || exactActiveOrder.GetMethod?.IsStatic != false
            || exactActiveOrder.GetIndexParameters().Length != 0)
        {
            failure = "OrderingElement.ActiveOrder does not match the verified OrderBase declaration";
            return false;
        }

        var exactCurrentBorder = elementType.GetProperty(
            "borderStyleImageForCurrent",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (exactCurrentBorder?.PropertyType.FullName != ImageTypeName
            || exactCurrentBorder.GetMethod?.IsStatic != false
            || exactCurrentBorder.GetIndexParameters().Length != 0)
        {
            failure = "OrderingElement.borderStyleImageForCurrent does not match UnityEngine.UI.Image";
            return false;
        }

        activeOrder = exactActiveOrder;
        currentBorder = exactCurrentBorder;
        failure = "";
        return true;
    }

    private static void TryPatchInitialize(
        Harmony harmony,
        Type elementType,
        ICollection<string> patchedNow,
        ICollection<string> failures)
    {
        var key = PatchKey(OrderingElementTypeName, "Initialize", 5);
        lock (PatchRoot)
        {
            if (PatchedMethods.Contains(key)) return;
        }

        var target = elementType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SingleOrDefault(IsExactInitialize);
        var prefix = typeof(RuntimeOrderHighlightService).GetMethod(
            nameof(BeforeElementInitialize),
            BindingFlags.NonPublic | BindingFlags.Static);
        if (target == null || prefix == null)
        {
            failures.Add(key);
            return;
        }

        harmony.Patch(
            target,
            prefix: new HarmonyMethod(prefix) { priority = Priority.First });
        lock (PatchRoot) PatchedMethods.Add(key);
        patchedNow.Add(key);
    }

    private static void TryPatchCreateOrderingElement(
        Harmony harmony,
        Type controllerType,
        Type elementType,
        Type orderBaseType,
        ICollection<string> patchedNow,
        ICollection<string> failures)
    {
        var key = PatchKey(OrderControllerTypeName, "CreateOrderingElement", 1);
        lock (PatchRoot)
        {
            if (PatchedMethods.Contains(key)) return;
        }

        var matches = controllerType
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.Name == "CreateOrderingElement"
                && method.ReturnType == elementType
                && !method.IsGenericMethod
                && method.GetParameters() is var parameters
                && parameters.Length == 1
                && parameters[0].ParameterType == orderBaseType)
            .ToArray();
        var postfix = typeof(RuntimeOrderHighlightService).GetMethod(
            nameof(AfterElementCreated),
            BindingFlags.NonPublic | BindingFlags.Static);
        if (matches.Length != 1 || postfix == null)
        {
            failures.Add(key);
            return;
        }

        harmony.Patch(
            matches[0],
            postfix: new HarmonyMethod(postfix) { priority = Priority.Last });
        lock (PatchRoot) PatchedMethods.Add(key);
        patchedNow.Add(key);
    }

    private static void TryPatchTeardown(
        Harmony harmony,
        Type elementType,
        string methodName,
        ICollection<string> patchedNow,
        ICollection<string> failures)
    {
        var key = PatchKey(OrderingElementTypeName, methodName, 0);
        lock (PatchRoot)
        {
            if (PatchedMethods.Contains(key)) return;
        }

        var matches = elementType
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(method => method.Name == methodName
                && method.ReturnType == typeof(void)
                && !method.IsGenericMethod
                && method.GetParameters().Length == 0)
            .ToArray();
        var prefix = typeof(RuntimeOrderHighlightService).GetMethod(
            nameof(BeforeElementTeardown),
            BindingFlags.NonPublic | BindingFlags.Static);
        if (matches.Length != 1 || prefix == null)
        {
            failures.Add(key);
            return;
        }

        harmony.Patch(
            matches[0],
            prefix: new HarmonyMethod(prefix) { priority = Priority.First });
        lock (PatchRoot) PatchedMethods.Add(key);
        patchedNow.Add(key);
    }

    private static bool IsExactInitialize(MethodInfo method)
    {
        if (method.Name != "Initialize"
            || method.ReturnType != typeof(void)
            || method.IsGenericMethod)
        {
            return false;
        }

        var parameters = method.GetParameters();
        return parameters.Length == 5
            && parameters[0].ParameterType.FullName == OrderBaseTypeName
            && parameters[1].ParameterType == typeof(Transform)
            && parameters[2].ParameterType == typeof(int)
            && parameters[3].ParameterType == typeof(Sprite)
            && parameters[4].ParameterType.FullName == Il2CppActionTypeName;
    }

    private static void BeforeElementInitialize(object __instance)
    {
        TryRemoveElement(__instance, "Initialize/rebind");
    }

    private static void AfterElementCreated(object? __result, object __0)
    {
        if (!RuntimeNightBusinessLifecycle.IsActive) return;

        try
        {
            var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            if (Environment.CurrentManagedThreadId != lifecycle.ThreadId
                || !IsBusinessReady(lifecycle.Generation)
                || __result == null
                || !RuntimeReflectionUtility.TryReadNativeObjectPointer(__result, out var elementPointer)
                || !RuntimeReflectionUtility.TryReadNativeObjectPointer(__0, out var argumentOrderPointer))
            {
                return;
            }

            PropertyInfo? activeOrderProperty;
            PropertyInfo? deskCodeProperty;
            lock (PatchRoot)
            {
                activeOrderProperty = _activeOrderProperty;
                deskCodeProperty = _deskCodeProperty;
            }
            var activeOrder = activeOrderProperty?.GetValue(__result);
            if (activeOrder == null
                || !RuntimeReflectionUtility.TryReadNativeObjectPointer(activeOrder, out var activeOrderPointer)
                || activeOrderPointer != argumentOrderPointer)
            {
                NoteBindingError("CreateOrderingElement did not return the exact ActiveOrder pointer");
                return;
            }

            if (deskCodeProperty?.GetValue(__0) is not int deskCode || deskCode < 0)
            {
                NoteBindingError("CreateOrderingElement order has no valid exact DeskCode");
                return;
            }

            lock (VisualRoot)
            {
                if (_suspended) return;
                RemoveRegisteredElementLocked(elementPointer, destroyActiveVisual: true);
                RegisteredElements[elementPointer] = new RegisteredElement(
                    __result,
                    elementPointer,
                    activeOrderPointer,
                    deskCode,
                    lifecycle.Generation,
                    Time.realtimeSinceStartup);
                _registrationCallbacks++;
                while (RegisteredElements.Count > MaxTrackedElements)
                {
                    var oldest = RegisteredElements.Values
                        .OrderBy(item => item.RegisteredAt)
                        .First();
                    RemoveRegisteredElementLocked(oldest.ElementPointer, destroyActiveVisual: true);
                }
                NextAttemptAt.Clear();
            }
        }
        catch (Exception ex)
        {
            NoteBindingError($"CreateOrderingElement callback failed: {ex.GetBaseException().Message}");
        }
    }

    private static void BeforeElementTeardown(object __instance)
    {
        TryRemoveElement(__instance, "teardown");
    }

    private static void TryRemoveElement(object instance, string source)
    {
        try
        {
            if (!RuntimeReflectionUtility.TryReadNativeObjectPointer(instance, out var elementPointer)) return;
            var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            lock (VisualRoot)
            {
                _teardownCallbacks++;
                if (Environment.CurrentManagedThreadId == lifecycle.ThreadId)
                {
                    RemoveRegisteredElementLocked(elementPointer, destroyActiveVisual: true);
                }
                else
                {
                    RemoveRegisteredElementLocked(elementPointer, destroyActiveVisual: false);
                }
                NextAttemptAt.Clear();
            }
        }
        catch (Exception ex)
        {
            NoteBindingError($"{source} callback failed: {ex.GetBaseException().Message}");
        }
    }

    private static bool TryResolveTargetElementLocked(
        RuntimeUiTargetSnapshot target,
        long sessionGeneration,
        out RegisteredElement registration,
        out RuntimeUiTargetOrderBinding binding,
        out string failure)
    {
        registration = null!;
        binding = default;
        if (!RuntimeUiTargetOrderResolver.TryResolveCurrentCapture(
                target,
                CaptureMaxAge,
                out var resolved,
                out failure)
            || resolved == null)
        {
            if (string.IsNullOrEmpty(failure)) failure = "target capture has no exact runtime binding";
            return false;
        }
        binding = resolved.Value;

        var matches = new List<RegisteredElement>();
        foreach (var candidate in RegisteredElements.Values)
        {
            if (candidate.BusinessGeneration != sessionGeneration
                || candidate.DeskCode != target.DeskCode
                || candidate.OrderPointer != binding.OrderPointer)
            {
                continue;
            }

            if (TryValidateRegisteredElementLocked(candidate, out _)) matches.Add(candidate);
        }

        if (matches.Count != 1)
        {
            failure = $"exact native order matched {matches.Count} registered HUD elements";
            return false;
        }

        registration = matches[0];
        failure = "";
        return true;
    }

    /// <summary>
    /// 将与原单无关的 RectMask2D 容器、Image 成员绑定与真实模板实例化拆到不同公平许可。
    /// 源实例、父级、几何及当前目标每次均从游戏重新取得，空壳不能代表原生显示许可。
    /// </summary>
    private static bool TryCreateActiveVisualLocked(
        RuntimeUiTargetSetSnapshot targetSet,
        RuntimeUiTargetSnapshot target,
        RegisteredElement registration,
        RuntimeUiTargetOrderBinding binding,
        out string failure)
    {
        var clipper = _preparedClipper;
        _preparedClipper = null;
        try
        {
            if (clipper == null || !IsLiveUnityObject(clipper))
            {
                using (RuntimePerformanceDiagnostics.MeasureStage("ui.order.prepareShell"))
                {
                    Type? rectType, maskType, imageType;
                    lock (PatchRoot)
                    {
                        rectType = _rectTransformType;
                        maskType = _rectMaskType;
                        imageType = _currentBorderImageProperty?.PropertyType;
                    }
                    if (rectType == null || maskType == null || imageType == null
                        || !GetImageAccessors(imageType).IsExact || !TryPrepareImageClasses(rectType, imageType))
                    {
                        failure = "verified order body clipper or Image accessors are unavailable";
                        return false;
                    }
                    var componentTypes = new Il2CppReferenceArray<Il2CppSystem.Type>(2);
                    componentTypes[0] = Il2CppType.From(rectType);
                    componentTypes[1] = Il2CppType.From(maskType);
                    clipper = new GameObject("MystiaStewardCompanion.TargetOrderHighlight", componentTypes);
                    if (clipper == null || !IsLiveUnityObject(clipper))
                    {
                        failure = "failed to create the private order body clipper";
                        return false;
                    }
                    clipper.SetActive(false);
                }
                if (RuntimeVisualWorkBudget.IsFrameBudgetActive)
                {
                    _preparedClipper = clipper;
                    _preparedClipperSession = targetSet.SessionGeneration;
                    clipper = null;
                    failure = "";
                    return true;
                }
            }

            using var timing = RuntimePerformanceDiagnostics.MeasureStage("ui.order.bindShell");
            if (!TryBindActiveVisualLocked(clipper, targetSet, target, registration, binding, out failure))
                return false;
            // 只有最终目标原子复核和登记成功后，活动视觉才取得壳及其子图的所有权。
            clipper = null;
            return true;
        }
        catch (Exception ex)
        {
            failure = ex.GetBaseException().Message;
            return false;
        }
        finally
        {
            if (clipper != null) SafeDestroyOverlay(clipper);
        }
    }

    private static bool TryBindActiveVisualLocked(
        GameObject clone,
        RuntimeUiTargetSetSnapshot targetSet,
        RuntimeUiTargetSnapshot target,
        RegisteredElement registration,
        RuntimeUiTargetOrderBinding binding,
        out string failure)
    {
        // 父计时在调用方包住首次编译；四个子项各自跨过独立方法调用，包含其首次 JIT。
        // 所有游戏包装都只存在于同一个同步主线程调用栈，不能用上个许可的模板提交新目标。
        var classes = _imageClasses;
        if (classes == null)
        {
            failure = "exact native image component classes are unavailable";
            return false;
        }
        GameObject sourceObject;
        Transform sourceTransform, parent;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.order.source"))
        {
            if (!TryReadBindingSource(registration, classes, out sourceObject, out sourceTransform, out parent, out failure))
                return false;
        }
        GameObject imageObject;
        Component image;
        ImageAccessors accessors;
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.order.clone"))
        {
            if (!TryCreateBindingImage(clone, sourceObject, sourceTransform, parent, classes,
                    out imageObject, out image, out accessors, out failure)) return false;
        }
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.order.geometry"))
        {
            if (!TryConstrainOverlayToBody(registration, clone, image, out failure)) return false;
        }
        using (RuntimePerformanceDiagnostics.MeasureStage("ui.order.activate"))
            return TryActivateBinding(clone, imageObject, image, accessors, targetSet, target, registration, binding, out failure);
    }

    /// <summary>只接受当前订单、当前已登记的 HUD 及其精确背景；来源不参与跨帧缓存。</summary>
    private static bool TryReadBindingSource(RegisteredElement registration, NativeImageClasses classes,
        out GameObject sourceObject, out Transform sourceTransform, out Transform parent, out string failure)
    {
        sourceObject = null!;
        sourceTransform = parent = null!;
        if (!TryValidateRegisteredElementLocked(registration, out failure)) return false;
        PropertyInfo? borderProperty;
        Type? layoutGroupType;
        lock (PatchRoot)
        {
            borderProperty = _currentBorderImageProperty;
            layoutGroupType = _layoutGroupType;
        }
        if (borderProperty == null
            || layoutGroupType == null)
        {
            failure = "verified current-order visual declarations are unavailable";
            return false;
        }

        var sourceImage = borderProperty.GetValue(registration.Element);
        if (sourceImage is not Component sourceImageComponent
            || !IsLiveUnityObject(sourceImageComponent))
        {
            failure = "current-order border image is unavailable";
            return false;
        }

        if (registration.Element is not Component elementComponent
            || !IsLiveUnityObject(elementComponent))
        {
            failure = "registered OrderingElement component is unavailable";
            return false;
        }

        sourceObject = sourceImageComponent.gameObject;
        sourceTransform = sourceImageComponent.transform;
        var elementTransform = elementComponent.transform;
        if (sourceObject == null
            || sourceTransform == null
            || elementTransform == null
            || !IsLiveUnityObject(sourceObject)
            || !IsLiveUnityObject(sourceTransform)
            || !IsLiveUnityObject(elementTransform)
            || !sourceTransform.IsChildOf(elementTransform))
        {
            failure = "current-order border image is not owned by the registered OrderingElement";
            return false;
        }

        if (!HasExactSafeImageComponents(
                sourceObject,
                sourceTransform,
                sourceImageComponent,
                classes,
                out _,
                out failure))
        {
            return false;
        }

        parent = sourceTransform.parent!;
        if (parent == null || !IsLiveUnityObject(parent))
        {
            failure = "current-order border parent is unavailable";
            return false;
        }
        if (!HasNoNativeLayoutGroup(parent, layoutGroupType, out failure)) return false;
        return true;
    }

    /// <summary>在已核验来源下建立私有子图；任一步失败，都由外层统一释放整棵私有节点。</summary>
    private static bool TryCreateBindingImage(GameObject clone, GameObject sourceObject, Transform sourceTransform,
        Transform parent, NativeImageClasses classes, out GameObject imageObject, out Component image,
        out ImageAccessors imageAccessors, out string failure)
    {
        image = null!;
        imageAccessors = null!;
        // 原背景是九宫格，缩小它会把桌号形状重新排到正文顶部。独立矩形裁剪容器
        // 只截取正文；其子图保留原尺寸、位置和九宫格纹理，不重新压缩原图。
        clone.layer = sourceObject.layer;
        var cloneTransform = clone.transform;
        cloneTransform.SetParent(parent, false);
        cloneTransform.localPosition = sourceTransform.localPosition;
        cloneTransform.localRotation = sourceTransform.localRotation;
        cloneTransform.localScale = Vector3.one;
        cloneTransform.SetSiblingIndex(Math.Min(sourceTransform.GetSiblingIndex() + 1, parent.childCount - 1));
        imageObject = UnityEngine.Object.Instantiate(sourceObject, cloneTransform);
        imageObject.name = "MystiaStewardCompanion.TargetOrderHighlight.Image";
        // 同一次枚举同时验证三种精确原生 class，并取得原生 Image 对应的 Component。
        // IL2CPP 的通用枚举可能返回基类包装；此处先核验原生身份再转换托管视图。
        if (!HasExactSafeImageComponents(imageObject, imageObject.transform, null, classes,
                out var candidate, out var cloneShapeFailure))
        {
            failure = $"cloned order border failed exact native shape verification: {cloneShapeFailure}";
            return false;
        }
        var cast = RuntimeReflectionUtility.TryCastRuntimeObject(candidate, ImageTypeName);
        if (cast is not Component clonedImage || !IsLiveUnityObject(clonedImage)
            || clonedImage.Pointer != candidate!.Pointer)
        {
            failure = "cloned order border has no exact UnityEngine.UI.Image";
            return false;
        }
        image = clonedImage;
        imageAccessors = GetImageAccessors(clonedImage.GetType());
        if (!imageAccessors.IsExact)
        {
            failure = "cloned order border Image accessors do not match the verified declarations";
            return false;
        }
        imageAccessors.SetRaycastTarget!(clonedImage, false);
        imageAccessors.SetMaskable!(clonedImage, true);
        imageAccessors.SetEnabled!(clonedImage, true);
        failure = "";
        return true;
    }

    /// <summary>仅对已裁剪完成的私有节点启用渲染，最后一次核对业务代次和完整目标后登记。</summary>
    private static bool TryActivateBinding(GameObject clone, GameObject imageObject, Component clonedImage,
        ImageAccessors imageAccessors, RuntimeUiTargetSetSnapshot targetSet, RuntimeUiTargetSnapshot target,
        RegisteredElement registration, RuntimeUiTargetOrderBinding binding, out string failure)
    {
        imageObject.SetActive(true);
        clone.SetActive(true);
        if (!clone.activeInHierarchy
            || !imageAccessors.GetEnabled!(clonedImage)
            || imageAccessors.GetSprite!(clonedImage) is not Sprite sprite
            || !IsLiveUnityObject(sprite))
        {
            failure = "cloned order border is not renderable";
            return false;
        }

        var color = RuntimeTargetHighlightStyle.BuildOrderHighlightColor(
            target.Claim,
            targetSet.Palette,
            Time.realtimeSinceStartup);
        imageAccessors.SetColor!(clonedImage, color);
        lock (DesiredRoot)
        {
            var latest = Volatile.Read(ref _desiredTargetSet);
            if (latest.Generation != targetSet.Generation
                || !latest.TryGetTarget(target.IdentityKey, out var latestTarget)
                || !latestTarget.HasSameValues(target))
            {
                failure = "target changed while creating order visual";
                return false;
            }

            // 颜色已经写入私有 Image。连同所有权一起登记，避免下一次稳定帧再次写相同颜色
            // 并触发 Unity 重新生成 UI 网格；随后目标或调色板改变仍走原有即时写色路径。
            ActiveVisuals[target.IdentityKey] = new ActiveOrderVisual(
                targetSet.Generation,
                targetSet.SessionGeneration,
                target,
                clone,
                clonedImage,
                imageAccessors,
                registration,
                binding,
                Time.realtimeSinceStartup + HealthCheckIntervalSeconds) { LastAppliedColor = color };
            _createdVisuals++;
        }
        failure = "";
        return true;
    }

    private static bool TryValidateActiveVisualLocked(
        ActiveOrderVisual active,
        RuntimeUiTargetSnapshot target,
        out string failure)
    {
        if (!IsLiveUnityObject(active.Overlay)
            || !IsLiveUnityObject(active.Image)
            || !active.Overlay.activeInHierarchy
            || active.ImageAccessors.GetEnabled?.Invoke(active.Image) is not true)
        {
            failure = "private order border image is unavailable or inactive";
            return false;
        }

        if (!TryValidateRegisteredElementLocked(active.Element, out failure)) return false;
        if (!RuntimeUiTargetOrderResolver.TryResolveCurrentCapture(
                target,
                CaptureMaxAge,
                out var binding,
                out failure)
            || binding == null
            || binding.Value.OrderPointer != active.OrderPointer
            || binding.Value.ControllerPointer != active.ControllerPointer
            || binding.Value.OrderLifecycleSequence != active.OrderLifecycleSequence)
        {
            if (string.IsNullOrEmpty(failure)) failure = "active capture no longer owns the highlighted order";
            return false;
        }

        // 字号/模板尺寸可能在原卡复用后改变，健康检查重新读取精确桌号区域；不累积裁剪量。
        return TryConstrainOverlayToBody(active.Element, active.Overlay, (Component)active.Image, out failure);
    }

    /// <summary>
    /// 只缩小Mod自有矩形裁剪容器，把上沿限制在原生桌号RectTransform的下沿。
    /// Work订单模板的背景与text是同父级的独立节点；背景覆盖整张卡片，不能整张染色。
    /// 用实时矩形和锚点计算正文，不使用桌号内容、对象名、固定像素或材质替换。
    /// 原生当前边框会以scale=0隐藏（ChangeBorderStyle），因此只读取其逻辑rect/位置，
    /// 不能用它的世界矩阵反算坐标；覆盖层始终沿既有规则保持单位缩放。
    /// </summary>
    private static bool TryConstrainOverlayToBody(RegisteredElement registration, GameObject overlay,
        Component image, out string failure)
    {
        failure = "";
        try
        {
            PropertyInfo? borderProperty, labelProperty;
            lock (PatchRoot) { borderProperty = _currentBorderImageProperty; labelProperty = _deskLabelProperty; }
            if (borderProperty?.GetValue(registration.Element) is not Component border
                || labelProperty?.GetValue(registration.Element) is not Component label
                || registration.Element is not Component element
                || !IsLiveUnityObject(border) || !IsLiveUnityObject(label))
            {
                failure = "exact order body/desk label is unavailable";
                return false;
            }
            var source = RuntimeReflectionUtility.TryCastRuntimeObject(border.transform, RectTransformTypeName) as RectTransform;
            var header = RuntimeReflectionUtility.TryCastRuntimeObject(label.transform, RectTransformTypeName) as RectTransform;
            var body = RuntimeReflectionUtility.TryCastRuntimeObject(overlay.transform, RectTransformTypeName) as RectTransform;
            var picture = RuntimeReflectionUtility.TryCastRuntimeObject(image.transform, RectTransformTypeName) as RectTransform;
            var parent = source?.parent;
            var elementTransform = element.transform;
            if (source == null || header == null || body == null
                || picture == null || !IsLiveUnityObject(picture)
                || !IsLiveUnityObject(source) || !IsLiveUnityObject(header) || !IsLiveUnityObject(body)
                || !source.IsChildOf(elementTransform) || !header.IsChildOf(elementTransform)
                || parent == null || parent.Pointer == IntPtr.Zero
                || header.parent?.Pointer != parent.Pointer || body.parent?.Pointer != parent.Pointer
                || source.Pointer == header.Pointer
                || !source.localRotation.Equals(Quaternion.identity) || !header.localRotation.Equals(Quaternion.identity))
            {
                failure = "order body and desk label do not share the verified axis-aligned parent";
                return false;
            }
            if (!TryValidateBodyClipper(overlay, image, out failure)) return false;
            var sourceRect = source.rect;
            var headerRect = header.rect;
            var sourcePosition = source.localPosition;
            var headerScaleY = header.localScale.y;
            var headerBottom = header.localPosition.y + headerRect.yMin * headerScaleY;
            var bottom = sourcePosition.y + sourceRect.yMin;
            var top = sourcePosition.y + sourceRect.yMax;
            var removed = top - headerBottom;
            if (!float.IsFinite(headerBottom) || !float.IsFinite(bottom) || !float.IsFinite(top)
                || !float.IsFinite(sourceRect.width) || sourceRect.width <= 0
                || !float.IsFinite(headerScaleY) || headerScaleY <= 0
                || headerRect.height <= 0 || removed <= 0 || headerBottom <= bottom)
            {
                failure = "order body/desk label bounds are incomplete or do not form a header";
                return false;
            }
            // 保留原图宽度、底边和锚点；仅私有裁剪容器的高度/中心改变。每次从source计算，
            // 可在字号或卡片尺寸变化后恢复正确高度，且不改变原背景、桌号或用户输入区域。
            // 各 Unity 属性通过 interop 调用；仅在本次同步计算内复用数值。下一次健康检查
            // 重新读取来源，而不是把上次尺寸或锚点当作当前游戏布局。
            var sourceSize = source.sizeDelta;
            var sourceAnchor = source.anchoredPosition;
            var pivot = source.pivot;
            var anchorMin = source.anchorMin;
            var anchorMax = source.anchorMax;
            var size = new Vector2(sourceSize.x, sourceSize.y - removed);
            var position = new Vector2(sourceAnchor.x, sourceAnchor.y - removed * pivot.y);
            if (!body.anchorMin.Equals(anchorMin)) body.anchorMin = anchorMin;
            if (!body.anchorMax.Equals(anchorMax)) body.anchorMax = anchorMax;
            if (!body.pivot.Equals(pivot)) body.pivot = pivot;
            if (!body.sizeDelta.Equals(size)) body.sizeDelta = size;
            if (!body.anchoredPosition.Equals(position)) body.anchoredPosition = position;
            // 子图始终使用背景的实际 rect，保持拉伸布局与九宫格纹理。位置取自设置完毕的容器。
            var bodyPivot = body.pivot;
            if (!picture.anchorMin.Equals(bodyPivot)) picture.anchorMin = bodyPivot;
            if (!picture.anchorMax.Equals(bodyPivot)) picture.anchorMax = bodyPivot;
            if (!picture.pivot.Equals(pivot)) picture.pivot = pivot;
            var bodyPosition = body.localPosition;
            var fullSize = new Vector2(sourceRect.width, sourceRect.height);
            var fullPosition = new Vector3(sourcePosition.x - bodyPosition.x,
                sourcePosition.y - bodyPosition.y, sourcePosition.z - bodyPosition.z);
            if (!picture.sizeDelta.Equals(fullSize)) picture.sizeDelta = fullSize;
            if (!picture.localPosition.Equals(fullPosition)) picture.localPosition = fullPosition;
            if (!picture.localScale.Equals(Vector3.one)) picture.localScale = Vector3.one;
            if (!picture.localRotation.Equals(Quaternion.identity)) picture.localRotation = Quaternion.identity;
            return true;
        }
        catch (Exception ex)
        {
            failure = "order body bounds failed: " + ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// 容器只包含RectTransform和原生RectMask2D；它不复制Image、文字或交互行为。
    /// 子图必须仍受此唯一私有容器约束，失配时撤回整组，避免留下未裁剪的桌号纹理。
    /// 原生RectMask2D会与祖先裁剪范围相交，不修改或扩大游戏既有裁剪区。
    /// </summary>
    private static bool TryValidateBodyClipper(GameObject overlay, Component image, out string failure)
    {
        Type? maskType;
        PropertyInfo? enabledProperty, paddingProperty, softnessProperty;
        lock (PatchRoot)
        {
            maskType = _rectMaskType;
            enabledProperty = _maskEnabled;
            paddingProperty = _maskPadding;
            softnessProperty = _maskSoftness;
        }
        var maskObject = maskType == null ? null : overlay.GetComponent(Il2CppType.From(maskType));
        var mask = RuntimeReflectionUtility.TryCastRuntimeObject(maskObject, RectMaskTypeName);
        var body = overlay.transform;
        var picture = image.transform;
        var accessors = GetImageAccessors(image.GetType());
        if (mask is not Component component || !IsLiveUnityObject(component)
            || enabledProperty?.GetValue(mask) is not true
            || paddingProperty?.GetValue(mask) is not Vector4 padding || !padding.Equals(new Vector4(0, 0, 0, 0))
            || softnessProperty?.GetValue(mask) is not Vector2Int softness || !softness.Equals(new Vector2Int(0, 0))
            || overlay.GetComponents<Component>().Length != 2 || body.childCount != 1
            || !body.localScale.Equals(Vector3.one) || !body.localRotation.Equals(Quaternion.identity)
            || body.Pointer == IntPtr.Zero || picture.parent?.Pointer != body.Pointer || picture.childCount != 0
            || accessors.GetRaycastTarget?.Invoke(image) is not false
            || accessors.GetMaskable?.Invoke(image) is not true)
        {
            failure = "private order body clipper no longer owns the exact maskable image";
            return false;
        }
        failure = "";
        return true;
    }

    private static bool TryValidateRegisteredElementLocked(
        RegisteredElement registration,
        out string failure)
    {
        if (!RegisteredElements.TryGetValue(registration.ElementPointer, out var current)
            || !ReferenceEquals(current, registration)
            || !IsLiveUnityObject(registration.Element))
        {
            failure = "registered OrderingElement is stale";
            return false;
        }

        PropertyInfo? activeOrderProperty;
        lock (PatchRoot) activeOrderProperty = _activeOrderProperty;
        try
        {
            var activeOrder = activeOrderProperty?.GetValue(registration.Element);
            if (activeOrder == null
                || !RuntimeReflectionUtility.TryReadNativeObjectPointer(activeOrder, out var activeOrderPointer)
                || activeOrderPointer != registration.OrderPointer)
            {
                failure = "OrderingElement.ActiveOrder was rebound";
                return false;
            }
        }
        catch (Exception ex)
        {
            failure = $"OrderingElement.ActiveOrder read failed: {ex.GetBaseException().Message}";
            return false;
        }

        failure = "";
        return true;
    }

    private static bool TryApplyColorLocked(
        ActiveOrderVisual active,
        RuntimeTargetHighlightPalette palette,
        out string failure)
    {
        try
        {
            if (active.ImageAccessors.SetColor == null)
            {
                failure = "active Image color setter is unavailable";
                return false;
            }

            var color = RuntimeTargetHighlightStyle.BuildOrderHighlightColor(
                active.Target.Claim,
                palette,
                Time.realtimeSinceStartup);
            // 固定颜色在绝大多数帧不变，避免每帧跨IL2CPP反射写色并重复使UI网格变脏。
            if (active.LastAppliedColor.HasValue && active.LastAppliedColor.Value.Equals(color))
            { failure = ""; return true; }
            active.ImageAccessors.SetColor(active.Image, color);
            active.LastAppliedColor = color;
            failure = "";
            return true;
        }
        catch (Exception ex)
        {
            failure = ex.GetBaseException().Message;
            return false;
        }
    }

    /// <summary>
    /// 一次枚举核验叶节点的三种原生组件。Transform、来源 Image 必须与已知地址相同，第三个
    /// 必须是精确 CanvasRenderer。基类包装不影响 IL2CPP 元数据中的实际 class。不会根据
    /// 托管类型或名称放行派生组件，也不按三种类型重复执行 GetComponent 和指针反射。
    /// </summary>
    private static bool HasExactSafeImageComponents(GameObject sourceObject, Transform sourceTransform,
        Component? sourceImage, NativeImageClasses classes, out Component? image, out string failure)
    {
        image = null;
        if (sourceTransform.childCount != 0)
        {
            failure = $"current-order border has {sourceTransform.childCount} child objects instead of a leaf-only visual shape";
            return false;
        }
        var components = sourceObject.GetComponents<Component>();
        if (components.Length != 3)
        {
            failure = $"current-order border has {components.Length} components instead of the exact visual-only shape";
            return false;
        }
        var transformPointer = sourceTransform.Pointer;
        var imagePointer = sourceImage?.Pointer ?? IntPtr.Zero;
        if (transformPointer == IntPtr.Zero || (sourceImage != null && imagePointer == IntPtr.Zero))
        {
            failure = "current-order border has no exact live native Transform/Image identity";
            return false;
        }
        bool hasRect = false, hasRenderer = false;
        for (var i = 0; i < components.Length; i++)
        {
            var component = components[i];
            if (!IsLiveUnityObject(component) || component.Pointer == IntPtr.Zero)
            {
                failure = $"current-order border component {i} has no live native identity";
                return false;
            }
            var pointer = component.Pointer;
            var nativeClass = IL2CPP.il2cpp_object_get_class(pointer);
            if (nativeClass == classes.Rect && pointer == transformPointer && !hasRect)
                hasRect = true;
            else if (nativeClass == classes.Renderer && !hasRenderer)
                hasRenderer = true;
            else if (nativeClass == classes.Image && (sourceImage == null || pointer == imagePointer) && image == null)
                image = component;
            else if (pointer == imagePointer && nativeClass != classes.Image)
            {
                failure = "current-order border native component is not the exact UnityEngine.UI.Image class";
                return false;
            }
            // 多余、未知、重复项都占用三个固定槽中的一个。末尾必须集齐三种不同 class，
            // 因此遇到这些项后缺少的正确组件一定被拒绝，保留可诊断的具体缺项名称。
        }
        if (!hasRect || !hasRenderer || image == null)
        {
            var missing = !hasRect ? RectTransformTypeName : !hasRenderer ? CanvasRendererTypeName : ImageTypeName;
            failure = $"current-order border has no exact live native {missing}";
            return false;
        }
        failure = "";
        return true;
    }

    /// <summary>只在真实主线程创建许可内取得精确 class，成功后复用元数据；未就绪允许后续重试。</summary>
    private static bool TryPrepareImageClasses(Type rectType, Type imageType)
    {
        if (_imageClasses != null) return true;
        Type? rendererType;
        lock (PatchRoot) rendererType = _canvasRendererType;
        if (rendererType == null) return false;
        var rect = Il2CppClassPointerStore.GetNativeClassPointer(rectType);
        var renderer = Il2CppClassPointerStore.GetNativeClassPointer(rendererType);
        var image = Il2CppClassPointerStore.GetNativeClassPointer(imageType);
        if (rect == IntPtr.Zero || renderer == IntPtr.Zero || image == IntPtr.Zero
            || rect == renderer || rect == image || renderer == image)
            return false;
        _imageClasses = new NativeImageClasses(rect, renderer, image);
        return true;
    }

    private static bool HasNoNativeLayoutGroup(
        Transform parent,
        Type layoutGroupType,
        out string failure)
    {
        try
        {
            var layoutGroup = parent.gameObject.GetComponent(Il2CppType.From(layoutGroupType));
            if (layoutGroup != null)
            {
                if (!IsLiveUnityObject(layoutGroup)
                    || !RuntimeReflectionUtility.TryReadNativeObjectPointer(layoutGroup, out _))
                {
                    failure = "current-order border parent returned an unavailable UnityEngine.UI.LayoutGroup";
                    return false;
                }

                failure = "current-order border parent is managed by UnityEngine.UI.LayoutGroup";
                return false;
            }

            failure = "";
            return true;
        }
        catch (Exception ex)
        {
            failure = $"current-order border parent layout inspection failed: {ex.GetBaseException().Message}";
            return false;
        }
    }

    private static ImageAccessors GetImageAccessors(Type imageType)
    {
        return ImageAccessorCache.GetOrAdd(imageType, static type =>
        {
            // UI.Image 来自游戏加载的程序集。只在声明审核时关闭泛型并建立开放实例委托，
            // 不持有任何场景对象。首单与逐帧健康检查直接传入当前已验证的具体 Image。
            var factory = typeof(RuntimeOrderHighlightService).GetMethod(nameof(BindImageAccessors),
                BindingFlags.NonPublic | BindingFlags.Static)!;
            return (ImageAccessors)factory.MakeGenericMethod(type).Invoke(null, null)!;
        });
    }

    private static ImageAccessors BindImageAccessors<TImage>() where TImage : Component
    {
        var type = typeof(TImage);
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var getSprite = SingleMethod(methods, "get_sprite", Type.EmptyTypes, expectedReturnTypeName: "UnityEngine.Sprite");
        var setColor = SingleMethod(methods, "set_color", new[] { typeof(Color) }, expectedReturnTypeName: "System.Void");
        var setRaycastTarget = SingleMethod(methods, "set_raycastTarget", new[] { typeof(bool) }, expectedReturnTypeName: "System.Void");
        var getRaycastTarget = SingleMethod(methods, "get_raycastTarget", Type.EmptyTypes, expectedReturnTypeName: "System.Boolean");
        var getEnabled = SingleMethod(methods, "get_enabled", Type.EmptyTypes, expectedReturnTypeName: "System.Boolean");
        var setEnabled = SingleMethod(methods, "set_enabled", new[] { typeof(bool) }, expectedReturnTypeName: "System.Void");
        var getMaskable = SingleMethod(methods, "get_maskable", Type.EmptyTypes, expectedReturnTypeName: "System.Boolean");
        var setMaskable = SingleMethod(methods, "set_maskable", new[] { typeof(bool) }, expectedReturnTypeName: "System.Void");
        return new ImageAccessors(Get<Sprite>(getSprite), Set<Color>(setColor), Set<bool>(setRaycastTarget),
            Get<bool>(getEnabled), Set<bool>(setEnabled), Get<bool>(getMaskable), Set<bool>(setMaskable),
            Get<bool>(getRaycastTarget));

        // 已核验同名唯一成员和完整签名。极少数运行环境若无法建立开放委托，仍用同一个
        // 已检查的 MethodInfo 调用；不可换用近似类型、动态成员名或基于 UI 属性猜测身份。
        static Func<Component, TValue>? Get<TValue>(MethodInfo? method)
        {
            if (method == null) return null;
            if (Delegate.CreateDelegate(typeof(Func<TImage, TValue>), method, false) is Func<TImage, TValue> getter)
                return image => getter((TImage)image);
            return image => (TValue)method.Invoke(image, null)!;
        }
        static Action<Component, TValue>? Set<TValue>(MethodInfo? method)
        {
            if (method == null) return null;
            if (Delegate.CreateDelegate(typeof(Action<TImage, TValue>), method, false) is Action<TImage, TValue> setter)
                return (image, value) => setter((TImage)image, value);
            return (image, value) => method.Invoke(image, new object?[] { value });
        }
    }

    private static MethodInfo? SingleMethod(
        IEnumerable<MethodInfo> methods,
        string name,
        IReadOnlyList<Type> parameterTypes,
        string expectedReturnTypeName)
    {
        var matches = methods.Where(method =>
        {
            if (method.Name != name
                || method.IsGenericMethod
                || method.ReturnType.FullName != expectedReturnTypeName)
            {
                return false;
            }

            var parameters = method.GetParameters();
            if (parameters.Length != parameterTypes.Count) return false;
            for (var index = 0; index < parameters.Length; index += 1)
            {
                if (parameters[index].ParameterType != parameterTypes[index]) return false;
            }
            return true;
        }).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static void PruneInactiveElementsLocked()
    {
        // 活动项由 Tick 的逐帧路径独立核验、撤销并记录失效原因；批量维护不能先移除它，
        // 否则虽已销毁旧视觉，却会跳过该原因和重试门闩，让诊断退化为“没有候选”。
        foreach (var registration in RegisteredElements.Values.ToList())
        {
            if (ActiveVisuals.Values.Any(active => ReferenceEquals(registration, active.Element))) continue;
            if (TryValidateRegisteredElementLocked(registration, out _)) continue;
            RemoveRegisteredElementLocked(registration.ElementPointer, destroyActiveVisual: true);
        }
    }

    private static void RemoveRegisteredElementLocked(nint pointer, bool destroyActiveVisual)
    {
        if (!RegisteredElements.Remove(pointer, out var removed)) return;
        foreach (var (kind, active) in ActiveVisuals
                     .Where(pair => ReferenceEquals(pair.Value.Element, removed))
                     .ToList())
        {
            if (destroyActiveVisual) DestroyActiveVisualLocked(kind);
            else AbandonActiveVisualLocked(kind);
        }
    }

    private static void ReconcileTargetSetChangeLocked(RuntimeUiTargetSetSnapshot targetSet)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        foreach (var (kind, active) in ActiveVisuals.ToList())
        {
            if (!lifecycle.IsActive
                || lifecycle.Generation != targetSet.SessionGeneration
                || targetSet.SessionGeneration != active.SessionGeneration
                || !targetSet.TryGetTarget(kind, out var target)
                || !target.OrderHighlightEnabled
                || !HasSameVisualOrderIdentity(active.Target, target))
            {
                DestroyActiveVisualLocked(kind);
                NextAttemptAt[kind] = 0f;
                continue;
            }

            // 发布代次变动时，菜品、酒水完成状态或配方修订不影响同一订单边框的几何。
            // 复用前仍立即重新解析唯一 capture，并核对订单/控制器指针与生命周期；
            // 不能只凭相同桌号或旧托管目标保留视觉，也不等下一次 250ms 健康检查。
            if (!TryValidateActiveVisualLocked(active, target, out var identityFailure))
            {
                DestroyActiveVisualLocked(kind);
                NextAttemptAt[kind] = 0f;
                SetFailureLocked($"{kind} target update identity invalid: {identityFailure}");
                continue;
            }

            active.TargetSetGeneration = targetSet.Generation;
            active.Target = target;
        }

        foreach (var kind in NextAttemptAt.Keys.ToList())
        {
            if (!targetSet.TryGetTarget(kind, out var target) || !target.OrderHighlightEnabled)
            {
                NextAttemptAt.Remove(kind);
            }
        }
        foreach (var target in targetSet.Targets.Where(target => target.OrderHighlightEnabled))
        {
            if (!ActiveVisuals.ContainsKey(target.IdentityKey)) NextAttemptAt[target.IdentityKey] = 0f;
        }
    }

    /// <summary>
    /// 比较订单视觉的完整托管身份，不把料理、加料、酒水或颜色的展示变化当成订单重绑。
    /// </summary>
    /// <remarks>
    /// 这里只判断是否有资格进一步复核原生绑定，绝不代替当前 capture/HUD 的指针核验。
    /// 会话代次、权限撤回及 OrderHighlightEnabled 仍由调用方和本比较共同拒绝；
    /// 每帧 HUD ActiveOrder 检查、250ms 完整健康检查及目标变更时的立即完整检查保持独立。
    /// </remarks>
    private static bool HasSameVisualOrderIdentity(RuntimeUiTargetSnapshot previous, RuntimeUiTargetSnapshot current)
    {
        return previous.OrderHighlightEnabled
            && current.OrderHighlightEnabled
            && previous.Kind == current.Kind
            && previous.OrderLifecycleSequence > 0
            && previous.OrderLifecycleSequence == current.OrderLifecycleSequence
            && previous.DeskCode >= 0
            && previous.DeskCode == current.DeskCode
            && previous.OrderTraceId.Length > 0
            && string.Equals(previous.OrderTraceId, current.OrderTraceId, StringComparison.Ordinal)
            && string.Equals(previous.OrderKey, current.OrderKey, StringComparison.Ordinal)
            && (current.Kind == RuntimeUiTargetKind.Rare
                ? current.OrderKey.Length == 0
                : current.Kind == RuntimeUiTargetKind.Normal && current.OrderKey.Length > 0);
    }

    private static bool HasOrderHighlightTargets(RuntimeUiTargetSetSnapshot targetSet)
    {
        return targetSet.Targets.Any(target => target.OrderHighlightEnabled);
    }

    private static void DestroyActiveVisualLocked(string kind)
    {
        if (!ActiveVisuals.Remove(kind, out var active)) return;
        SafeDestroyOverlay(active.Overlay);
    }

    private static void AbandonActiveVisualLocked(string kind)
    {
        ActiveVisuals.Remove(kind);
    }

    private static void ReleasePreparedClipperLocked()
    {
        var clipper = _preparedClipper;
        _preparedClipper = null;
        _discardPreparedClipper = false;
        _preparedClipperSession = 0;
        if (clipper != null) SafeDestroyOverlay(clipper);
    }

    private static void DestroyAllActiveVisualsLocked()
    {
        ReleasePreparedClipperLocked();
        foreach (var kind in ActiveVisuals.Keys.ToList()) DestroyActiveVisualLocked(kind);
    }

    private static void AbandonAllActiveVisualsLocked()
    {
        ActiveVisuals.Clear();
        _discardPreparedClipper = _preparedClipper is not null;
    }

    private static void SafeDestroyOverlay(GameObject overlay)
    {
        try
        {
            if (!IsLiveUnityObject(overlay)) return;
            overlay.SetActive(false);
            UnityEngine.Object.Destroy(overlay);
        }
        catch
        {
            Interlocked.Increment(ref _destroyErrors);
        }
    }

    private static bool IsBusinessReady(long generation)
    {
        lock (PatchRoot)
        {
            return RequiredPatchKeys.All(PatchedMethods.Contains)
                && generation >= _firstCoveredBusinessGeneration;
        }
    }

    private static void SetAttachFailure(string failure, bool log)
    {
        lock (VisualRoot)
        {
            SetFailureLocked($"attach failed: {failure}");
        }
        if (log) TryLogWarning($"Runtime order highlight attach failed: {NormalizeStatus(failure)}");
    }

    private static void SetFailureLocked(string failure)
    {
        _lastFailure = NormalizeStatus(failure);
        _state = $"unavailable: {_lastFailure}";
    }

    private static void NoteBindingError(string failure)
    {
        ManualLogSource? log = null;
        lock (VisualRoot)
        {
            _bindingErrors++;
            _lastFailure = NormalizeStatus(failure);
            if (_warningLogs < MaxWarningLogs)
            {
                _warningLogs++;
                log = _log;
            }
        }
        log?.LogWarning($"Runtime order highlight binding failed: {NormalizeStatus(failure)}");
    }

    private static void NoteVisualError(string failure)
    {
        ManualLogSource? log = null;
        lock (VisualRoot)
        {
            RecordVisualFailureLocked("reconcile", failure);
            DestroyAllActiveVisualsLocked();
            NextAttemptAt.Clear();
            SetFailureLocked(failure);
            if (_warningLogs < MaxWarningLogs)
            {
                _warningLogs++;
                log = _log;
            }
        }
        log?.LogWarning($"Runtime order highlight visual failed: {NormalizeStatus(failure)}");
    }

    /// <summary>
    /// 所有视觉错误计数入口共用的诊断记录；调用方已经持有 VisualRoot。
    /// 只替换一个最长512字符的字符串，分类与原因一起限长并移除换行，避免异常文字破坏
    /// 状态日志结构。当前失败/恢复状态、重试门闩以及视觉创建/销毁顺序仍由原调用方处理。
    /// </summary>
    private static void RecordVisualFailureLocked(string category, string failure)
    {
        _visualErrors++;
        var reason = string.IsNullOrWhiteSpace(failure) ? "none" : failure.Trim().Replace('\r', ' ').Replace('\n', ' ');
        var detail = $"{category}: {reason}";
        _lastVisualFailure = detail.Length <= MaxVisualFailureLength
            ? detail : detail[..(MaxVisualFailureLength - 3)] + "...";
    }

    private static void TryLogWarning(string message)
    {
        try
        {
            _log?.LogWarning(message);
        }
        catch
        {
            // Diagnostics must not affect native callbacks.
        }
    }

    private static string PatchKey(string typeName, string methodName, int parameterCount)
    {
        return $"{typeName}.{methodName}/{parameterCount}";
    }

    private static string NormalizeReason(string reason)
    {
        return string.IsNullOrWhiteSpace(reason) ? "scene unavailable" : reason.Trim();
    }

    private static string NormalizeStatus(string value)
    {
        var normalized = string.IsNullOrWhiteSpace(value) ? "none" : value.Trim();
        return normalized.Length <= 220 ? normalized : normalized[..220] + "...";
    }

    private static string FormatPointer(nint pointer)
    {
        return pointer == 0 ? "none" : $"0x{pointer:x}";
    }

    private sealed class ActiveOrderVisual
    {
        public ActiveOrderVisual(
            long targetSetGeneration,
            long sessionGeneration,
            RuntimeUiTargetSnapshot target,
            GameObject overlay,
            Component image,
            ImageAccessors imageAccessors,
            RegisteredElement element,
            RuntimeUiTargetOrderBinding binding,
            float nextHealthCheckAt)
        {
            TargetSetGeneration = targetSetGeneration;
            SessionGeneration = sessionGeneration;
            Target = target;
            Overlay = overlay;
            Image = image;
            ImageAccessors = imageAccessors;
            Element = element;
            OrderPointer = binding.OrderPointer;
            ControllerPointer = binding.ControllerPointer;
            OrderLifecycleSequence = binding.OrderLifecycleSequence;
            NextHealthCheckAt = nextHealthCheckAt;
        }

        public long TargetSetGeneration { get; set; }
        public long SessionGeneration { get; }
        public RuntimeUiTargetSnapshot Target { get; set; }
        public GameObject Overlay { get; }
        public Component Image { get; }
        public ImageAccessors ImageAccessors { get; }
        public RegisteredElement Element { get; }
        public nint OrderPointer { get; }
        public nint ControllerPointer { get; }
        public long OrderLifecycleSequence { get; }
        public float NextHealthCheckAt { get; set; }
        public Color? LastAppliedColor { get; set; }
    }

    private sealed record ResolvedTargetElement(
        RuntimeUiTargetSnapshot Target,
        RegisteredElement Registration,
        RuntimeUiTargetOrderBinding Binding);

    private sealed record RegisteredElement(
        object Element,
        nint ElementPointer,
        nint OrderPointer,
        int DeskCode,
        long BusinessGeneration,
        float RegisteredAt);

    private sealed record ImageAccessors(
        Func<Component, Sprite>? GetSprite,
        Action<Component, Color>? SetColor,
        Action<Component, bool>? SetRaycastTarget,
        Func<Component, bool>? GetEnabled,
        Action<Component, bool>? SetEnabled,
        Func<Component, bool>? GetMaskable,
        Action<Component, bool>? SetMaskable,
        Func<Component, bool>? GetRaycastTarget)
    {
        public bool IsExact => GetSprite != null
            && SetColor != null
            && SetRaycastTarget != null
            && GetEnabled != null
            && SetEnabled != null
            && GetMaskable != null
            && SetMaskable != null
            && GetRaycastTarget != null;
    }
}
