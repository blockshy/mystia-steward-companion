using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 捕获游戏运行时产生的稀客订单，并为本地 API 和自动上菜流程提供可复用的订单快照。
/// </summary>
/// <remarks>
/// 游戏没有稳定的“当前稀客订单列表”公开接口，因此这里通过 Harmony 监听订单与控制器的绑定、清理和状态更新等关键点。
/// 捕获结果只保存在内存中；只有原生绑定成功的订单会进入缓存，后续回调按运行时对象指针更新或移除该绑定。
/// </remarks>
public static class SpecialOrderRuntimeCapture
{
    private const string GuestsManagerTypeName = "NightScene.GuestManagementUtility.GuestsManager";
    private const string GuestGroupControllerTypeName = "NightScene.GuestManagementUtility.GuestGroupController";
    private const string EvaluationResultTypeName =
        "NightScene.GuestManagementUtility.GuestGroupController+EvaluationResult";
    private const string LeaveTypeName =
        "NightScene.GuestManagementUtility.GuestGroupController+LeaveType";
    private const string Il2CppActionGenericTypeName = "Il2CppSystem.Action`1";
    private const string Il2CppActionTypeName = "Il2CppSystem.Action";
    private const string PartnerManagerTypeName = "NightScene.PartnerUtility.PartnerManager";
    private const string OrderChangeContextTypeName =
        "NightScene.PartnerUtility.PartnerManager+OrderChangeContext";
    private const string Il2CppObjectTypeName = "Il2CppSystem.Object";
    // 只保留最近的运行时订单，避免长时间经营或 Hook 异常时诊断缓存无限增长。
    private const int MaxOrders = 32;

    private static readonly object SyncRoot = new();
    private static readonly List<CapturedRuntimeSpecialOrder> Orders = new();
    // 索引只缩小托管候选集合，不构成执行许可；调用方仍须验证原生订单当前归属。
    // 每次捕获变更立即清除引用，避免退场后索引继续持有旧 wrapper。
    private static readonly Dictionary<long, IReadOnlyList<CapturedRuntimeSpecialOrder>> LifecycleIndex = new();
    private static long _indexVersion = -1;
    private static long _indexGeneration = -1;
    private static readonly List<RuntimeParseFailureDiagnostic> RecentParseFailures = new();
    private static readonly HashSet<string> PatchedMethods = new(StringComparer.Ordinal);
    private static readonly string[] RequiredPatchKeys =
    {
        PatchKey(GuestGroupControllerTypeName, "PushToOrder", 1, false),
        PatchKey(GuestsManagerTypeName, "SetManualControllerOrderInternal", 3, false),
        PatchKey(GuestsManagerTypeName, "EvaluateOrder", 3, false),
        PatchKey(GuestsManagerTypeName, "EvaulateManualOrder", 2, false),
        PatchKey(GuestsManagerTypeName, "CleanOrderInfo", 1, false),
        PatchKey(GuestsManagerTypeName, "RemoveFromOrder", 1, false),
        PatchKey(GuestsManagerTypeName, "RepellInternal", 4, false),
        PatchKey(GuestsManagerTypeName, "LeaveFromDesk", 4, false),
    };
    private static readonly string[] ObserverPatchKeys =
    {
        PatchKey(PartnerManagerTypeName, "OnOrderBaseStatusUpdate", 3, false),
        PatchKey(PartnerManagerTypeName, "NotifySystemChanged", 4, false),
    };
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static Harmony? _harmony;
    private static ManualLogSource? _log;
    private static DateTime _lastAttachAttemptUtc = DateTime.MinValue;
    private static string _status = "not attached";
    private static long _firstCoveredBusinessGeneration = long.MaxValue;
    private static int _addCallbacks;
    private static int _removeCallbacks;
    private static int _manualCallbacks;
    private static int _statusCallbacks;
    private static int _capturedOrders;
    private static int _parseFailures;
    private static int _notApplicableCallbacks;
    private static long _changeVersion;
    // 失败或清空可能使事件覆盖不再连续；与逐订单修订分开，供纯值镜像撤销所有旧条目。
    private static long _factEpoch;
    internal static long FactEpoch { get { lock (SyncRoot) return _factEpoch; } }
    private static string _lastCapture = "";
    private static string _lastParseFailure = "";
    private static string _lastNotApplicable = "";
    private static string _lastOrderShape = "";

    /// <summary>
    /// 捕获结果的变更版本号，供快照轮询方判断稀客订单是否需要重新发布。
    /// </summary>
    public static long ChangeVersion
    {
        get
        {
            lock (SyncRoot)
            {
                return _changeVersion;
            }
        }
    }

    /// <summary>
    /// 返回当前 Hook 安装和解析状态，主要用于调试信息与本地 API 诊断。
    /// </summary>
    public static string Status
    {
        get
        {
            lock (SyncRoot)
            {
                return _status.StartsWith("error:", StringComparison.Ordinal)
                    ? _status
                    : BuildStatusLocked();
            }
        }
    }

    public static bool IsBusinessReady
    {
        get
        {
            lock (SyncRoot)
            {
                return RequiredPatchKeys.All(PatchedMethods.Contains)
                    && (!RuntimeNightBusinessLifecycle.IsActive
                        || RuntimeNightBusinessLifecycle.Generation >= _firstCoveredBusinessGeneration);
            }
        }
    }

    /// <summary>
    /// 尝试安装稀客订单相关的 Harmony Patch。
    /// </summary>
    /// <param name="log">用于输出首次安装、等待游戏类型加载或安装失败的 BepInEx 日志。</param>
    public static void Attach(ManualLogSource log)
    {
        _log = log;
        TryAttach(log, true);
    }

    /// <summary>
    /// 重置延迟重试时间，让下一次快照读取可以立刻尝试重新安装 Hook。
    /// </summary>
    public static void ResetAttachRetryDelay()
    {
        lock (SyncRoot)
        {
            _lastAttachAttemptUtc = DateTime.MinValue;
        }
    }

    /// <summary>
    /// 返回最近捕获到且未过期的稀客订单快照。
    /// </summary>
    /// <param name="maxAge">订单最后一次被捕获后允许保留的最长时间。</param>
    /// <returns>按首次捕获时间排序的订单副本，调用方可以安全枚举。</returns>
    /// <remarks>
    /// 读取快照时会顺带触发一次非强制 Attach。这样可以覆盖玩家进入经营场景后游戏类型才加载完成的情况，
    /// 但通过重试间隔避免每轮本地 API 轮询都反复扫描 AppDomain。
    /// </remarks>
    public static IReadOnlyList<CapturedRuntimeSpecialOrder> Snapshot(TimeSpan maxAge)
    {
        if (!RuntimeNightBusinessLifecycle.IsActive) return Array.Empty<CapturedRuntimeSpecialOrder>();

        TryAttach(_log, false);
        var now = DateTime.UtcNow;
        lock (SyncRoot)
        {
            var removed = Orders.RemoveAll(order => now - order.CapturedAt > maxAge);
            if (removed > 0)
            {
                MarkChangedLocked();
                _lastCapture = $"expired: count={removed}";
                _status = BuildStatusLocked();
            }

            return Orders
                .OrderBy(order => order.FirstCapturedAt)
                .ThenBy(order => order.CapturedAt)
                .ToList();
        }
    }

    /// <summary>
    /// 精确生命周期请求直接读取有界索引，避免每个动作复制、排序全部捕获记录。
    /// 未提供生命周期的兼容请求保留原快照路径；指定但不存在的生命周期绝不退回桌号猜测。
    /// 返回只读托管记录，不能在后台访问其中的游戏对象，也不能省略执行时的原生身份复核。
    /// </summary>
    internal static IReadOnlyList<CapturedRuntimeSpecialOrder> SnapshotForLifecycle(long? sequence, TimeSpan maxAge)
    {
        if (!sequence.HasValue || sequence.Value <= 0) return Snapshot(maxAge);
        if (!RuntimeNightBusinessLifecycle.IsActive) return Array.Empty<CapturedRuntimeSpecialOrder>();
        TryAttach(_log, false);
        var now = DateTime.UtcNow;
        lock (SyncRoot)
        {
            var generation = RuntimeNightBusinessLifecycle.Generation;
            if (_indexVersion != _changeVersion || _indexGeneration != generation)
            {
                LifecycleIndex.Clear();
                foreach (var order in Orders)
                {
                    LifecycleIndex.TryGetValue(order.OrderLifecycleSequence, out var old);
                    var count = old?.Count ?? 0;
                    var sorted = new CapturedRuntimeSpecialOrder[count + 1];
                    var insert = count;
                    for (var i = 0; i < count; i++)
                    {
                        var item = old![i];
                        if (insert == count && (order.FirstCapturedAt < item.FirstCapturedAt
                            || order.FirstCapturedAt == item.FirstCapturedAt && order.CapturedAt < item.CapturedAt))
                            insert = i;
                        sorted[i < insert ? i : i + 1] = item;
                    }
                    sorted[insert] = order;
                    LifecycleIndex[order.OrderLifecycleSequence] = Array.AsReadOnly(sorted);
                }
                _indexVersion = _changeVersion;
                _indexGeneration = generation;
            }
            if (!LifecycleIndex.TryGetValue(sequence.Value, out var candidates))
                return Array.Empty<CapturedRuntimeSpecialOrder>();
            // 时间流逝本身不会增加 ChangeVersion，因此索引命中仍逐项检查保留窗口。
            // 常态每个生命周期仅一项；仅过期混合项才创建临时列表。
            var allFresh = true;
            for (var i = 0; i < candidates.Count; i++)
                if (now - candidates[i].CapturedAt > maxAge) { allFresh = false; break; }
            if (allFresh) return candidates;
            // 不使用捕获 now/maxAge 的lambda，否则即使命中全新鲜分支也会分配闭包。
            var fresh = new List<CapturedRuntimeSpecialOrder>(candidates.Count);
            for (var i = 0; i < candidates.Count; i++)
                if (now - candidates[i].CapturedAt <= maxAge) fresh.Add(candidates[i]);
            return fresh;
        }
    }

    private static void MarkChangedLocked()
    {
        _changeVersion++;
        LifecycleIndex.Clear();
        _indexVersion = -1;
    }

    /// <summary>
    /// 根据前端操作主动从捕获列表中移除一个订单。
    /// </summary>
    /// <param name="deskCode">游戏桌号，未知时为负数。</param>
    /// <param name="runtimeGuestId">稀客运行时原始 ID，未知时为 <c>null</c>。</param>
    /// <param name="foodTagId">料理原始 Tag ID，未指定时为 <c>null</c>。</param>
    /// <param name="beverageTagId">酒水原始 Tag ID，未指定时为 <c>null</c>。</param>
    /// <returns>被移除的捕获记录数量。</returns>
    public static int DismissOrder(int deskCode, int? runtimeGuestId, int? foodTagId, int? beverageTagId)
    {
        lock (SyncRoot)
        {
            var removed = Orders.RemoveAll(order => IsDismissRequestMatch(order, deskCode, runtimeGuestId, foodTagId, beverageTagId));
            _lastCapture = $"dismissed: desk={deskCode}, runtimeGuestId={runtimeGuestId?.ToString() ?? "missing"}, foodTagId={foodTagId?.ToString() ?? "missing"}, bevTagId={beverageTagId?.ToString() ?? "missing"}";
            if (removed > 0)
            {
                MarkChangedLocked();
            }

            _status = BuildStatusLocked();
            return removed;
        }
    }

    /// <summary>
    /// 清空内存中的稀客订单捕获结果。
    /// </summary>
    /// <param name="reason">记录到诊断状态中的清理原因。</param>
    public static void ClearOrders(string reason)
    {
        lock (SyncRoot)
        {
            _factEpoch++;
            if (Orders.Count > 0) MarkChangedLocked();
            Orders.Clear();
            LifecycleIndex.Clear();
            _indexVersion = -1;
            _lastCapture = $"cleared: {reason}";
            _status = BuildStatusLocked();
        }
    }

    /// <summary>
    /// 返回近期订单解析失败诊断，帮助确认游戏版本字段变化或 Hook 参数形态变化。
    /// </summary>
    /// <param name="maxAge">诊断记录允许保留的最长时间。</param>
    /// <param name="limit">返回的最多记录数。</param>
    /// <returns>按时间倒序排列的简短诊断文本。</returns>
    public static IReadOnlyList<string> RecentParseFailuresSnapshot(TimeSpan maxAge, int limit = 16)
    {
        var now = DateTime.UtcNow;
        lock (SyncRoot)
        {
            PruneRecentParseFailuresLocked(now, maxAge);
            return RecentParseFailures
                .OrderByDescending(failure => failure.CapturedAtUtc)
                .Take(limit)
                .Select(failure => $"{failure.CapturedAtUtc:O}; {failure.Message}")
                .ToList();
        }
    }

    /// <summary>
    /// 安装所有已知稀客订单生命周期 Hook。
    /// </summary>
    /// <remarks>
    /// 不同 DLC、普通订单和稀客手动订单会走不同游戏入口。这里允许缺失入口后续重试安装，
    /// 但只有全部权威创建与退出入口在经营开始前就绪时，捕获结果才会进入业务链路。
    /// </remarks>
    private static void TryAttach(ManualLogSource? log, bool force)
    {
        if (!force && !RuntimeNightBusinessLifecycle.IsActive) return;

        lock (SyncRoot)
        {
            if (!force && DateTime.UtcNow - _lastAttachAttemptUtc < RetryInterval) return;
            _lastAttachAttemptUtc = DateTime.UtcNow;
        }

        var patchedNow = new List<string>();
        var missing = new List<string>();
        try
        {
            _harmony ??= new Harmony("com.tyukki.mystia-steward-companion.special-order-runtime-capture");

            PatchMethod(
                _harmony,
                GuestGroupControllerTypeName,
                "PushToOrder",
                1,
                false,
                null,
                nameof(OnControllerOrderAdded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactOrderBaseMethod);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "SetManualControllerOrderInternal",
                3,
                false,
                null,
                nameof(OnManualControllerOrderSet),
                patchedNow,
                missing,
                requireExactManualOrderSetter: true);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "EvaluateOrder",
                3,
                false,
                nameof(CaptureControllerOrderBeforeCompletion),
                nameof(OnOrderCompletionSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactEvaluateOrder);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "EvaulateManualOrder",
                2,
                false,
                nameof(CaptureControllerOrderBeforeCompletion),
                nameof(OnOrderCompletionSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactManualEvaluateOrder);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "CleanOrderInfo",
                1,
                false,
                nameof(CaptureControllerOrderBeforeCompletion),
                nameof(OnOrderCleanupSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactControllerOnlyMethod);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "RepellInternal",
                4,
                false,
                nameof(CaptureControllerOrderBeforeRepell),
                nameof(OnOrderRepellSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactRepellInternal);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "LeaveFromDesk",
                4,
                false,
                nameof(CaptureControllerOrdersBeforeLeave),
                nameof(OnControllerOrdersLeaveSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactLeaveFromDesk);
            PatchMethod(
                _harmony,
                GuestsManagerTypeName,
                "RemoveFromOrder",
                1,
                false,
                nameof(CaptureOrderBeforeRemoval),
                nameof(OnOrderRemovalSucceeded),
                patchedNow,
                missing,
                exactMethodPredicate: IsExactOrderBaseMethod);
            PatchOptionalObserver(
                _harmony,
                "OnOrderBaseStatusUpdate",
                3,
                nameof(OnOrderStatusUpdated),
                patchedNow,
                missing,
                IsExactOrderStatusUpdate);
            PatchOptionalObserver(
                _harmony,
                "NotifySystemChanged",
                4,
                nameof(OnOrderSystemChanged),
                patchedNow,
                missing,
                IsExactNotifySystemChanged);

            lock (SyncRoot)
            {
                if (_firstCoveredBusinessGeneration == long.MaxValue
                    && RequiredPatchKeys.All(PatchedMethods.Contains))
                {
                    _firstCoveredBusinessGeneration = checked(RuntimeNightBusinessLifecycle.Generation + 1);
                }
                _status = BuildStatusLocked();
            }

            if (patchedNow.Count > 0)
            {
                log?.LogInfo($"Special order runtime capture patched: {string.Join(", ", patchedNow)}.");
            }
            else if (force && !IsBusinessReady)
            {
                log?.LogWarning($"Special order runtime capture waiting for game types: {string.Join(", ", missing.Take(4))}.");
            }
        }
        catch (Exception ex)
        {
            lock (SyncRoot)
            {
                _status = $"error: {ex.Message}";
            }

            log?.LogWarning($"Special order runtime capture failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 为一个 IL2CPP 类型方法安装 Harmony Prefix 或 Postfix。
    /// </summary>
    /// <param name="harmony">当前捕获服务使用的 Harmony 实例。</param>
    /// <param name="typeName">游戏运行时类型全名。</param>
    /// <param name="methodName">需要监听的方法名。</param>
    /// <param name="parameterCount">用于区分重载的方法参数数量。</param>
    /// <param name="isStatic">目标方法是否为静态方法。</param>
    /// <param name="prefixName">本类中 Prefix 回调方法名，未使用时为 <c>null</c>。</param>
    /// <param name="postfixName">本类中 Postfix 回调方法名，未使用时为 <c>null</c>。</param>
    /// <param name="patchedNow">本次新安装成功的方法列表。</param>
    /// <param name="missing">当前游戏域尚未找到的方法或类型列表。</param>
    private static void PatchMethod(
        Harmony harmony,
        string typeName,
        string methodName,
        int parameterCount,
        bool isStatic,
        string? prefixName,
        string? postfixName,
        ICollection<string> patchedNow,
        ICollection<string> missing,
        bool requireExactManualOrderSetter = false,
        Func<MethodInfo, bool>? exactMethodPredicate = null)
    {
        var key = PatchKey(typeName, methodName, parameterCount, isStatic);
        lock (SyncRoot)
        {
            if (PatchedMethods.Contains(key)) return;
        }

        var type = FindType(typeName);
        if (type == null)
        {
            missing.Add(typeName);
            return;
        }

        var flags = BindingFlags.Public | BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        var candidates = type
            .GetMethods(flags)
            .Where(method => method.Name == methodName && method.GetParameters().Length == parameterCount)
            .Where(method => !requireExactManualOrderSetter || IsExactManualOrderSetter(method))
            .Where(method => exactMethodPredicate == null || exactMethodPredicate(method))
            .ToArray();
        var requiresUniqueMatch = requireExactManualOrderSetter || exactMethodPredicate != null;
        var target = requiresUniqueMatch
            ? candidates.Length == 1 ? candidates[0] : null
            : candidates.FirstOrDefault();
        var prefix = prefixName == null ? null : typeof(SpecialOrderRuntimeCapture).GetMethod(prefixName, BindingFlags.NonPublic | BindingFlags.Static);
        var postfix = postfixName == null ? null : typeof(SpecialOrderRuntimeCapture).GetMethod(postfixName, BindingFlags.NonPublic | BindingFlags.Static);
        if (target == null || (prefixName != null && prefix == null) || (postfixName != null && postfix == null))
        {
            missing.Add(key);
            return;
        }

        harmony.Patch(
            target,
            prefix: prefix == null ? null : new HarmonyMethod(prefix),
            postfix: postfix == null ? null : new HarmonyMethod(postfix));
        lock (SyncRoot)
        {
            PatchedMethods.Add(key);
        }

        patchedNow.Add(key);
    }

    private static void PatchOptionalObserver(
        Harmony harmony,
        string methodName,
        int parameterCount,
        string postfixName,
        ICollection<string> patchedNow,
        ICollection<string> missing,
        Func<MethodInfo, bool> exactMethodPredicate)
    {
        try
        {
            PatchMethod(
                harmony,
                PartnerManagerTypeName,
                methodName,
                parameterCount,
                false,
                null,
                postfixName,
                patchedNow,
                missing,
                exactMethodPredicate: exactMethodPredicate);
        }
        catch (Exception ex)
        {
            var diagnostic = $"{PartnerManagerTypeName}.{methodName}/{parameterCount}: {ex.GetBaseException().Message}";
            missing.Add(diagnostic);
            _log?.LogWarning($"Optional special-order status observer was not installed: {diagnostic}");
        }
    }

    private static bool IsExactManualOrderSetter(MethodInfo method)
    {
        if (method.ReturnType != typeof(void)) return false;

        var parameters = method.GetParameters();
        if (parameters.Length != 3
            || !string.Equals(
                parameters[0].ParameterType.FullName,
                GuestGroupControllerTypeName,
                StringComparison.Ordinal)
            || !string.Equals(
                parameters[2].ParameterType.FullName,
                RuntimeOrderTypeResolver.OrderBaseTypeName,
                StringComparison.Ordinal))
        {
            return false;
        }

        var callbackType = parameters[1].ParameterType;
        if (!callbackType.IsGenericType
            || !string.Equals(
                callbackType.GetGenericTypeDefinition().FullName,
                Il2CppActionGenericTypeName,
                StringComparison.Ordinal))
        {
            return false;
        }

        var callbackArguments = callbackType.GetGenericArguments();
        return callbackArguments.Length == 1
            && string.Equals(
                callbackArguments[0].FullName,
                EvaluationResultTypeName,
                StringComparison.Ordinal);
    }

    private static bool IsExactOrderBaseMethod(MethodInfo method)
    {
        return HasExactVoidSignature(method, RuntimeOrderTypeResolver.OrderBaseTypeName);
    }

    private static bool IsExactControllerOnlyMethod(MethodInfo method)
    {
        return HasExactVoidSignature(method, GuestGroupControllerTypeName);
    }

    private static bool IsExactEvaluateOrder(MethodInfo method)
    {
        return HasExactVoidSignature(
            method,
            GuestGroupControllerTypeName,
            typeof(bool).FullName!,
            Il2CppActionTypeName);
    }

    private static bool IsExactManualEvaluateOrder(MethodInfo method)
    {
        if (method.ReturnType != typeof(void)) return false;
        var parameters = method.GetParameters();
        if (parameters.Length != 2
            || !string.Equals(parameters[0].ParameterType.FullName, GuestGroupControllerTypeName, StringComparison.Ordinal))
        {
            return false;
        }

        var callbackType = parameters[1].ParameterType;
        if (!callbackType.IsGenericType
            || !string.Equals(callbackType.GetGenericTypeDefinition().FullName, Il2CppActionGenericTypeName, StringComparison.Ordinal))
        {
            return false;
        }

        var arguments = callbackType.GetGenericArguments();
        return arguments.Length == 1
            && string.Equals(arguments[0].FullName, EvaluationResultTypeName, StringComparison.Ordinal);
    }

    /// <summary>
    /// 固定 #783 的真实离桌边界；拒绝参数数量相同但委托、枚举或返回类型不同的重载。
    /// </summary>
    private static bool IsExactLeaveFromDesk(MethodInfo method) =>
        !method.IsStatic
        && HasExactVoidSignature(
            method,
            GuestGroupControllerTypeName,
            LeaveTypeName,
            Il2CppActionTypeName,
            typeof(bool).FullName!);

    private static bool IsExactRepellInternal(MethodInfo method)
    {
        if (method.ReturnType != typeof(void)) return false;
        var parameters = method.GetParameters();
        return parameters.Length == 4
            && string.Equals(parameters[0].ParameterType.FullName, GuestGroupControllerTypeName, StringComparison.Ordinal)
            && parameters[1].IsOut
            && parameters[1].ParameterType.IsByRef
            && parameters[1].ParameterType.GetElementType() == typeof(bool)
            && string.Equals(parameters[2].ParameterType.FullName, LeaveTypeName, StringComparison.Ordinal)
            && parameters[3].ParameterType == typeof(bool);
    }

    private static bool IsExactOrderStatusUpdate(MethodInfo method)
    {
        return HasExactVoidSignature(
            method,
            RuntimeOrderTypeResolver.OrderBaseTypeName,
            OrderChangeContextTypeName,
            typeof(int).FullName!);
    }

    private static bool IsExactNotifySystemChanged(MethodInfo method)
    {
        return HasExactVoidSignature(
            method,
            typeof(int).FullName!,
            OrderChangeContextTypeName,
            RuntimeOrderTypeResolver.OrderBaseTypeName,
            Il2CppObjectTypeName);
    }

    private static string PatchKey(string typeName, string methodName, int parameterCount, bool isStatic)
    {
        return $"{typeName}.{methodName}/{parameterCount}/{(isStatic ? "static" : "instance")}";
    }

    private static bool HasExactVoidSignature(MethodInfo method, params string[] parameterTypeNames)
    {
        if (method.ReturnType != typeof(void)) return false;
        var parameters = method.GetParameters();
        if (parameters.Length != parameterTypeNames.Length) return false;

        for (var index = 0; index < parameters.Length; index++)
        {
            if (!string.Equals(parameters[index].ParameterType.FullName, parameterTypeNames[index], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static void OnControllerOrderAdded(object __instance, object __0, bool __runOriginal)
    {
        if (!__runOriginal) return;

        RunCaptureCallback("ControllerOrderAdd", () =>
        {
            lock (SyncRoot) _addCallbacks++;
            var lifecycleSequence = BeginOrderLifecycle(
                __0,
                __instance,
                "ControllerOrderAdd");
            var order = ParseOrder(__0, "ControllerOrderAdd", __instance);
            AddOrder(order == null || lifecycleSequence <= 0
                ? null
                : order with { OrderLifecycleSequence = lifecycleSequence });
        });
    }

    private static void CaptureOrderBeforeRemoval(object __0, out TerminalOrderCaptureState? __state)
    {
        TerminalOrderCaptureState? state = null;
        RunCaptureCallback("OrderRemove.Before", () =>
        {
            state = CaptureOrderRemovalState(__0, "OrderRemove.Before");
        });
        __state = state;
    }

    private static void OnOrderRemovalSucceeded(TerminalOrderCaptureState? __state, bool __runOriginal)
    {
        if (!__runOriginal || __state == null) return;

        RunTerminalPostfix("OrderRemove.After", () =>
        {
            lock (SyncRoot) _removeCallbacks++;
            PublishAndRemoveOrder(
                __state,
                RuntimeOrderTerminalDisposition.Removed,
                RuntimeOrderTerminalReceiptSource.RemoveFromOrder,
                "RemoveFromOrder");
        });
    }

    private static void OnOrderStatusUpdated(object __0, object __1)
    {
        RunCaptureCallback("OrderStatusUpdate", () =>
        {
            lock (SyncRoot) _statusCallbacks++;
            UpdateOrderStatus(AttachActiveOrderLifecycle(
                ParseOrder(__0, "OrderStatusUpdate"),
                "OrderStatusUpdate"), __1);
        });
    }

    private static void OnOrderSystemChanged(object __0, object __1, object __2)
    {
        RunCaptureCallback("OrderSystemChanged", () =>
        {
            lock (SyncRoot) _statusCallbacks++;
            if (__2 == null)
            {
                NoteNotApplicable("OrderSystemChanged", "null order");
                return;
            }
            UpdateOrderStatus(AttachActiveOrderLifecycle(
                ParseOrder(__2, "OrderSystemChanged"),
                "OrderSystemChanged"), __1);
        });
    }

    private static void OnManualControllerOrderSet(
        object __0,
        object? __1,
        object __2,
        bool __runOriginal)
    {
        if (!__runOriginal) return;

        RunCaptureCallback("ManualOrderSet", () =>
        {
            lock (SyncRoot) _manualCallbacks++;
            // #783 的 SetManualControllerOrderInternal 接受 OrderBase，两类捕获器都会收到
            // 同一次 postfix。明确解析为普客的订单只是不适用于本捕获器；不能把随后
            // ParseOrder 返回的 null 误报成原生 setter 未设置 ManualOrder。
            // 只跳过已确认的另一类型；未知/损坏类型仍走原路径，保留具体解析失败诊断。
            var resolution = RuntimeOrderTypeResolver.Resolve(__2);
            if (resolution.Resolved && resolution.Kind != RuntimeOrderKind.Special)
            {
                NoteNotApplicable("ManualOrderSet", resolution.KindName);
                return;
            }

            var lifecycleSequence = BeginOrderLifecycle(__2, __0, "ManualOrderSet");
            var order = ParseOrder(__2, "ManualOrderSet", __0);
            if (order is not { ManualOrder: true })
            {
                NoteParseFailure("ManualOrderSet", "OrderBase.ManualOrder was not true after the native setter", __2);
                return;
            }

            if (__1 == null)
            {
                NoteParseFailure("ManualOrderSet", "manual evaluation callback is null", __2);
            }

            AddOrder(lifecycleSequence <= 0
                ? null
                : order with
                {
                    OrderLifecycleSequence = lifecycleSequence,
                    ManualEvaluationCallback = __1,
                    ManualEvaluationBindingObserved = true,
                    ManualEvaluationBindingCallback = __1,
                });
        });
    }

    private static void CaptureControllerOrderBeforeCompletion(
        object __0,
        MethodBase __originalMethod,
        out TerminalOrderCaptureState? __state)
    {
        TerminalOrderCaptureState? state = null;
        var source = $"{__originalMethod.Name}.Before";
        RunCaptureCallback(source, () =>
        {
            state = CaptureControllerTerminalState(__0, source);
        });
        __state = state;
    }

    private static void OnOrderCompletionSucceeded(
        TerminalOrderCaptureState? __state,
        MethodBase __originalMethod,
        bool __runOriginal)
    {
        if (!__runOriginal || __state is not { IsFulfilled: true }) return;

        RunTerminalPostfix($"{__originalMethod.Name}.After", () =>
        {
            lock (SyncRoot) _removeCallbacks++;
            var receiptSource = __originalMethod.Name switch
            {
                "EvaluateOrder" => RuntimeOrderTerminalReceiptSource.EvaluateOrder,
                "EvaulateManualOrder" => RuntimeOrderTerminalReceiptSource.EvaulateManualOrder,
                _ => throw new InvalidOperationException(
                    $"Unexpected evaluation Hook source {__originalMethod.Name}."),
            };
            PublishAndRemoveOrder(
                __state,
                RuntimeOrderTerminalDisposition.Evaluated,
                receiptSource,
                __originalMethod.Name);
        });
    }

    private static void OnOrderCleanupSucceeded(
        TerminalOrderCaptureState? __state,
        MethodBase __originalMethod,
        bool __runOriginal)
    {
        if (!__runOriginal || __state == null) return;

        RunTerminalPostfix($"{__originalMethod.Name}.After", () =>
        {
            lock (SyncRoot) _removeCallbacks++;
            if (!string.Equals(__originalMethod.Name, "CleanOrderInfo", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Unexpected cleanup Hook source {__originalMethod.Name}.");
            }
            PublishAndRemoveOrder(
                __state,
                RuntimeOrderTerminalDisposition.Removed,
                RuntimeOrderTerminalReceiptSource.CleanOrderInfo,
                __originalMethod.Name);
        });
    }

    private static void CaptureControllerOrderBeforeRepell(
        object __0,
        MethodBase __originalMethod,
        out TerminalOrderCaptureState? __state)
    {
        CaptureControllerOrderBeforeCompletion(__0, __originalMethod, out __state);
    }

    private static void OnOrderRepellSucceeded(
        TerminalOrderCaptureState? __state,
        MethodBase __originalMethod,
        bool __runOriginal)
    {
        if (!__runOriginal || __state == null) return;

        RunTerminalPostfix($"{__originalMethod.Name}.After", () =>
        {
            lock (SyncRoot) _removeCallbacks++;
            if (!string.Equals(__originalMethod.Name, "RepellInternal", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Unexpected repell Hook source {__originalMethod.Name}.");
            }
            PublishAndRemoveOrder(
                __state,
                RuntimeOrderTerminalDisposition.Removed,
                RuntimeOrderTerminalReceiptSource.RepellInternal,
                __originalMethod.Name);
        });
    }

    /// <summary>
    /// 在实际离桌入口冻结已有绑定。耐心耗尽会内联 CleanOrderInfo；极差评价也可能继续
    /// 点单，因此不把 PatientDepletedLeave / ExBadLeave 的入口或 HUD 消失当作终态。
    /// #783 LeaveFromDesk（RVA 0x4D2810）是这些真正离开分支共用的原生边界。
    /// </summary>
    private static void CaptureControllerOrdersBeforeLeave(
        object __0,
        out RuntimeOrderBindingToken[] __state)
    {
        var bindings = Array.Empty<RuntimeOrderBindingToken>();
        RunCaptureCallback("LeaveFromDesk.Before", () =>
        {
            var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            if (lifecycle.IsActive
                && RuntimeReflectionUtility.TryReadNativeObjectPointer(__0, out var controllerPointer))
            {
                bindings = RuntimeOrderTerminalReceiptStore.CaptureActiveControllerLifecycles(
                    lifecycle.Generation,
                    RuntimeOrderKind.Special,
                    controllerPointer);
            }
        });
        __state = bindings;
    }

    /// <summary>
    /// 仅在原生方法正常返回且确实执行后提交。原生抛异常时 Harmony 不运行此 postfix；
    /// 重入回调中的新单即使复用相同指针，也不会被旧生命周期回执撤销。
    /// </summary>
    private static void OnControllerOrdersLeaveSucceeded(
        RuntimeOrderBindingToken[]? __state,
        bool __runOriginal)
    {
        if (!__runOriginal || __state == null || __state.Length == 0) return;

        RunTerminalPostfix("LeaveFromDesk.After", () =>
        {
            lock (SyncRoot) _removeCallbacks++;
            foreach (var binding in __state)
            {
                PublishAndRemoveOrder(
                    new TerminalOrderCaptureState(binding, IsFulfilled: false),
                    RuntimeOrderTerminalDisposition.Removed,
                    RuntimeOrderTerminalReceiptSource.LeaveFromDesk,
                    "LeaveFromDesk");
            }
        });
    }

    private static void PublishAndRemoveOrder(
        TerminalOrderCaptureState state,
        RuntimeOrderTerminalDisposition disposition,
        RuntimeOrderTerminalReceiptSource receiptSource,
        string captureSource)
    {
        var removeCapturedLifecycle = RuntimeOrderTerminalReceiptStore.MatchesActiveLifecycle(
            state.ToBindingToken());
        var binding = state.ToBindingToken();
        try
        {
            RuntimeOrderTerminalReceiptStore.Publish(new RuntimeOrderTerminalHookState(
                binding.BusinessGeneration,
                binding.OrderKind,
                binding.OrderPointer,
                binding.ControllerPointer,
                binding.LifecycleSequence,
                disposition,
                receiptSource));
        }
        finally
        {
            if (removeCapturedLifecycle)
            {
                RemoveOrder(binding, captureSource);
            }
        }
    }

    private static long BeginOrderLifecycle(
        object order,
        object controller,
        string source)
    {
        var lifecycleBefore = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleBefore.IsActive || lifecycleBefore.Generation <= 0) return 0;

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (resolution.Resolved && resolution.Kind != RuntimeOrderKind.Special) return 0;
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            NoteParseFailure(
                source,
                $"order lifecycle start concrete type is unavailable: {resolution.Reason}",
                order);
            return 0;
        }

        if (!RuntimeReflectionUtility.TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer)
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(controller, out var controllerPointer))
        {
            NoteParseFailure(source, "order lifecycle start lacks exact native order/controller identity", order);
            return 0;
        }

        if (!TryReadExactOrderBool(controller, "HasEvaluated", out var hasEvaluated)
            || hasEvaluated)
        {
            NoteParseFailure(
                source,
                "order lifecycle start requires exact HasEvaluated=false after native return",
                order);
            return 0;
        }

        var currentOrder = InvokeInstanceMethod(controller, "PeekOrders");
        var currentResolution = RuntimeOrderTypeResolver.Resolve(currentOrder);
        if (!currentResolution.Resolved
            || currentResolution.Kind != RuntimeOrderKind.Special
            || currentResolution.ReadableOrder == null
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(currentResolution.ReadableOrder, out var currentOrderPointer)
            || currentOrderPointer != orderPointer)
        {
            NoteParseFailure(source, "order lifecycle start no longer owns the exact PeekOrders stack top", order);
            return 0;
        }

        var sequence = RuntimeOrderTerminalReceiptStore.BeginLifecycle(
            lifecycleBefore.Generation,
            RuntimeOrderKind.Special,
            orderPointer,
            controllerPointer);
        var lifecycleAfter = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycleAfter.IsActive || lifecycleAfter.Generation != lifecycleBefore.Generation)
        {
            NoteParseFailure(source, "night-business generation changed during order lifecycle start", order);
            return 0;
        }

        RuntimeHookPerformanceDiagnostics.RecordOrderBirth("hook.order.rare", source, lifecycleBefore.Generation, sequence);
        return sequence;
    }

    private static CapturedRuntimeSpecialOrder? AttachActiveOrderLifecycle(
        CapturedRuntimeSpecialOrder? order,
        string source)
    {
        if (order == null) return null;
        if (order.ControllerObject == null)
        {
            CapturedRuntimeSpecialOrder[] matches;
            lock (SyncRoot)
            {
                matches = Orders
                    .Where(existing => IsSameNativeOrderSlot(existing, order))
                    .Take(2)
                    .ToArray();
            }

            if (matches.Length != 1
                || matches[0].ControllerObject == null
                || matches[0].OrderLifecycleSequence <= 0)
            {
                return null;
            }

            order = order with
            {
                ControllerObject = matches[0].ControllerObject,
                OrderLifecycleSequence = matches[0].OrderLifecycleSequence,
            };
        }

        if (!TryReadOrderLifecycleIdentity(
                order,
                source,
                out var businessGeneration,
                out var orderPointer,
                out var controllerPointer))
        {
            return null;
        }

        if (!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                businessGeneration,
                RuntimeOrderKind.Special,
                orderPointer,
                controllerPointer,
                out var sequence))
        {
            return null;
        }

        if (order.OrderLifecycleSequence > 0
            && order.OrderLifecycleSequence != sequence)
        {
            NoteParseFailure(source, "status callback lifecycle sequence conflicts with the active binding", order.OrderObject);
            return null;
        }

        return order with { OrderLifecycleSequence = sequence };
    }

    private static bool TryReadOrderLifecycleIdentity(
        CapturedRuntimeSpecialOrder? order,
        string source,
        out long businessGeneration,
        out nint orderPointer,
        out nint controllerPointer)
    {
        businessGeneration = 0;
        orderPointer = 0;
        controllerPointer = 0;
        if (order == null) return false;

        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive || lifecycle.Generation <= 0) return false;
        if (order.OrderObject == null
            || order.ControllerObject == null
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(order.OrderObject, out orderPointer)
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(order.ControllerObject, out controllerPointer))
        {
            NoteParseFailure(source, "order lifecycle identity lacks exact native order/controller pointers", order.OrderObject);
            return false;
        }

        businessGeneration = lifecycle.Generation;
        return true;
    }

    private static TerminalOrderCaptureState? CaptureControllerTerminalState(
        object controller,
        string source)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive || lifecycle.Generation <= 0) return null;

        if (IsEvaluationTerminalSource(source))
        {
            if (!TryReadExactOrderBool(controller, "HasEvaluated", out var hasEvaluated))
            {
                NoteParseFailure(source, "exact GuestGroupController.HasEvaluated bool property is unavailable", controller);
                return null;
            }

            if (hasEvaluated) return null;
        }

        var order = InvokeInstanceMethod(controller, "PeekOrders");
        return CreateTerminalCaptureState(
            order,
            controller,
            lifecycle.Generation,
            source,
            requireFulfilled: IsEvaluationTerminalSource(source));
    }

    private static bool IsEvaluationTerminalSource(string source)
    {
        return source.StartsWith("EvaluateOrder.", StringComparison.Ordinal)
            || source.StartsWith("EvaulateManualOrder.", StringComparison.Ordinal);
    }

    private static TerminalOrderCaptureState? CaptureOrderRemovalState(object order, string source)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive || lifecycle.Generation <= 0) return null;
        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (resolution.Resolved && resolution.Kind != RuntimeOrderKind.Special) return null;
        if (!resolution.Resolved
            || resolution.ReadableOrder == null
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer))
        {
            NoteParseFailure(source, "RemoveFromOrder did not provide one exact concrete SpecialOrder", order);
            return null;
        }

        if (!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycleByOrder(
                lifecycle.Generation,
                RuntimeOrderKind.Special,
                orderPointer,
                out var controllerPointer,
                out var lifecycleSequence))
        {
            NoteParseFailure(
                source,
                $"RemoveFromOrder has no unique active order lifecycle: pointer=0x{(long)orderPointer:X}",
                order);
            return null;
        }

        var currentLifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!currentLifecycle.IsActive || currentLifecycle.Generation != lifecycle.Generation)
        {
            NoteParseFailure(
                source,
                $"night-business generation changed during terminal capture: expected={lifecycle.Generation}, current={currentLifecycle.Generation}, active={currentLifecycle.IsActive}",
                order);
            return null;
        }

        return new TerminalOrderCaptureState(
            new RuntimeOrderBindingToken(
                lifecycle.Generation,
                RuntimeOrderKind.Special,
                orderPointer,
                controllerPointer,
                lifecycleSequence),
            IsFulfilled: false);
    }

    private static TerminalOrderCaptureState? CreateTerminalCaptureState(
        object? order,
        object controller,
        long businessGeneration,
        string source,
        bool requireFulfilled)
    {
        if (order == null) return null;

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (resolution.Resolved && resolution.Kind != RuntimeOrderKind.Special) return null;
        if (!resolution.Resolved || resolution.ReadableOrder == null)
        {
            NoteParseFailure(source, "terminal Hook did not resolve one concrete SpecialOrder", order);
            return null;
        }

        if (!RuntimeReflectionUtility.TryReadNativeObjectPointer(resolution.ReadableOrder, out var orderPointer)
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(controller, out var controllerPointer))
        {
            NoteParseFailure(source, "terminal Hook native order/controller identity is incomplete", order);
            return null;
        }

        var currentLifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!currentLifecycle.IsActive || currentLifecycle.Generation != businessGeneration)
        {
            NoteParseFailure(
                source,
                $"night-business generation changed during terminal capture: expected={businessGeneration}, current={currentLifecycle.Generation}, active={currentLifecycle.IsActive}",
                order);
            return null;
        }

        if (!RuntimeOrderTerminalReceiptStore.TryCaptureActiveLifecycle(
                businessGeneration,
                resolution.Kind,
                orderPointer,
                controllerPointer,
                out var lifecycleSequence))
        {
            NoteParseFailure(source, "terminal Hook has no exact active order-lifecycle sequence", order);
            return null;
        }

        var isFulfilled = false;
        if (requireFulfilled
            && !TryReadExactOrderBool(resolution.ReadableOrder, "IsFullfilled", out isFulfilled))
        {
            NoteParseFailure(source, "exact OrderBase.IsFullfilled bool property is unavailable", order);
            return null;
        }

        return new TerminalOrderCaptureState(
            new RuntimeOrderBindingToken(
                businessGeneration,
                resolution.Kind,
                orderPointer,
                controllerPointer,
                lifecycleSequence),
            isFulfilled);
    }

    private static void RunCaptureCallback(string source, Action callback)
    {
        if (!RuntimeNightBusinessLifecycle.IsActive) return;

        RunTerminalPostfix(source, callback);
    }

    private static void RunTerminalPostfix(string source, Action callback)
    {
        // 原生游戏调用栈中的Hook可能位于Overlay Update计时范围之外，单独观测完整同步成本。
        // scope固定，不以source/订单名制造无界计时键；关联字段仅读取现有托管营业代次。
        using var hook = RuntimeHookPerformanceDiagnostics.Measure("hook.order.rare", RuntimeNightBusinessLifecycle.Generation,
            orderSource: source);
        try
        {
            callback();
        }
        catch (Exception ex)
        {
            NoteParseFailure(source, $"capture callback failed: {ex.GetBaseException().Message}");
        }
    }

    /// <summary>
    /// 合并一条新捕获的订单记录。
    /// </summary>
    /// <remarks>
    /// 同一 lifecycle 只允许合并状态和精确手动回调证据。原始 Tag 是创建时即完整的
    /// 不可变身份；同 lifecycle 内发生漂移时整条绑定失效，不能选取任一观测继续运行。
    /// </remarks>
    private static void AddOrder(CapturedRuntimeSpecialOrder? order)
    {
        if (order == null) return;
        if (!HasExactControllerBinding(order))
        {
            NoteParseFailure(
                order.CaptureSource,
                "native order/controller binding is incomplete",
                order.OrderObject);
            return;
        }

        if (TryQuarantineRawTagIdentityConflict(order, "add")) return;

        lock (SyncRoot)
        {
            var existing = Orders.Where(current => CanMergeCapturedOrders(current, order)).ToList();
            Orders.RemoveAll(current => IsSameNativeOrderSlot(current, order));

            var next = existing.Aggregate(order, MergeCapturedOrder) with { FactRevision = _changeVersion + 1 };
            Orders.Add(next);
            _capturedOrders++;
            _lastCapture = $"{next.CaptureSource}: desk={next.DeskCode}, guestId={next.GuestId?.ToString() ?? ""}, foodId={next.FoodTagId}, bevId={next.BeverageTagId}, free={next.IsFreeOrder}, manual={next.ManualOrder}, manualCallback={(next.ManualEvaluationCallback == null ? "no" : "yes")}, manualBinding={DescribeManualEvaluationBinding(next.ManualEvaluationBindingObserved, next.ManualEvaluationBindingConflict, next.ManualEvaluationBindingCallback)}";
            MarkChangedLocked();
            if (Orders.Count > MaxOrders)
            {
                Orders.RemoveRange(0, Orders.Count - MaxOrders);
            }

            _status = BuildStatusLocked();
        }
    }

    private static void RemoveOrder(RuntimeOrderBindingToken binding, string captureSource)
    {
        var runtimeKey = $"ptr:{(long)binding.OrderPointer:x}";
        lock (SyncRoot)
        {
            var removed = Orders.RemoveAll(existing =>
                existing.OrderLifecycleSequence == binding.LifecycleSequence
                && string.Equals(existing.RuntimeKey, runtimeKey, StringComparison.Ordinal));
            _lastCapture = $"removed:{captureSource}: order={runtimeKey}, lifecycle={binding.LifecycleSequence}";
            if (removed > 0) MarkChangedLocked();
            _status = BuildStatusLocked();
        }
    }

    /// <summary>
    /// 处理订单状态 observer：只在送达完成时刷新并保留捕获记录。
    /// </summary>
    /// <remarks>
    /// 游戏状态 observer 不是权威终态边界，不能移除 capture 或结束 lifecycle。`IsFullfilled`
    /// 仍需进入评价阶段，因此不能把料理和酒水均已送达当作订单移除。
    /// </remarks>
    private static void UpdateOrderStatus(CapturedRuntimeSpecialOrder? order, object? context)
    {
        if (order == null) return;

        // Raw Tag identity is immutable for one native lifecycle. This check must precede the
        // delivery-context and fulfilled filters: either observer may be the first place where
        // corrupt identity drift becomes visible, even though no business-status update follows.
        if (TryQuarantineRawTagIdentityConflict(order, "status-observer")) return;

        var contextName = FormatValue(context);
        if (!IsOrderDeliveryContext(contextName)) return;
        if (!order.IsFulfilled) return;

        // IsFullfilled only means that food and beverage were served. The order must remain
        // available for the completion/evaluation stage until an explicit removal callback.
        UpdateExistingOrder(order with { CaptureSource = MergeCaptureSource(order.CaptureSource, "Fulfilled") });
    }

    private static void UpdateExistingOrder(CapturedRuntimeSpecialOrder order)
    {
        lock (SyncRoot)
        {
            var existing = Orders.Where(current => CanMergeCapturedOrders(current, order)).ToList();
            if (existing.Count == 0) return;

            Orders.RemoveAll(current => CanMergeCapturedOrders(current, order));
            var next = existing.Aggregate(order, MergeCapturedOrder) with { FactRevision = _changeVersion + 1 };
            if (!HasExactControllerBinding(next))
            {
                Orders.AddRange(existing);
                NoteParseFailure(order.CaptureSource, "status update lost the confirmed controller binding", order.OrderObject);
                return;
            }

            Orders.Add(next);
            _capturedOrders++;
            _lastCapture = $"updated:{next.CaptureSource}: runtimeKey={next.RuntimeKey}";
            MarkChangedLocked();
            _status = BuildStatusLocked();
        }
    }

    /// <summary>
    /// Quarantines one lifecycle when an observer reports different immutable raw Tag identity.
    /// </summary>
    private static bool TryQuarantineRawTagIdentityConflict(
        CapturedRuntimeSpecialOrder incoming,
        string operation)
    {
        CapturedRuntimeSpecialOrder? conflicting;
        var removed = 0;
        lock (SyncRoot)
        {
            conflicting = Orders.FirstOrDefault(existing =>
                IsSameOrderSlot(existing, incoming)
                && HasConflictingRawTagIdentity(existing, incoming));
            if (conflicting == null) return false;

            removed = Orders.RemoveAll(existing => IsSameOrderSlot(existing, incoming));
            if (removed > 0) MarkChangedLocked();
            _lastCapture = $"quarantined:raw-tag-conflict: runtimeKey={incoming.RuntimeKey}, lifecycle={incoming.OrderLifecycleSequence}";
            _status = BuildStatusLocked();
        }

        var invalidated = false;
        if (TryReadOrderLifecycleIdentity(
                incoming,
                $"{incoming.CaptureSource}.RawTagConflict",
                out var businessGeneration,
                out var orderPointer,
                out var controllerPointer))
        {
            invalidated = RuntimeOrderTerminalReceiptStore.InvalidateActiveLifecycle(
                new RuntimeOrderBindingToken(
                    businessGeneration,
                    RuntimeOrderKind.Special,
                    orderPointer,
                    controllerPointer,
                    incoming.OrderLifecycleSequence));
        }

        NoteParseFailure(
            incoming.CaptureSource,
            "raw RequestFoodTag/RequestBeverageTag identity changed within one order lifecycle; "
            + $"operation={operation}; lifecycle={incoming.OrderLifecycleSequence}; "
            + $"previous={conflicting.FoodTagId}/{conflicting.BeverageTagId}; "
            + $"incoming={incoming.FoodTagId}/{incoming.BeverageTagId}; "
            + $"capturesRemoved={removed}; activeLifecycleInvalidated={invalidated}",
            incoming.OrderObject);
        return true;
    }

    private static bool HasConflictingRawTagIdentity(
        CapturedRuntimeSpecialOrder left,
        CapturedRuntimeSpecialOrder right)
    {
        return left.FoodTagId != right.FoodTagId
            || left.BeverageTagId != right.BeverageTagId;
    }

    private static bool HasExactControllerBinding(CapturedRuntimeSpecialOrder order)
    {
        return order.OrderObject != null
            && order.ControllerObject != null
            && !string.IsNullOrWhiteSpace(order.RuntimeKey)
            && order.OrderLifecycleSequence > 0;
    }

    private static bool IsOrderDeliveryContext(string contextName)
    {
        return string.Equals(contextName, "FoodDelivered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(contextName, "BeverageDelivered", StringComparison.OrdinalIgnoreCase)
            || string.Equals(contextName, "3", StringComparison.Ordinal)
            || string.Equals(contextName, "4", StringComparison.Ordinal);
    }

    /// <summary>
    /// 从运行时订单对象和可选控制器中解析稀客、桌号与原始 signed Tag ID。
    /// </summary>
    /// <param name="order">游戏订单对象，可能是 IL2CPP 基类或具体 SpecialOrder。</param>
    /// <param name="source">触发解析的 Hook 名称，用于诊断。</param>
    /// <param name="controller">订单所属控制器，部分字段只能从控制器读取。</param>
    /// <returns>解析成功时返回标准捕获记录；非稀客订单或字段不足时返回 <c>null</c>。</returns>
    private static CapturedRuntimeSpecialOrder? ParseOrder(object? order, string source, object? controller = null)
    {
        if (order == null)
        {
            NoteParseFailure(source, "order is null");
            return null;
        }

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        if (!resolution.RecognizedOrderType)
        {
            NoteNotApplicable(source, order.GetType().FullName ?? order.GetType().Name);
            return null;
        }

        if (!resolution.Resolved)
        {
            NoteParseFailure(source, resolution.Reason, order);
            return null;
        }

        if (resolution.Kind != RuntimeOrderKind.Special || resolution.ReadableOrder == null)
        {
            NoteNotApplicable(source, resolution.KindName);
            return null;
        }

        var readableOrder = resolution.ReadableOrder;
        var hasExactManualOrder = TryReadExactManualOrder(readableOrder, out var manualOrder);
        if (!hasExactManualOrder)
        {
            NoteParseFailure(source, "exact OrderBase.ManualOrder bool property is unavailable", readableOrder);
            return null;
        }

        if (!TryReadExactOrderBool(readableOrder, "FreeOrder", out var isFreeOrder))
        {
            NoteParseFailure(source, "exact OrderBase.FreeOrder bool property is unavailable", readableOrder);
            return null;
        }
        if (!TryReadExactOrderBool(readableOrder, "IsFullfilled", out var isFulfilled))
        {
            NoteParseFailure(source, "exact OrderBase.IsFullfilled bool property is unavailable", readableOrder);
            return null;
        }

        var specialGuest = GetMemberValue(readableOrder, "SpecialGuests")
            ?? GetMemberValue(controller, "SpecialGuest")
            ?? GetMemberValue(controller, "OrderingGuest");
        var foodTagId = ToNullableInt(GetMemberValue(readableOrder, "RequestFoodTag"));
        var beverageTagId = ToNullableInt(GetMemberValue(readableOrder, "RequestBeverageTag"));
        var deskCode = ToNullableInt(GetMemberValue(readableOrder, "DeskCode"))
            ?? ToNullableInt(GetMemberValue(controller, "DeskCode"))
            ?? -1;
        return ParseSpecialOrderParts(
            specialGuest,
            foodTagId,
            beverageTagId,
            deskCode,
            isFreeOrder,
            manualOrder,
            isFulfilled,
            readableOrder,
            controller,
            source);
    }

    private static CapturedRuntimeSpecialOrder? ParseSpecialOrderParts(
        object? specialGuest,
        int? foodTagId,
        int? beverageTagId,
        int deskCode,
        bool isFreeOrder,
        bool manualOrder,
        bool isFulfilled,
        object? order,
        object? controller,
        string source)
    {
        var guestId = ToNullableInt(GetMemberValue(specialGuest, "Id"));

        var guestName = specialGuest == null ? "" : ReadGuestName(specialGuest, guestId);

        if (!foodTagId.HasValue || !beverageTagId.HasValue)
        {
            NoteParseFailure(
                source,
                $"exact raw RequestFoodTag/RequestBeverageTag identity is incomplete: food={foodTagId?.ToString() ?? "missing"}; beverage={beverageTagId?.ToString() ?? "missing"}",
                order);
            return null;
        }

        if (string.IsNullOrWhiteSpace(guestName) && specialGuest == null)
        {
            NoteParseFailure(source, "special guest missing", order);
            return null;
        }

        var capturedAt = DateTime.UtcNow;
        return new CapturedRuntimeSpecialOrder(
            deskCode,
            guestId,
            string.IsNullOrWhiteSpace(guestName) ? "Special guest" : guestName,
            foodTagId.Value,
            beverageTagId.Value,
            isFreeOrder,
            isFulfilled,
            capturedAt,
            capturedAt,
            GetRuntimeObjectKey(order),
            source)
        {
            OrderObject = order,
            ControllerObject = controller,
            ManualOrder = manualOrder,
        };
    }

    /// <summary>
    /// 判断两个捕获记录是否指向同一个原生订单。
    /// </summary>
    /// <remarks>
    /// 捕获创建已经强制要求原生指针；指针缺失时必须拒绝，不能按桌号或稀客身份重绑。
    /// </remarks>
    private static bool IsSameOrderSlot(CapturedRuntimeSpecialOrder left, CapturedRuntimeSpecialOrder right)
    {
        return IsSameNativeOrderSlot(left, right)
            && left.OrderLifecycleSequence > 0
            && left.OrderLifecycleSequence == right.OrderLifecycleSequence;
    }

    private static bool IsSameNativeOrderSlot(
        CapturedRuntimeSpecialOrder left,
        CapturedRuntimeSpecialOrder right)
    {
        return !string.IsNullOrWhiteSpace(left.RuntimeKey)
            && !string.IsNullOrWhiteSpace(right.RuntimeKey)
            && string.Equals(left.RuntimeKey, right.RuntimeKey, StringComparison.Ordinal);
    }

    private static bool CanMergeCapturedOrders(CapturedRuntimeSpecialOrder left, CapturedRuntimeSpecialOrder right)
        => IsSameOrderSlot(left, right);

    private static bool IsDismissRequestMatch(
        CapturedRuntimeSpecialOrder existing,
        int deskCode,
        int? runtimeGuestId,
        int? foodTagId,
        int? beverageTagId)
    {
        if (deskCode < 0 || existing.DeskCode != deskCode) return false;
        if (!runtimeGuestId.HasValue && !foodTagId.HasValue && !beverageTagId.HasValue) return false;
        if (runtimeGuestId.HasValue
            && (!existing.GuestId.HasValue || existing.GuestId.Value != runtimeGuestId.Value)) return false;
        if (foodTagId.HasValue
            && existing.FoodTagId != foodTagId.Value) return false;
        if (beverageTagId.HasValue
            && existing.BeverageTagId != beverageTagId.Value) return false;
        return true;
    }

    /// <summary>
    /// 合并两次 Hook 捕获到的同一订单信息。
    /// </summary>
    /// <remarks>
    /// 两个 raw Tag ID 已在创建边界强制完整；后续只合并同一 lifecycle 的状态与回调证据。
    /// </remarks>
    private static CapturedRuntimeSpecialOrder MergeCapturedOrder(
        CapturedRuntimeSpecialOrder incoming,
        CapturedRuntimeSpecialOrder existing)
    {
        var manualBindingConflict = incoming.ManualEvaluationBindingConflict
            || existing.ManualEvaluationBindingConflict
            || HaveConflictingManualEvaluationBindings(incoming, existing);
        var manualBindingCallback = incoming.ManualEvaluationBindingObserved
            ? incoming.ManualEvaluationBindingCallback ?? existing.ManualEvaluationBindingCallback
            : existing.ManualEvaluationBindingCallback;

        return incoming with
        {
            GuestId = incoming.GuestId ?? existing.GuestId,
            GuestName = string.IsNullOrWhiteSpace(incoming.GuestName) || string.Equals(incoming.GuestName, "Special guest", StringComparison.Ordinal)
                ? existing.GuestName
                : incoming.GuestName,
            IsFreeOrder = incoming.IsFreeOrder || existing.IsFreeOrder,
            IsFulfilled = incoming.IsFulfilled || existing.IsFulfilled,
            FirstCapturedAt = existing.FirstCapturedAt < incoming.FirstCapturedAt ? existing.FirstCapturedAt : incoming.FirstCapturedAt,
            RuntimeKey = string.IsNullOrWhiteSpace(incoming.RuntimeKey) ? existing.RuntimeKey : incoming.RuntimeKey,
            CaptureSource = MergeCaptureSource(existing.CaptureSource, incoming.CaptureSource),
            OrderObject = incoming.OrderObject ?? existing.OrderObject,
            ControllerObject = incoming.ControllerObject ?? existing.ControllerObject,
            ManualOrder = incoming.ManualOrder,
            ManualEvaluationCallback = incoming.ManualOrder
                ? incoming.ManualEvaluationCallback
                    ?? (existing.ManualOrder ? existing.ManualEvaluationCallback : null)
                : null,
            ManualEvaluationBindingObserved = incoming.ManualEvaluationBindingObserved
                || existing.ManualEvaluationBindingObserved,
            ManualEvaluationBindingConflict = manualBindingConflict,
            ManualEvaluationBindingCallback = manualBindingCallback,
        };
    }

    private static bool HaveConflictingManualEvaluationBindings(
        CapturedRuntimeSpecialOrder incoming,
        CapturedRuntimeSpecialOrder existing)
    {
        if (!incoming.ManualEvaluationBindingObserved
            || !existing.ManualEvaluationBindingObserved)
        {
            return false;
        }

        var incomingCallback = incoming.ManualEvaluationBindingCallback;
        var existingCallback = existing.ManualEvaluationBindingCallback;
        if (incomingCallback == null || existingCallback == null)
        {
            return incomingCallback != null || existingCallback != null;
        }

        if (ReferenceEquals(incomingCallback, existingCallback)) return false;
        return !RuntimeReflectionUtility.TryReadNativeObjectPointer(incomingCallback, out var incomingPointer)
            || !RuntimeReflectionUtility.TryReadNativeObjectPointer(existingCallback, out var existingPointer)
            || incomingPointer == 0
            || existingPointer == 0
            || incomingPointer != existingPointer;
    }

    private static string DescribeManualEvaluationBinding(
        bool observed,
        bool conflict,
        object? callback)
    {
        if (conflict) return "conflict";
        if (!observed) return "absent";
        return callback == null ? "invalid" : "captured";
    }

    private static string MergeCaptureSource(string existing, string incoming)
    {
        if (string.IsNullOrWhiteSpace(existing)) return incoming;
        if (string.IsNullOrWhiteSpace(incoming)) return existing;
        if (string.Equals(existing, incoming, StringComparison.Ordinal)) return incoming;
        return $"{existing}+{incoming}";
    }

    private static bool TryReadExactManualOrder(object order, out bool manualOrder)
    {
        return TryReadExactOrderBool(order, "ManualOrder", out manualOrder);
    }

    private static bool TryReadExactOrderBool(object order, string propertyName, out bool result)
    {
        result = false;
        const BindingFlags flags = BindingFlags.Public
            | BindingFlags.NonPublic
            | BindingFlags.Instance
            | BindingFlags.DeclaredOnly;

        for (var type = order.GetType(); type != null; type = type.BaseType)
        {
            var property = type.GetProperty(propertyName, flags);
            if (property == null) continue;
            if (property.PropertyType != typeof(bool)) return false;

            try
            {
                if (property.GetValue(order) is not bool value) return false;
                result = value;
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static string ReadGuestName(object specialGuest, int? guestId)
    {
        var stringId = GetMemberValue(specialGuest, "StringId")?.ToString();
        if (!string.IsNullOrWhiteSpace(stringId)) return stringId;
        return guestId.HasValue ? $"Guest {guestId.Value}" : "Special guest";
    }

    private static object? InvokeInstanceMethod(object? instance, string name, params object?[] args)
    {
        if (instance == null) return null;

        var method = instance
            .GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .FirstOrDefault(candidate => candidate.Name == name && candidate.GetParameters().Length == args.Length);
        if (method == null) return null;

        try
        {
            return method.Invoke(instance, args);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 读取已由实机资料确认的 IL2CPP 自动属性或精确字段形态。
    /// </summary>
    /// <remarks>
    /// Il2CppInterop 暴露的对象在不同版本或反编译形态下可能出现 <c>m_</c>、下划线和 backing field 等命名。
    /// 统一在这里收敛字段候选，避免业务解析逻辑里散落多套反射访问。
    /// </remarks>
    private static object? GetMemberValue(object? instance, string name)
    {
        if (instance == null) return null;
        var type = instance.GetType();

        while (type != null)
        {
            foreach (var fieldName in BuildFieldNameCandidates(name))
            {
                var field = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (TryReadField(instance, field, out var fieldValue) && fieldValue != null) return fieldValue;
            }

            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (TryReadProperty(instance, property, out var propertyValue)) return propertyValue;

            var pascalName = char.ToUpperInvariant(name[0]) + name[1..];
            property = type.GetProperty(pascalName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (TryReadProperty(instance, property, out propertyValue)) return propertyValue;

            type = type.BaseType;
        }

        return null;
    }

    /// <summary>
    /// 记录一次订单解析失败，并保存经过截断的对象形态诊断。
    /// </summary>
    /// <remarks>
    /// 解析失败不抛出异常，避免 Hook 影响游戏原始流程；诊断通过本地 API 暴露给调试面板。
    /// </remarks>
    private static void NoteParseFailure(string source, string reason, object? order = null)
    {
        var shape = DescribeOrderShape(order);
        lock (SyncRoot)
        {
            _factEpoch++;
            _parseFailures++;
            // 失败也属于事实失效事件；通知控制器及时重采，不能等低频周期才撤销旧镜像。
            MarkChangedLocked();
            _lastParseFailure = $"{source}: {reason}";
            _lastOrderShape = shape;
            AddRecentParseFailureLocked(source, reason, shape);
            _status = BuildStatusLocked();
        }
    }

    private static void NoteNotApplicable(string source, string orderTypeName)
    {
        lock (SyncRoot)
        {
            _notApplicableCallbacks++;
            _lastNotApplicable = $"{source}: {orderTypeName}";
            _status = BuildStatusLocked();
        }
    }

    private static void AddRecentParseFailureLocked(string source, string reason, string shape)
    {
        RecentParseFailures.Add(new RuntimeParseFailureDiagnostic(
            DateTime.UtcNow,
            TrimStatus($"{source}: {reason}; {shape}", 900)));
        PruneRecentParseFailuresLocked(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        if (RecentParseFailures.Count > 40)
        {
            RecentParseFailures.RemoveRange(0, RecentParseFailures.Count - 40);
        }
    }

    private static void PruneRecentParseFailuresLocked(DateTime nowUtc, TimeSpan maxAge)
    {
        RecentParseFailures.RemoveAll(failure => nowUtc - failure.CapturedAtUtc > maxAge);
    }

    private static string BuildStatusLocked()
    {
        var missing = RequiredPatchKeys.Where(key => !PatchedMethods.Contains(key)).Select(ShortPatchKey).ToArray();
        var observers = ObserverPatchKeys.Count(PatchedMethods.Contains);
        var covered = missing.Length == 0
            && (!RuntimeNightBusinessLifecycle.IsActive
                || RuntimeNightBusinessLifecycle.Generation >= _firstCoveredBusinessGeneration);
        return $"ready={(covered ? "yes" : "no")}; required={RequiredPatchKeys.Length - missing.Length}/{RequiredPatchKeys.Length}; observers={observers}/{ObserverPatchKeys.Length}; firstCoveredGeneration={(_firstCoveredBusinessGeneration == long.MaxValue ? "pending" : _firstCoveredBusinessGeneration)}; currentGeneration={RuntimeNightBusinessLifecycle.Generation}; missing=[{string.Join(",", missing)}]; patched={PatchedMethods.Count}; version={_changeVersion}; callbacks=add:{_addCallbacks},remove:{_removeCallbacks},manual:{_manualCallbacks},statusUpdate:{_statusCallbacks}; captured={_capturedOrders}; bound={Orders.Count}; notApplicable={_notApplicableCallbacks}; parseFailures={_parseFailures}; lastCapture={_lastCapture}; lastNotApplicable={_lastNotApplicable}; lastParseFailure={_lastParseFailure}; lastOrderShape={_lastOrderShape}";
    }

    private static string ShortPatchKey(string key)
    {
        var separator = key.LastIndexOf('.');
        return separator >= 0 ? key[(separator + 1)..] : key;
    }

    private static string DescribeOrderShape(object? order)
    {
        if (order == null) return "";

        var resolution = RuntimeOrderTypeResolver.Resolve(order);
        var readableOrder = resolution.ReadableOrder ?? order;
        var parts = new List<string>
        {
            $"type={order.GetType().FullName}",
            $"resolved={resolution.Resolved}:{resolution.KindName}:{resolution.Reason}",
            $"Type={ShortValue(GetMemberValue(readableOrder, "Type"))}",
            $"DeskCode={ShortValue(GetMemberValue(readableOrder, "DeskCode"))}",
            $"RequestFoodTag={ShortValue(GetMemberValue(readableOrder, "RequestFoodTag"))}",
            $"RequestBeverageTag={ShortValue(GetMemberValue(readableOrder, "RequestBeverageTag"))}",
            $"SpecialGuests={ShortValue(GetMemberValue(readableOrder, "SpecialGuests"))}",
        };

        return TrimStatus(string.Join("|", parts), 700);
    }

    private static string ShortValue(object? value)
    {
        return TrimStatus(FormatValue(value), 80);
    }

    private static string FormatValue(object? value)
    {
        if (value == null) return "null";
        if (value is string stringValue) return stringValue;
        var type = value.GetType();
        if (type.IsEnum || type.IsPrimitive || value is decimal) return value.ToString() ?? "";
        try
        {
            if (value is IConvertible convertible) return convertible.ToInt32(null).ToString();
        }
        catch
        {
            // 无法转换为数字时继续使用类型名，避免诊断文本因为异常中断。
        }

        return type.FullName ?? type.Name;
    }

    private static string TrimStatus(string value, int maxLength)
    {
        if (value.Length <= maxLength) return value;
        return value[..Math.Max(0, maxLength - 3)] + "...";
    }

    private static IEnumerable<string> BuildFieldNameCandidates(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) yield break;

        yield return name;
        yield return $"<{name}>k__BackingField";
        yield return $"m_{name}";
        yield return $"_{name}";

        var camelName = char.ToLowerInvariant(name[0]) + name[1..];
        if (!string.Equals(camelName, name, StringComparison.Ordinal))
        {
            yield return camelName;
            yield return $"<{camelName}>k__BackingField";
            yield return $"m_{camelName}";
            yield return $"_{camelName}";
        }
    }

    private static bool TryReadProperty(object? instance, PropertyInfo? property, out object? value)
    {
        value = null;
        if (property == null) return false;

        try
        {
            value = property.GetValue(instance);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadField(object? instance, FieldInfo? field, out object? value)
    {
        value = null;
        if (field == null) return false;

        try
        {
            value = field.GetValue(instance);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string GetRuntimeObjectKey(object? value)
    {
        return RuntimeReflectionUtility.TryReadNativeObjectPointer(value, out var pointer)
            ? $"ptr:{pointer:x}"
            : "";
    }

    private static Type? FindType(string fullName)
    {
        var direct = Type.GetType(fullName, false);
        if (direct != null) return direct;

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var type = assembly.GetType(fullName, false);
                if (type != null) return type;
            }
            catch
            {
                // 某些程序集解析无关 IL2CPP 类型时会抛异常，查找目标类型时直接跳过即可。
            }
        }

        return null;
    }

    private static int? ToNullableInt(object? value)
    {
        if (value == null) return null;
        if (value is int intValue) return intValue;
        if (value is long longValue) return (int)longValue;
        if (value is short shortValue) return shortValue;
        try
        {
            if (value is IConvertible convertible) return convertible.ToInt32(null);
        }
        catch
        {
            // 无法按 IConvertible 读取时继续尝试字符串解析。
        }

        return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }

    private sealed record TerminalOrderCaptureState(
        RuntimeOrderBindingToken Binding,
        bool IsFulfilled)
    {
        public RuntimeOrderBindingToken ToBindingToken() => Binding;
    }

}

/// <summary>
/// 一条从游戏运行时捕获到的稀客订单。
/// </summary>
/// <remarks>
/// 原始请求 Tag ID 用于订单身份匹配；运行时对象引用仅在 Mod 内部用于再次定位订单，不会序列化给前端。
/// <c>ManualOrder</c> 表示最近一次读取的瞬时属性，手动评价绑定字段则保存精确 setter 在该活动订单生命周期内建立的不可变证据。
/// </remarks>
public sealed record CapturedRuntimeSpecialOrder(
    int DeskCode,
    int? GuestId,
    string GuestName,
    int FoodTagId,
    int BeverageTagId,
    bool IsFreeOrder,
    bool IsFulfilled,
    DateTime FirstCapturedAt,
    DateTime CapturedAt,
    string RuntimeKey,
    string CaptureSource)
{
    internal object? OrderObject { get; init; }
    internal object? ControllerObject { get; init; }
    internal long OrderLifecycleSequence { get; init; }
    /// <summary>最近一次成功捕获此生命周期的修订；其它订单变化不修改它。</summary>
    internal long FactRevision { get; init; }
    public bool ManualOrder { get; init; }
    internal object? ManualEvaluationCallback { get; init; }
    public bool ManualEvaluationBindingObserved { get; init; }
    public bool ManualEvaluationBindingConflict { get; init; }
    internal object? ManualEvaluationBindingCallback { get; init; }
}

/// <summary>
/// 稀客订单 Hook 解析失败的简短诊断记录。
/// </summary>
internal sealed record RuntimeParseFailureDiagnostic(
    DateTime CapturedAtUtc,
    string Message);
