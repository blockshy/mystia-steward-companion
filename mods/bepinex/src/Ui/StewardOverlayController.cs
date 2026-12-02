using BepInEx.Logging;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.GameMedia;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Plugin;
using MystiaStewardCompanion.Save;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MystiaStewardCompanion.Ui;

/// <summary>
/// Mod 运行时主控制器，负责在 Unity 主线程中刷新游戏数据、处理本地 API 请求并发布伴随窗口快照。
/// </summary>
/// <remarks>
/// 本地 API 的 HTTP 处理运行在后台线程，但 IL2CPP/Unity 对象只能安全地在 Unity 主线程访问。
/// 因此涉及库存、订单、稀客邀请和自动化的请求都会先进入队列，再由 <see cref="Update"/> 消费执行。
/// </remarks>
internal sealed partial class StewardOverlayController
{
    // 稀客订单 Hook 可能在同一帧连续触发多次，短暂防抖可减少重复读取夜间经营对象。
    private const float SpecialOrderRefreshDebounceSeconds = 0.2f;
    // 本地 API 快照序列化成本较高，限制最短发布时间避免每帧刷新造成卡顿。
    private const float LocalApiSnapshotPublishMinIntervalSeconds = 0.35f;
    private const float RuntimeDataCatalogRetrySeconds = 5f;
    private const float PerformanceSnapshotMaxAgeSeconds = 12f;
    private const float AutomationCookingJobProcessIntervalSeconds = 0.5f;
    private const float ActiveBusinessSnapshotRefreshSeconds = 0.75f;
    private const float NormalBusinessSnapshotCacheSeconds = 1f;
    private const float StableBusinessContextRescanSeconds = 5f;
    private const int MaxPendingMainThreadCommandsPerQueue = 64;
    private static readonly JsonSerializerOptions LocalApiJsonOptions = new(JsonSerializerDefaults.Web);

    private StewardPluginConfig? _config;
    private ManualLogSource? _log;
    private DataRepository? _repository;
    private RuntimeDataCatalog _runtimeDataCatalog = RuntimeDataCatalog.Empty("not loaded");
    private RuntimeMappedGuestCatalogSnapshot? _runtimeMappedGuestSnapshot;
    private RuntimeStaticDataSnapshot? _runtimeStaticDataSnapshot;
    private RecommendationState? _state;
    private RecommendationState? _businessFallbackState;
    private NightBusinessContext? _businessContext;
    private NormalBusinessContext? _normalBusinessContext;
    private LocalApiServer? _localApiServer;
    private GameMediaService? _gameMediaService;
    private RuntimeGameMediaStartupProbe? _gameMediaStartupProbe;
    private RuntimeDataCatalog? _gameMediaCatalog;
    private float _nextGameMediaCatalogCheckAt;
    private readonly object _inventoryEditLock = new();
    // 后台 HTTP 线程提交的库存编辑请求，统一在 Unity 主线程处理。
    private readonly Queue<PendingInventoryEdit> _pendingInventoryEdits = new();
    private readonly Queue<PendingInventoryBulkEdit> _pendingInventoryBulkEdits = new();
    // 订单准备会读写运行时订单、厨具和库存，必须串行回到主线程执行。
    private readonly Queue<PendingOrderPreparation> _pendingOrderPreparations = new();
    private readonly AutomationCommandEpochFence _automationCommandFence = new();
    private readonly object _rareGuestInvitationLock = new();
    // 稀客邀请涉及日间场景候选和角色状态，同样不允许在 API 后台线程直接执行。
    private readonly Queue<PendingRareGuestInvitation> _pendingRareGuestInvitations = new();
    private readonly object _availableMissionReadLock = new();
    // 可接取任务会 fresh 读取 IL2CPP 调度数据，只能由 Unity 主线程按请求执行。
    private readonly Queue<PendingAvailableMissionRead> _pendingAvailableMissionReads = new();
    private readonly RuntimeAvailableMissionState _availableMissionState = new();
    private bool _runtimeLoaded;
    private int _mainThreadId;
    private long _lastSpecialOrderChangeVersion;
    private long _lastSpecialBusinessChangeVersion;
    private long _lastNightBusinessLifecycleVersion = long.MinValue;
    private long _lastNightBusinessAutomationGateVersion = long.MinValue;
    private string _runtimeSource = "";
    private string _activeSceneName = "";
    private string _status = "Not initialized.";
    private string _lastRuntimeErrorMessage = "";
    private string _lastAvailableMissionLogSignature = "";
    private string _runtimeStateSignature = "";
    private string _localApiToken = "";
    private DateTime _lastRuntimeReadUtc = DateTime.MinValue;
    private float _nextAutoRefreshAt;
    private float _nextBusinessRefreshAt;
    private float _nextLocalApiSnapshotPublishAt;
    private float _nextRuntimeDataCatalogRefreshAt;
    private float _nextAutomationCookingJobProcessAt;
    private float _nextActiveBusinessSnapshotRefreshAt;
    // 只复用此控制器的托管方法委托，避免周期门禁本身每帧分配闭包；不缓存游戏可读性。
    private Func<bool>? _activeBusinessSnapshotReadProbe;
    private float _nextNormalBusinessRefreshAt;
    private float _nextStableBusinessContextRescanAt;
    private long _businessContextSpecialOrderVersion = long.MinValue;
    private string _businessContextSceneName = "";
    private long _normalBusinessContextCaptureVersion = long.MinValue;
    private bool _localApiSnapshotErrorLogged;
    private volatile bool _disposed;
    private readonly ControllerToggleState _controllerToggleState = new();
    private System.Reflection.PropertyInfo? _inputSystemCurrentProperty;
    private System.Reflection.PropertyInfo? _inputSystemRightStickButtonProperty;
    private System.Reflection.PropertyInfo? _inputSystemWasPressedProperty;
    private System.Reflection.PropertyInfo? _inputSystemIsPressedProperty;
    private bool _inputSystemReflectionReady;
    private bool _inputSystemReadFailureLogged;
    private bool _specialOrderRefreshPending;
    private bool _normalOrderRefreshPending;
    private bool _localApiSnapshotPublishPending;
    private bool _localApiSnapshotForcePending;
    private float _nextSpecialOrderRefreshAt;
    private float _nextNormalOrderCaptureRefreshAt;
    private long _lastRuntimeSceneReadinessVersion;
    private long _lastPrepMenuVersion;
    private long _lastNormalOrderChangeVersion;
    private RuntimeDataCatalog? _runtimeDataPayloadCatalog;
    private string _runtimeDataPayloadJson = "";
    private string _runtimeDataPayloadSignature = "";
    private string _lastPublishedRuntimeDataSignature = "";
    private string _lastRuntimeCatalogLogStatus = "";
    private string _lastLocalApiSnapshotContentSignature = "";
    private string _localApiSnapshotDirtyReason = "";
    private readonly RuntimeSnapshotDiagnosticGate _snapshotDiagnosticGate = new();
    private readonly RuntimePerformanceDiagnostics _performanceDiagnostics = new();
    private readonly RuntimeUpdateGapSampler _updateGapSampler = new();
    private readonly RuntimeFrameStallDiagnostics _frameStallDiagnostics = new();
    private readonly RuntimeGcPauseDiagnostics _gcPauseDiagnostics = new();
    // 只保存托管刷新票据；送酒成功后下一 Update 重采库存和订单，不跨帧保留原生 wrapper。
    private readonly RuntimeCommittedActionRefresh _committedActionRefresh = new();
    private long _runtimeUpdateSequence;
    private long _committedRefreshAttemptFrame = -1;
    private long _rareContextReadRevision;
    private long _normalContextReadRevision;
    private bool _performanceDiagnosticsEnabled;
    private LocalApiSnapshotDirtyDomain _localApiSnapshotDirtyDomains = LocalApiSnapshotDirtyDomain.None;
    private readonly Dictionary<string, double> _performanceMs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, float> _performanceUpdatedAt = new(StringComparer.Ordinal);

    private sealed class RuntimeDataCatalogInfo
    {
        public bool IsComplete { get; init; }
        public string Source { get; init; } = "";
        public string Status { get; init; } = "";
        public string Signature { get; init; } = "";
    }

    private readonly record struct RuntimeCatalogRefreshResult(
        bool CoreReady,
        bool IdentityReady,
        bool Attempted,
        string Status)
    {
        public bool IsReady => CoreReady && IdentityReady;
    }

    /// <summary>
    /// 后台 API 线程提交的一次单项库存编辑请求。
    /// </summary>
    private sealed class PendingInventoryEdit : MainThreadCommand<RuntimeInventoryEditResult>
    {
        public LocalApiWritePermit Permit { get; init; } = null!;
        public string ItemType { get; init; } = "";
        public int ItemId { get; init; }
        public int Quantity { get; init; }
        // 只跨线程传递托管数值前提；不能在 API 线程读游戏库存或提前确认比较结果。
        public int? ExpectedQuantity { get; init; }
    }

    /// <summary>
    /// 后台 API 线程提交的一次批量库存编辑请求。
    /// </summary>
    private sealed class PendingInventoryBulkEdit : MainThreadCommand<RuntimeInventoryBulkEditResult>
    {
        public LocalApiWritePermit Permit { get; init; } = null!;
        public string ItemType { get; init; } = "";
        public IReadOnlyList<int> ItemIds { get; init; } = Array.Empty<int>();
        public int Quantity { get; init; }
    }

    /// <summary>
    /// 后台 API 线程提交的一次订单自动化请求。
    /// </summary>
    /// <remarks>
    /// Completion 用于让 HTTP 处理线程等待主线程执行完成并返回结构化结果。
    /// </remarks>
    private sealed class PendingOrderPreparation : MainThreadCommand<OrderPreparationResult>
    {
        public OrderPreparationRequest Request { get; init; } = new();
        public OrderActionKind Action { get; init; }
        public long AutomationEpoch { get; init; }
    }

    /// <summary>
    /// 后台 API 线程提交的一次稀客邀请或邀请列表读取请求。
    /// </summary>
    private sealed class PendingRareGuestInvitation : MainThreadCommand<RareGuestInvitationResult>
    {
        // 只读 List 不需要许可；InviteOne/InviteAll 必须带入 API 已校验的原请求许可。
        public LocalApiWritePermit? Permit { get; init; }
        public RareGuestInvitationAction Action { get; init; }
        public int GuestId { get; init; } = -1;
        public string Scope { get; init; } = "";
        public string KizunaLevels { get; init; } = "";
        public RareGuestInvitationWriteExpectation WriteExpectation { get; init; }
    }

    private sealed class PendingAvailableMissionRead : MainThreadCommand<RuntimeAvailableMissionSnapshot>
    {
    }

    private enum OrderActionKind
    {
        PrepareRare,
        CompleteRare,
        CompleteNormal,
    }

    private enum RareGuestInvitationAction
    {
        List,
        InviteAll,
        InviteOne,
    }

    [Flags]
    private enum LocalApiSnapshotDirtyDomain
    {
        None = 0,
        Runtime = 1 << 0,
        RareBusiness = 1 << 1,
        NormalBusiness = 1 << 2,
        SpecialBusiness = 1 << 3,
        Automation = 1 << 4,
        Scene = 1 << 5,
        RuntimeData = 1 << 6,
        All = Runtime | RareBusiness | NormalBusiness | SpecialBusiness | Automation | Scene | RuntimeData,
    }

    /// <summary>
    /// 初始化主控制器、运行时数据源和本地 API。
    /// </summary>
    /// <remarks>
    /// 该方法在插件启动时由 Unity 主线程调用。它只加载本地数据仓库的空壳，实际静态目录和存档状态随后从游戏运行时读取。
    /// </remarks>
    public void Initialize(StewardPluginConfig config, ManualLogSource log)
    {
        CompanionProcessLauncher.BeginSession();
        _config = config;
        _log = log;
        _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        RuntimeInventoryChangeObserver.Attach(log);
        RuntimeInventoryChangeObserver.ResetForSession(RuntimeNightBusinessLifecycle.Generation);
        RuntimeNightBusinessAutomationGate.Initialize(_mainThreadId, log);
        RuntimeNightBusinessAutomationGate.Refresh();
        _activeSceneName = GetActiveSceneName();
        LoadRepository();
        // 图片由游戏运行时重新提取，不属于安装载荷。统一写入数据根下的缓存目录，
        // 更新插件程序不会替换它；旧插件目录中的缓存不搬移、不删除，保留用于回退。
        // 新目录为空时沿用既有分帧提取流程，已有缓存仍须通过来源和完整性校验。
        var mediaStore = new GameMediaStore(new ModDataPaths(BepInEx.Paths.ConfigPath).GameMediaRoot);
        // 首次安装仍等待真实目录提图；已有缓存只在主菜单依赖/许可证据明确后后台验证一次。
        // 图片 ready 不构造 RuntimeDataCatalog，业务运行时和自动化门禁继续使用自己的真实快照。
        _gameMediaStartupProbe = mediaStore.HasCacheCandidate
            ? new RuntimeGameMediaStartupProbe((reason, count) => ReportGameMediaIdentity("startup", reason, count)) : null;
        _gameMediaService = new GameMediaService(mediaStore, _gameMediaStartupProbe?.Completion);
        // 服务仅在固定作业转换点、资源锁外发布纯托管诊断；不读取 Unity，不逐帧写日志。
        // 日志由既有聚合服务负责开关、容量与异常隔离，事件本身不能成为业务就绪判断。
        _gameMediaService.Diagnostic += diagnostic => AggregateModLogService.AppendSection(
            "game-media", "Game image cache",
            $"marker: MSC-GAME-MEDIA v1; event={diagnostic.Event}; phase={diagnostic.Phase}; " +
            $"completed={diagnostic.Completed}; total={diagnostic.Total}; generation={diagnostic.Generation ?? "none"}; " +
            $"cacheHit={(diagnostic.CacheHit.HasValue ? (diagnostic.CacheHit.Value ? "true" : "false") : "unknown")}; " +
            $"reason={diagnostic.Reason ?? "none"}");
        // 主配置绑定阶段已生成、持久化并回读 Token；控制器仅消费同一份已确认凭据。
        _localApiToken = config.LocalApiToken.Value;
        CompanionProcessLauncher.UpdateConnectionToken(_localApiToken);
        StartLocalApi();
        // 已启用的窗口在启动时确认游戏原生点击路径，避免将 Harmony 注册开销叠加在首单上。
        if (_gameFocusOverlayStore?.Snapshot is { Ready: true, Settings.Enabled: true })
            RuntimeFocusGamePointerGuard.TryInstall(message => log.LogWarning(message));
        RefreshBusinessContext(false);
        RefreshRuntimeState(false);
        PublishLocalApiSnapshot(force: true);
        if (_localApiServer != null)
        {
            CompanionProcessLauncher.TryAutoLaunch(config, log, _localApiToken);
        }
    }

    /// <summary>
    /// Unity 每帧更新入口。
    /// </summary>
    /// <remarks>
    /// 执行顺序很重要：先处理场景变化和待办队列，再刷新订单/运行时快照，最后按节流策略发布到本地 API。
    /// </remarks>
    public void Update()
    {
        if (_disposed || _config == null) return;
        // 开关每帧读取一次。关闭后不计时、不格式化、不保留旧窗口；重新开启从当前时刻计数。
        var enabled = AggregateModLogService.Enabled;
        if (enabled != _performanceDiagnosticsEnabled)
        {
            _performanceDiagnosticsEnabled = enabled;
            // Update 是拥有窗口的 Unity 主线程入口；仅在开关转换时创建一次方法委托。
            // 静态转发按线程和本实例归属隔离，不把后台耗时混进主线程帧关联。
            if (enabled)
            {
                RuntimePerformanceDiagnostics.BindStageRecorder(this, RecordServiceDiagnosticStage, RecordServiceJitStage);
                RuntimeHookPerformanceDiagnostics.Bind(this, static () => Time.frameCount);
                InitializeFirstOrderDiagnostics();
            }
            else
            {
                RuntimePerformanceDiagnostics.ClearStageRecorder(this);
                RuntimeHookPerformanceDiagnostics.Clear(this);
                _firstOrderFrames = null;
            }
            _performanceDiagnostics.Reset(Time.realtimeSinceStartup);
            _updateGapSampler.Reset();
            _frameStallDiagnostics.Reset();
            _gcPauseDiagnostics.Reset();
            _snapshotDiagnosticGate.Reset();
        }
        using var hookFrameWork = RuntimeHookPerformanceDiagnostics.EnterModFrameWork();
        var started = BeginDiagnosticStage();
        var allocatedAtStart = _performanceDiagnosticsEnabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
        if (_performanceDiagnosticsEnabled)
        {
            // 只读取现成会话状态与 CLR 计数。GC 差值属于整个 CLR 进程，不能当成
            // Unity 原生 GC 或此 Mod 独占的停顿证据，也不能因此触发强制回收。
            var gcInfoStarted = BeginDiagnosticStage();
            var gc0 = GC.CollectionCount(0); var gc1 = GC.CollectionCount(1); var gc2 = GC.CollectionCount(2);
            // 计数变化才读取最近已完成GC；该collection暂停不等于当前帧暂停，也非管家独占。
            var gcPause = _gcPauseDiagnostics.Observe(gc0, gc1, gc2);
            var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            _frameStallDiagnostics.BeginFrame(started.Timestamp, Stopwatch.Frequency, _activeSceneName,
                lifecycle.Generation, _runtimeLoaded && Time.timeScale > 0f,
                gc0, gc1, gc2, gcPause, _gcPauseDiagnostics.Capability);
            RuntimeHookPerformanceDiagnostics.BeginInterval(this, lifecycle.Generation,
                lifecycle.IsActive ? _frameStallDiagnostics.CurrentFrameSequence : 0);
            _firstOrderFrames?.Begin(_frameStallDiagnostics.CurrentFrameSequence, started.Timestamp, Stopwatch.Frequency,
                lifecycle.Generation, lifecycle.IsActive && _frameStallDiagnostics.CurrentFrameSequence > 0, EnqueueFirstOrderFrames);
            BindFirstOrderScopes();
            // BeginFrame后才登记，GC探测成本属于当前Update，不能错误归入刚结束的上一帧。
            EndDiagnosticStage("diagnostics.gcInfo", gcInfoStarted);
        }
        RuntimeVisualWorkBudget.BeginFrame();
        try
        {
            UpdateCore();
            // 独立只读显示层复用托管快照与后台已选主方案，不在 Unity 帧内查询推荐。
            var focusStarted = BeginDiagnosticStage();
            try { UpdateGameFocusOverlay(); }
            finally { EndDiagnosticStage("ui.focusOverlay", focusStarted); }
            TickManagedCodePreparation();
        }
        finally
        {
            EndDiagnosticStage("main.update", started);
            if (_performanceDiagnosticsEnabled
                && _updateGapSampler.Observe(started.Timestamp, Stopwatch.Frequency, _activeSceneName,
                    RuntimeNightBusinessLifecycle.Snapshot.Generation,
                    _runtimeLoaded && Time.timeScale > 0f, out var gapMs))
            {
                _performanceDiagnostics.Record("frame.updateGap", gapMs);
            }
            var diagnosticStarted = BeginDiagnosticStage();
            try { FlushPerformanceDiagnostics(); }
            finally
            {
                EndDiagnosticStage("diagnostics.flush", diagnosticStarted);
                // 保留原 main.update 核心阶段便于与历史窗口比较；逐帧关联另记录包含
                // 诊断格式化及后台队列提交的完整入口，避免诊断本身的成本落在计时之外。
                if (_performanceDiagnosticsEnabled)
                {
                    var elapsed = started.ElapsedMilliseconds;
                    var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
                    _frameStallDiagnostics.RecordUpdate(
                        elapsed, allocated);
                    EndFirstOrderFramePart(RuntimeFirstOrderFrameTrace.Stage.Update, started, elapsed, allocated);
                }
            }
        }
    }

    private void UpdateCore()
    {
        if (_disposed || _config == null) return;
        _runtimeUpdateSequence++;
        var phaseStarted = BeginDiagnosticStage();
        ProcessNightBusinessLifecycleChange();
        ProcessRareGuestParticipationStateChange();
        RefreshOnSceneChange();
        EndDiagnosticStage("main.lifecycle", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        TickGameMedia();
        EndDiagnosticStage("main.gameMedia", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        ProcessNightBusinessAutomationGateChange();
        RuntimeScheduledEventDiagnosticCapture.Tick(_mainThreadId);
        EndDiagnosticStage("main.runtimeGates", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        ProcessPendingAvailableMissionReads();
        EndDiagnosticStage("main.availableMissions", phaseStarted);
        if (ShouldGateNightBusinessRuntime())
        {
            ProcessToggleInput();
            FlushPendingLocalApiSnapshot();
            return;
        }

        phaseStarted = BeginDiagnosticStage();
        RefreshOnRuntimeSceneReadinessChange();
        EndDiagnosticStage("main.sceneReadiness", phaseStarted);
        // 已提交动作的事实刷新优先于下一条命令；独立于普通 AutoRefresh 开关。
        // 若读取失败仍保留门禁，已提交料理任务继续走原 ProcessAutomationCookingJobs。
        ProcessCommittedActionRefresh();
        ProcessRuntimeFactEvents();
        phaseStarted = BeginDiagnosticStage();
        ProcessPendingInventoryEdits();
        ProcessPendingInventoryBulkEdits();
        EndDiagnosticStage("main.inventoryEdits", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        ProcessPendingOrderPreparations();
        EndDiagnosticStage("main.orderPreparations", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        ProcessPendingRareGuestInvitations();
        EndDiagnosticStage("main.invitations", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        ProcessAutomationCookingJobs();
        EndDiagnosticStage("main.automationJobs", phaseStarted);
        phaseStarted = BeginDiagnosticStage();
        RefreshBusinessContextOnOrderCaptureChange();
        EndDiagnosticStage("capture.versionRefresh", phaseStarted);
        var periodicStarted = BeginDiagnosticStage();
        MarkActiveBusinessSnapshotDirtyIfDue();
        EndDiagnosticStage("snapshot.activePollDue", periodicStarted);
        EndDiagnosticStage("main.orderCaptureRefresh", phaseStarted);

        ProcessToggleInput();

        FlushPendingLocalApiSnapshot();
        if (!_config.AutoRefreshRuntime.Value || Time.realtimeSinceStartup < _nextAutoRefreshAt) return;
        _nextAutoRefreshAt = Time.realtimeSinceStartup + Math.Max(1f, _config.AutoRefreshSeconds.Value);
        // 同一 Update 刚执行过完整提交后重采时，不再走普通周期重复读一遍。
        // 失败由专用票据限频重试，不用这条周期路径偷偷解除事实门禁。
        if (_committedRefreshAttemptFrame != _runtimeUpdateSequence)
        {
            RefreshBusinessContext(false);
            if (_runtimeFactRefreshFrame != _runtimeUpdateSequence) RefreshRuntimeState(false);
        }
        FlushPendingLocalApiSnapshot();
    }

    private void ProcessNightBusinessLifecycleChange()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (lifecycle.Version == _lastNightBusinessLifecycleVersion) return;

        if (!lifecycle.IsActive) _committedActionRefresh.Reset();

        _lastNightBusinessLifecycleVersion = lifecycle.Version;
        if (lifecycle.Phase == NightBusinessLifecyclePhase.Inactive) return;

        if (lifecycle.IsActive)
        {
            _nextAutoRefreshAt = 0f;
            _nextBusinessRefreshAt = 0f;
            _nextActiveBusinessSnapshotRefreshAt = 0f;
            _nextNormalBusinessRefreshAt = 0f;
            ResetNightBusinessRefreshCache();
            ResetNormalBusinessRefreshCache();
            _status = L(
                $"夜间经营会话已就绪（第 {lifecycle.Generation} 轮）。",
                $"Night-business session {lifecycle.Generation} is ready.");
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene | LocalApiSnapshotDirtyDomain.All, "night business activated", force: true);
            return;
        }

        CancelPendingNightBusinessCommands(lifecycle);
        ClearNightBusinessControllerState(L(
            "夜间经营正在结束；已停止运行时读取和自动化。",
            "Night business is ending; runtime reads and automation have stopped."));
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene | LocalApiSnapshotDirtyDomain.All, "night business closing", force: true);
    }

    /// <summary>
    /// 即使关闭普通自动刷新或尚未连接客户端，也独立推进首次资源初始化。
    /// 尚无目录时只沿用已有场景/运行时就绪检查和五秒目录重试，绝不扫描场景对象。
    /// 提取器每帧最多读取一个精确目录实体；磁盘和摘要核验由纯托管后台任务负责。
    /// </summary>
    private void TickGameMedia()
    {
        if (_gameMediaService == null) return;
        _gameMediaStartupProbe?.Tick();
        if (!_runtimeDataCatalog.IsComplete && Time.realtimeSinceStartup >= _nextGameMediaCatalogCheckAt)
        {
            // 连就绪探针也放在重试节流内，避免启动等待期间每帧重新访问原生单例。
            _nextGameMediaCatalogCheckAt = Time.realtimeSinceStartup + RuntimeDataCatalogRetrySeconds;
            if (!ShouldGateNightBusinessRuntime()
                && CanReadRuntimeStateInCurrentScene(_activeSceneName, out _)
                && RuntimeReflectionRecommendationStateProvider.CanReadRuntimeState(out _))
                TryRefreshRuntimeDataCatalog();
        }
        if (_runtimeDataCatalog.IsComplete && !ReferenceEquals(_gameMediaCatalog, _runtimeDataCatalog))
        {
            _gameMediaCatalog = _runtimeDataCatalog;
            _gameMediaService.Configure(new RuntimeGameMediaExtractor(_runtimeDataCatalog,
                (reason, count) => ReportGameMediaIdentity("catalog", reason, count)));
        }
        _gameMediaService.Tick();
    }

    /// <summary>
    /// 每次来源探测仅终结时记录一条诊断。原因码由图片模块固定提供，不输出平台许可内容、
    /// 路径或异常正文；后台来源核验可直接调用线程安全的聚合日志，不回调 Unity 主线程。
    /// </summary>
    private static void ReportGameMediaIdentity(string stage, string reason, int bundleCount)
        => AggregateModLogService.AppendSection("game-media", "Game image source identity",
            $"marker: MSC-GAME-MEDIA-SOURCE v1; stage={stage}; reason={reason}; " +
            $"bundles={bundleCount}; limit={GameMediaSourceIdentity.MaximumBundleFiles}");

    private void CancelPendingNightBusinessCommands(NightBusinessLifecycleSnapshot lifecycle)
    {
        var cancellation = new OperationCanceledException(
            $"Night-business session {lifecycle.Generation} entered {lifecycle.Phase}.");
        CancelPendingMainThreadCommands(_pendingInventoryEdits, _inventoryEditLock, cancellation);
        CancelPendingMainThreadCommands(_pendingInventoryBulkEdits, _inventoryEditLock, cancellation);
        _automationCommandFence.RunExclusive(_ =>
        {
            while (_pendingOrderPreparations.Count > 0)
            {
                _pendingOrderPreparations.Dequeue().Cancel(cancellation);
            }
            return 0;
        });
        CancelPendingMainThreadCommands(_pendingAvailableMissionReads, _availableMissionReadLock, cancellation);
        CancelPendingMainThreadCommands(_pendingRareGuestInvitations, _rareGuestInvitationLock, cancellation);
    }

    private bool ShouldGateNightBusinessRuntime()
    {
        return IsNightBusinessScene(_activeSceneName) && !RuntimeNightBusinessLifecycle.IsActive;
    }

    private void ProcessNightBusinessAutomationGateChange()
    {
        var gate = RuntimeNightBusinessAutomationGate.Refresh();
        if (gate.Version == _lastNightBusinessAutomationGateVersion) return;

        _lastNightBusinessAutomationGateVersion = gate.Version;
        if (string.Equals(
                gate.BlockReason,
                RuntimeNightBusinessAutomationGate.TutorialActiveReason,
                StringComparison.Ordinal))
        {
            var releasedJobs = RuntimeOrderPreparationService.ClearAutomationCookingJobs(
                RuntimeNightBusinessAutomationGate.TutorialActiveReason);
            _status = releasedJobs > 0
                ? $"当前为教学经营，自动化已暂停；已释放 {releasedJobs} 个自动料理任务的 Mod 所有权。"
                : "当前为教学经营，自动化已暂停。";
        }
        else if (string.Equals(
                     gate.BlockReason,
                     RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason,
                     StringComparison.Ordinal)
                 && RuntimeNightBusinessLifecycle.IsActive)
        {
            _status = "暂时无法严格确认教学状态，自动化保持暂停，厨具和成品未被改动。";
        }

        MarkLocalApiSnapshotDirty(
            LocalApiSnapshotDirtyDomain.Automation | LocalApiSnapshotDirtyDomain.Scene,
            "night business automation gate changed",
            force: true);
    }

    /// <summary>
    /// 在订单 Hook 版本变化后防抖刷新对应经营上下文。
    /// </summary>
    private void RefreshBusinessContextOnOrderCaptureChange()
    {
        if (ShouldGateNightBusinessRuntime()) return;
        if (_config == null || !_config.AutoRefreshRuntime.Value) return;

        var specialVersion = SpecialOrderRuntimeCapture.ChangeVersion;
        if (specialVersion != _lastSpecialOrderChangeVersion)
        {
            _lastSpecialOrderChangeVersion = specialVersion;
            if (!_specialOrderRefreshPending)
                _nextSpecialOrderRefreshAt = Time.realtimeSinceStartup + SpecialOrderRefreshDebounceSeconds;
            _specialOrderRefreshPending = true;
        }

        var normalVersion = NormalOrderRuntimeCapture.ChangeVersion;
        if (normalVersion != _lastNormalOrderChangeVersion)
        {
            _lastNormalOrderChangeVersion = normalVersion;
            if (!_normalOrderRefreshPending)
                _nextNormalOrderCaptureRefreshAt = Time.realtimeSinceStartup + SpecialOrderRefreshDebounceSeconds;
            _normalOrderRefreshPending = true;
        }

        var specialBusinessVersion = RuntimeSpecialBusinessContextService.ChangeVersion;
        if (specialBusinessVersion != _lastSpecialBusinessChangeVersion)
        {
            _lastSpecialBusinessChangeVersion = specialBusinessVersion;
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.SpecialBusiness, "special business changed");
        }

        var now = Time.realtimeSinceStartup;
        if (_specialOrderRefreshPending && now >= _nextSpecialOrderRefreshAt)
        {
            _specialOrderRefreshPending = false;
            using (RuntimePerformanceDiagnostics.MeasureStage("capture.changed.rare"))
                RefreshBusinessContext(false, force: true, reconcileFacts: false);
            return;
        }

        if (_normalOrderRefreshPending && now >= _nextNormalOrderCaptureRefreshAt)
        {
            _normalOrderRefreshPending = false;
            using (RuntimePerformanceDiagnostics.MeasureStage("capture.changed.normal"))
                RefreshNormalBusinessContext(force: true, reconcileFacts: false);
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.NormalBusiness, "normal order capture changed");
        }
    }

    /// <summary>
    /// 处理游戏场景切换导致的运行时状态失效。
    /// </summary>
    /// <remarks>
    /// 不同场景可读取的数据范围不同。离开经营或进入准备界面时需要清理夜间对象，避免伴随窗口继续使用过期引用。
    /// </remarks>
    private void RefreshOnSceneChange()
    {
        if (_config == null) return;

        var sceneName = GetActiveSceneName();
        if (string.Equals(sceneName, _activeSceneName, StringComparison.Ordinal)) return;

        _activeSceneName = sceneName;
        ResetEventFactCaches();
        CancelPendingMainThreadCommands(
            _pendingAvailableMissionReads,
            _availableMissionReadLock,
            new OperationCanceledException("Scene changed before the available-mission read started."));
        if (IsNonGameplayScene(sceneName) || IsNightBusinessScene(sceneName))
        {
            RuntimeSceneReadinessCapture.ClearForSceneChange(sceneName);
        }

        _nextAutoRefreshAt = 0f;
        _nextBusinessRefreshAt = 0f;
        _nextActiveBusinessSnapshotRefreshAt = 0f;
        ResetRuntimeRetryDelays();
        _lastPublishedRuntimeDataSignature = "";
        _businessFallbackState = null;
        _normalBusinessContext = null;
        _nextNormalBusinessRefreshAt = 0f;
        ResetNightBusinessRefreshCache();
        ResetNormalBusinessRefreshCache();

        if (IsIzakayaPrepActive(sceneName))
        {
            ClearNightBusinessRuntime(L(
                "经营准备界面正在初始化；暂不读取夜间经营对象。",
                "Izakaya prep is initializing; night-business objects are not read yet."));
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene, "entered izakaya prep", force: true);
            return;
        }

        if (IsNonGameplayScene(sceneName))
        {
            ClearLoadedRuntime(L(
                "当前游戏运行时数据不可用：当前处于非游戏内页面。",
                "Live game runtime data unavailable: this is not an in-game page."));
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene, "entered non-game scene", force: true);
            return;
        }

        _status = L(
            "已切换场景，正在刷新游戏数据。",
            "Scene changed. Refreshing game data.");
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene, "scene changed", force: true);
    }

    /// <summary>
    /// 响应运行时场景就绪探针变化，使未完成的目录读取立即重试并清理动态快照缓存。
    /// </summary>
    private void RefreshOnRuntimeSceneReadinessChange()
    {
        var menuVersion = RuntimeSceneReadinessCapture.PrepMenuVersion;
        if (menuVersion != _lastPrepMenuVersion)
        {
            _lastPrepMenuVersion = menuVersion;
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene, "prep menu validation changed");
        }
        var version = RuntimeSceneReadinessCapture.ChangeVersion;
        if (version == _lastRuntimeSceneReadinessVersion) return;

        _lastRuntimeSceneReadinessVersion = version;
        _nextAutoRefreshAt = 0f;
        ResetRuntimeRetryDelays();
        _lastPublishedRuntimeDataSignature = "";
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Scene | LocalApiSnapshotDirtyDomain.RuntimeData, "runtime scene readiness changed", force: true);
    }

    private void ResetRuntimeRetryDelays()
    {
        _nextRuntimeDataCatalogRefreshAt = 0f;
        if (_runtimeMappedGuestSnapshot?.IsComplete != true)
        {
            RuntimeMappedGuestCatalog.ResetSnapshot();
        }

        if (!_runtimeDataCatalog.IsComplete)
        {
            RuntimeStaticDataCatalog.ResetSnapshot();
        }

        SpecialOrderRuntimeCapture.ResetAttachRetryDelay();
        NormalOrderRuntimeCapture.ResetAttachRetryDelay();
    }

    /// <summary>
    /// 检测键盘或手柄快捷键是否触发伴随窗口显隐。
    /// </summary>
    /// <remarks>
    /// 手柄右摇杆按下在新旧输入系统中的表现不同，因此额外通过 InputSystem 反射读取 pressed/held 状态。
    /// </remarks>
    private bool IsTogglePressed()
    {
        if (_config == null) return false;
        if (Input.GetKeyDown(_config.ToggleKey.Value)) return true;

        var legacyHeld = Input.GetKey(_config.ControllerToggleKey.Value);
        var legacyPressed = Input.GetKeyDown(_config.ControllerToggleKey.Value);
        var inputSystem = _config.ControllerToggleKey.Value == KeyCode.JoystickButton9
            ? CaptureInputSystemRightStick()
            : default;
        return _controllerToggleState.Update(
            legacyHeld || inputSystem.Held,
            legacyPressed || inputSystem.PressedThisFrame);
    }

    private ControllerButtonSnapshot CaptureInputSystemRightStick()
    {
        try
        {
            if (!TryResolveInputSystemRightStick()) return default;

            var current = _inputSystemCurrentProperty?.GetValue(null);
            if (current == null) return default;
            var rightStickButton = _inputSystemRightStickButtonProperty?.GetValue(current);
            if (rightStickButton == null) return default;

            return new ControllerButtonSnapshot(
                _inputSystemIsPressedProperty?.GetValue(rightStickButton) is true,
                _inputSystemWasPressedProperty?.GetValue(rightStickButton) is true);
        }
        catch (Exception ex)
        {
            if (!_inputSystemReadFailureLogged)
            {
                _inputSystemReadFailureLogged = true;
                _log?.LogDebug($"Input System right-stick read failed; legacy input remains active: {ex.Message}");
            }
            return default;
        }
    }

    private bool TryResolveInputSystemRightStick()
    {
        if (_inputSystemReflectionReady) return true;

        var gamepadType = Type.GetType("UnityEngine.InputSystem.Gamepad, Unity.InputSystem");
        _inputSystemCurrentProperty = gamepadType?.GetProperty("current");
        _inputSystemRightStickButtonProperty = gamepadType?.GetProperty("rightStickButton");
        var buttonType = _inputSystemRightStickButtonProperty?.PropertyType;
        _inputSystemWasPressedProperty = buttonType?.GetProperty("wasPressedThisFrame");
        _inputSystemIsPressedProperty = buttonType?.GetProperty("isPressed");
        _inputSystemReflectionReady = _inputSystemCurrentProperty != null
            && _inputSystemRightStickButtonProperty != null
            && _inputSystemWasPressedProperty != null
            && _inputSystemIsPressedProperty != null;
        return _inputSystemReflectionReady;
    }

    private readonly record struct ControllerButtonSnapshot(bool Held, bool PressedThisFrame);

    /// <summary>
    /// Unity LateUpdate 入口，用于厨具和置顶列表项等需要等待普通 Update 后再执行的视觉效果。
    /// </summary>
    public void LateUpdate()
    {
        if (_disposed || ShouldGateNightBusinessRuntime()) return;
        using var hookFrameWork = RuntimeHookPerformanceDiagnostics.EnterModFrameWork();
        BindFirstOrderScopes();
        var totalStarted = BeginDiagnosticStage();
        var allocatedAtStart = _performanceDiagnosticsEnabled ? GC.GetAllocatedBytesForCurrentThread() : 0;
        try { LateUpdateCore(); }
        finally
        {
            EndDiagnosticStage("main.lateUpdate", totalStarted);
            if (_performanceDiagnosticsEnabled)
            {
                var elapsed = totalStarted.ElapsedMilliseconds;
                var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
                _frameStallDiagnostics.RecordLateUpdate(
                    elapsed, allocated);
                EndFirstOrderFramePart(RuntimeFirstOrderFrameTrace.Stage.LateUpdate, totalStarted, elapsed, allocated);
            }
        }
    }

    /// <summary>视觉服务顺序保持不变；完整范围的计时与分配由外层 finally 保证收尾。</summary>
    private void LateUpdateCore()
    {
        var started = BeginDiagnosticStage();
        RuntimeUiPinningService.Tick();
        EndDiagnosticStage("ui.pinning", started);
        started = BeginDiagnosticStage();
        RuntimeCookerHighlightService.Tick();
        EndDiagnosticStage("ui.cookerHighlight", started);
        started = BeginDiagnosticStage();
        RuntimeSeatHighlightService.Tick();
        EndDiagnosticStage("ui.seatHighlight", started);
        started = BeginDiagnosticStage();
        RuntimeOrderHighlightService.Tick();
        EndDiagnosticStage("ui.orderHighlight", started);
        started = BeginDiagnosticStage();
        RuntimeThrowDeliverOrderHighlightService.Tick();
        EndDiagnosticStage("ui.throwDeliverHighlight", started);
        started = BeginDiagnosticStage();
        RuntimePinnedListHighlightService.Tick();
        EndDiagnosticStage("ui.pinnedListHighlight", started);
    }

    /// <summary>
    /// 停止本地 API、通知伴随窗口退出并清理运行时视觉状态。
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        RuntimeVisualWorkBudget.Reset();
        _managedCodePreparation?.Dispose();
        _firstOrderFrames?.Finish(EnqueueFirstOrderFrames);
        _firstOrderFrames = null;
        _managedCodePreparation = null;
        DisposeGameFocusOverlay();
        RuntimeFocusGamePointerGuard.Uninstall();
        RuntimePerformanceDiagnostics.ClearStageRecorder(this);
        FlushHookPerformanceWindow();
        RuntimeHookPerformanceDiagnostics.Clear(this);
        _gameMediaService?.Dispose();
        CompanionProcessLauncher.TryNotifyExit(_log);
        var disposedException = new ObjectDisposedException(nameof(StewardOverlayController));
        CancelPendingMainThreadCommands(_pendingInventoryEdits, _inventoryEditLock, disposedException);
        CancelPendingMainThreadCommands(_pendingInventoryBulkEdits, _inventoryEditLock, disposedException);
        _automationCommandFence.RunExclusive(_ =>
        {
            while (_pendingOrderPreparations.Count > 0)
            {
                _pendingOrderPreparations.Dequeue().Cancel(new ObjectDisposedException(nameof(StewardOverlayController)));
            }
            return 0;
        });
        CancelPendingMainThreadCommands(_pendingAvailableMissionReads, _availableMissionReadLock, disposedException);
        CancelPendingMainThreadCommands(_pendingRareGuestInvitations, _rareGuestInvitationLock, disposedException);
        _localApiServer?.Dispose();
        _localApiServer = null;
        RuntimeUiPinningService.Abandon("controller disposed");
        RuntimeTargetRecipeVariantService.RetireForShutdown("controller disposed");
        RuntimeCookerHighlightService.Abandon("controller disposed");
        RuntimeSeatHighlightService.Dispose("controller disposed");
        RunOrderHighlightDisposalNoThrow(
            "HUD",
            () => RuntimeOrderHighlightService.Dispose("controller disposed"));
        RunOrderHighlightDisposalNoThrow(
            "throw-delivery panel",
            () => RuntimeThrowDeliverOrderHighlightService.Dispose("controller disposed"));
        RuntimePinnedListHighlightService.Abandon("controller disposed");
        AggregateModLogService.Shutdown();
    }

    private void RunOrderHighlightDisposalNoThrow(string surface, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            try
            {
                _log?.LogWarning($"Failed to dispose the {surface} order-highlight surface without affecting the other surface: {ex.GetBaseException().Message}");
            }
            catch
            {
                // Diagnostics must not prevent the remaining runtime visual from being released.
            }
        }
    }

    private void ProcessToggleInput()
    {
        if (_config == null || _log == null || !IsTogglePressed()) return;
        CompanionProcessLauncher.TryToggleOrLaunch(_config, _log, _localApiToken);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(StewardOverlayController));
    }

    private void ThrowIfNightBusinessRuntimeUnavailable()
    {
        if (!ShouldGateNightBusinessRuntime()) return;
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        throw new InvalidOperationException(
            $"Night-business runtime is unavailable: phase={lifecycle.Phase}, generation={lifecycle.Generation}.");
    }

    private static void CancelPendingMainThreadCommands<TCommand>(
        Queue<TCommand> queue,
        object syncRoot,
        Exception cancellation)
        where TCommand : IMainThreadCommand
    {
        lock (syncRoot)
        {
            while (queue.Count > 0)
            {
                queue.Dequeue().Cancel(cancellation);
            }
        }
    }

    /// <summary>
    /// 初始化运行时数据仓库状态。
    /// </summary>
    /// <remarks>
    /// 当前版本静态数据优先来自游戏运行时目录，因此这里不会立即读取仓库内 JSON 数据，
    /// 而是进入“等待实时数据”的状态。
    /// </remarks>
    private void LoadRepository()
    {
        try
        {
            _repository = DataRepository.Empty();
            _runtimeDataCatalog = RuntimeDataCatalog.Empty("waiting for live game runtime data");
            _runtimeMappedGuestSnapshot = null;
            _runtimeStaticDataSnapshot = null;
            _state = null;
            _businessFallbackState = null;
            _runtimeLoaded = false;
            _businessContext = null;
            _normalBusinessContext = null;
            ResetNightBusinessRefreshCache();
            ResetNormalBusinessRefreshCache();
            _runtimeSource = "";
            _lastRuntimeErrorMessage = "";
            _lastRuntimeCatalogLogStatus = "";
            _runtimeStateSignature = "";
            _lastRuntimeReadUtc = DateTime.MinValue;
            _status = L(
                "等待游戏运行时数据；当前页面需要运行时数据就绪。",
                "Waiting for live game runtime data; this page requires runtime data to be ready.");
        }
        catch (Exception ex)
        {
            _status = L($"数据加载失败：{ex.Message}", $"Failed to load data: {ex.Message}");
            _log?.LogError(ex);
        }
    }

    /// <summary>
    /// 刷新推荐系统所需的游戏运行时基础状态。
    /// </summary>
    /// <param name="manual">是否由用户手动触发刷新，用于决定状态提示和日志强度。</param>
    /// <remarks>
    /// 本方法读取库存、解锁料理、流行 Tag、厨具和日间状态，并将配置覆盖项应用到推荐状态。
    /// 读取失败时不会清空已加载状态，除非当前场景明确不再允许使用旧运行时数据。
    /// </remarks>
    private void RefreshRuntimeState(bool manual) => TryRefreshRuntimeState(manual);

    /// <summary>
    /// 返回值只证明本次实际读取成功，不能由仍保留的 _state/_runtimeLoaded 推断。
    /// 失败时旧数据仍可展示，但 InventoryReadReady 必须撤销；提交后事实门禁不会据此恢复。
    /// </summary>
    private bool TryRefreshRuntimeState(bool manual, bool reconcileInventory = true, bool changedFactsOnly = false)
    {
        _lastRuntimeReadUtc = DateTime.MinValue;
        if (_repository == null || _config == null) return false;
        if (ShouldGateNightBusinessRuntime()) return false;
        EnsureEventFactGeneration(RuntimeNightBusinessLifecycle.Generation);
        _runtimeFactRefreshFrame = _runtimeUpdateSequence;

        var stopwatch = Stopwatch.StartNew();
        try
        {
            _activeSceneName = GetActiveSceneName();
            if (!CanReadRuntimeStateInCurrentScene(_activeSceneName, out var sceneWaitReason))
            {
                if (IsNonGameplayScene(_activeSceneName))
                {
                    ClearLoadedRuntime(sceneWaitReason);
                }
                else if (IsIzakayaPrepActive(_activeSceneName) || IsNightBusinessScene(_activeSceneName))
                {
                    ClearNightBusinessRuntime(sceneWaitReason);
                }
                else
                {
                    _status = sceneWaitReason;
                }

                return false;
            }

            if (RuntimeReflectionRecommendationStateProvider.CanReadRuntimeState(out var runtimeReason))
            {
                var changedOnly = changedFactsOnly && !manual && CanReadChangedRuntimeFacts();
                if (!changedOnly)
                {
                    // 完整读取一旦失败，不能在后续窄事件中把旧规则恢复为新鲜完整事实。
                    InvalidateRuntimeFactBaseline();
                    var catalogRefresh = TryRefreshRuntimeDataCatalog();
                    if (!catalogRefresh.IsReady)
                    {
                        SetRuntimeCatalogWaitingState(catalogRefresh);
                        return false;
                    }
                    RefreshMissionPresentations();
                }
                var includePlacedCookers = !IsIzakayaPrepActive(_activeSceneName) && IsNightBusinessScene(_activeSceneName);
                var includeDaySceneState = ShouldReadDaySceneRuntimeState();
                var runtimeProvider = new RuntimeReflectionRecommendationStateProvider(
                    _repository,
                    includePlacedCookers,
                    includeDaySceneState);
                var previousSource = _runtimeSource;
                var inventoryTicket = RuntimeInventoryChangeObserver.Capture(RuntimeNightBusinessLifecycle.Generation);
                var inventoryPlan = new RuntimeInventoryReadPlan(inventoryTicket.SessionGeneration, inventoryTicket.Revision,
                    inventoryTicket.HooksReady, inventoryTicket.InFlight, inventoryTicket.FullRefreshRequired,
                    inventoryTicket.IngredientIds, inventoryTicket.BeverageIds);
                // 独立校准截止时间不会被连续事件推迟：即使每次普通周期恰好与事件读取同帧，
                // 事件入口仍必须在到期时执行全量核对，防止漏通知的数量永久留在镜像中。
                var fullInventory = IsInventoryReconciliationDue(manual, reconcileInventory);
                var cookerVersionBefore = RuntimeCookingGenerationTracker.ChangeVersion;
                var readCookers = includePlacedCookers && (!changedOnly || _cookerFactsPending
                    || cookerVersionBefore != _lastCookerFactVersion);
                var nextRuntimeState = changedOnly
                    ? Measure("runtime.loadChangedState", () => runtimeProvider.LoadChangedState(_runtimeFactBaseline!,
                        _inventoryFacts, inventoryPlan, () => IsInventoryTicketCurrent(inventoryTicket), fullInventory, readCookers))
                    : Measure("runtime.loadState", () => runtimeProvider.LoadState(_inventoryFacts,
                        inventoryPlan, () => IsInventoryTicketCurrent(inventoryTicket), fullInventory));
                if (runtimeProvider.LastInventoryFacts == null
                    || !IsInventoryTicketCurrent(inventoryTicket)
                    || !RuntimeInventoryChangeObserver.TryAcknowledge(inventoryTicket, runtimeProvider.LastInventoryFacts.FullRead))
                {
                    _inventoryFacts.Invalidate();
                    throw new InvalidOperationException("库存事实在读取期间改变，等待重新同步。");
                }
                CompleteInventoryReconciliation(runtimeProvider.LastInventoryFacts.FullRead);
                nextRuntimeState.NightCookingRules = includePlacedCookers ? SampleNightRules() : NightCookingRules.Inactive;
                RememberRuntimeFacts(nextRuntimeState, completeRuntimeRead: !changedOnly);
                CompleteCookerFactRead(cookerVersionBefore, readCookers, nextRuntimeState.PlacedCookerSnapshotComplete);
                RecordPerformanceEntries("runtime.", runtimeProvider.PerformanceMs);
                ApplyConfigOverrides(nextRuntimeState);
                var nextRuntimeSignature = BuildRecommendationStateSignature(nextRuntimeState);
                var stateChanged = _state == null
                    || !string.Equals(_runtimeStateSignature, nextRuntimeSignature, StringComparison.Ordinal);
                if (stateChanged)
                {
                    _state = nextRuntimeState;
                    _runtimeStateSignature = nextRuntimeSignature;
                    _businessFallbackState = null;
                }

                _runtimeLoaded = true;
                _runtimeSource = runtimeProvider.Description;
                _lastRuntimeErrorMessage = "";
                _lastRuntimeReadUtc = DateTime.UtcNow;
                var sourceChanged = !string.Equals(previousSource, runtimeProvider.Description, StringComparison.OrdinalIgnoreCase);
                var sourceLabel = FormatSourceDescription(runtimeProvider.Description);
                _status = manual || sourceChanged
                    ? L($"已读取游戏实时数据：{sourceLabel}", $"Live game data loaded: {sourceLabel}")
                    : L($"游戏实时数据已刷新：{sourceLabel}", $"Live game data refreshed: {sourceLabel}");
                return true;
            }

            ClearLoadedRuntime(manual
                ? L($"无法读取游戏实时数据：{RuntimeReasonZh(runtimeReason)}", $"Cannot read live game data: {runtimeReason}")
                : L("当前游戏运行时数据不可用。进入游戏后会自动读取实时数据。", "Live game runtime data is unavailable. It will be detected after entering the game."));
        }
        catch (InvalidOperationException ex) when (string.Equals(
                   ex.Message,
                   "Game runtime data is empty; game progress may not be loaded.",
                   StringComparison.Ordinal))
        {
            _status = L(
                "基础运行时数据暂不可用；经营中页会继续读取稀客和点单。",
                "Base runtime data is temporarily unavailable; Service will keep reading rare customers and orders.");
            if (!_runtimeLoaded) _state = null;
            _runtimeSource = "";
            if (!_runtimeLoaded)
            {
                _runtimeStateSignature = "";
            }

            _lastRuntimeReadUtc = DateTime.MinValue;
        }
        catch (Exception ex)
        {
            _status = L($"读取游戏实时数据失败：{RuntimeReasonZh(ex.Message)}", $"Failed to load live game data: {ex.Message}");
            if (!_runtimeLoaded)
            {
                _state = null;
                _runtimeStateSignature = "";
            }

            LogRuntimeError(ex, manual);
        }
        finally
        {
            RecordPerformance("refresh.runtime", stopwatch.Elapsed);
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Runtime | LocalApiSnapshotDirtyDomain.RuntimeData, "runtime refreshed");
        }
        return false;
    }

    /// <summary>
    /// 刷新夜晚经营上下文，包括稀客订单和普客订单。
    /// </summary>
    /// <param name="manual">是否由用户手动触发。</param>
    /// <param name="force">是否跳过缓存时间立即读取。</param>
    private void RefreshBusinessContext(bool manual, bool force = false, bool reconcileFacts = true)
    {
        if (_repository == null || _config == null) return;
        if (ShouldGateNightBusinessRuntime()) return;
        if (!manual && !force && _businessContext != null && Time.realtimeSinceStartup < _nextBusinessRefreshAt
            && (!_businessContext.OrdersReadComplete || !IsOrderFactReconciliationDue(normal: false))) return;

        _nextBusinessRefreshAt = Time.realtimeSinceStartup + Math.Max(1f, _config.AutoRefreshSeconds.Value);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            _activeSceneName = GetActiveSceneName();
            if (IsNonGameplayScene(_activeSceneName))
            {
                _businessContext = new NightBusinessContext
                {
                    Error = L("当前存档未加载：处于非游戏内页面。", "Current save is not loaded: this is not an in-game page."),
                };
                return;
            }

            if (IsIzakayaPrepActive(_activeSceneName))
            {
                ClearNightBusinessRuntime(L(
                    "经营准备界面正在初始化；当前无经营场景。",
                    "Izakaya prep is initializing; no active business scene."));
                return;
            }

            if (!IsNightBusinessScene(_activeSceneName))
            {
                ClearNightBusinessRuntime(L("当前不在夜晚经营场景。", "Not in a night business scene."));
                if (manual) _status = L("当前无经营场景。", "No active business scene.");
                return;
            }

            // Aggregate logging should not disable runtime-capture based caching during normal polling.
            // Full candidate diagnostics are intentionally limited to manual refreshes.
            var diagnosticsEnabled = AggregateModLogService.Enabled && manual;
            var specialOrderVersion = SpecialOrderRuntimeCapture.ChangeVersion;
            if (CanReuseNightBusinessContext(manual, force, diagnosticsEnabled, specialOrderVersion))
            {
                return;
            }

            var provider = new NightBusinessReflectionProvider(
                _repository,
                diagnosticsEnabled,
                _activeSceneName,
                _runtimeMappedGuestSnapshot,
                _runtimeStaticDataSnapshot);
            var fullOrderFacts = reconcileFacts || manual || IsOrderFactReconciliationDue(normal: false);
            _businessContext = Measure("business.rare.total", () => provider.LoadContext(fullOrderFacts));
            CompleteOrderFactReconciliation(normal: false, fullOrderFacts, _businessContext.OrdersReadComplete);
            _rareContextReadRevision++;
            RecordOrderArrivals(_businessContext);
            // 完成上一单会立即刷新此集合，而HTTP快照有独立发布节流。调度身份必须在
            // 同一读取边界对齐，避免下一帧拿“新订单集合 + 旧参与队列”误拒绝后续订单。
            // 只对刚读取的托管数据做幂等对账，不增加Unity读取、不放宽完整性或人工暂停规则。
            ReconcileRareGuestParticipation(RuntimeNightBusinessLifecycle.Snapshot, _businessContext);
            _businessContextSpecialOrderVersion = specialOrderVersion;
            _businessContextSceneName = _activeSceneName;
            _nextStableBusinessContextRescanAt = Time.realtimeSinceStartup + StableBusinessContextRescanSeconds;
            RecordPerformanceEntries("business.rare.", provider.PerformanceMs);
            RefreshNormalBusinessContext(force: manual, reconcileFacts: reconcileFacts || manual);
            if (manual)
            {
                _status = _businessContext.Orders.Count > 0
                    ? L($"已读取经营订单：{_businessContext.Orders.Count} 条。", $"Service orders loaded: {_businessContext.Orders.Count}.")
                    : L("尚未检测到稀客点单。", "No rare-customer order detected yet.");
            }
        }
        catch (Exception ex)
        {
            _businessContext = new NightBusinessContext
            {
                Error = ex.Message,
            };
            if (manual) _status = L($"读取经营订单失败：{ex.Message}", $"Failed to read service orders: {ex.Message}");
            _log?.LogError(ex);
        }
        finally
        {
            RecordPerformance("refresh.business", stopwatch.Elapsed);
            MarkLocalApiSnapshotDirty(
                LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.NormalBusiness | LocalApiSnapshotDirtyDomain.SpecialBusiness,
                "business context refreshed");
        }
    }

    private bool CanReuseNightBusinessContext(
        bool manual,
        bool force,
        bool diagnosticsEnabled,
        long specialOrderVersion)
    {
        if (manual || force || diagnosticsEnabled) return false;
        if (IsOrderFactReconciliationDue(normal: false)) return false;
        if (_businessContext == null || !HasActiveNightBusinessContext(_businessContext)) return false;
        if (!string.Equals(_businessContextSceneName, _activeSceneName, StringComparison.Ordinal)) return false;
        if (_businessContextSpecialOrderVersion != specialOrderVersion) return false;
        return Time.realtimeSinceStartup < _nextStableBusinessContextRescanAt;
    }

    /// <summary>
    /// 启动本地 API，并把需要回到主线程执行的动作注入服务器。
    /// </summary>
    private void StartLocalApi()
    {
        if (_config == null || _log == null || !_config.LocalApiEnabled.Value) return;

        try
        {
            var customRecipeStore = new CustomRecipeStore(CustomRecipeStore.ResolvePath(), _log);
            var deviceAuthorityStore = new CompanionDeviceAuthorityStore(
                CompanionDeviceAuthorityStore.ResolvePath(),
                _log);
            _gameFocusOverlayStore = new GameFocusOverlayStore(
                new ModDataPaths(BepInEx.Paths.ConfigPath).GameFocusOverlayPath,
                message => _log.LogWarning(message),
                static receipt =>
                {
                    // 只记录游戏内把手的松手结果。普通设置写入、逐像素拖动和稳定帧均不生成记录。
                    if (AggregateModLogService.Enabled)
                        AggregateModLogService.AppendSection("ui.focus-layout", "Game focus window layout", receipt.Describe());
                });

            _localApiServer = new LocalApiServer(
                _config.LocalApiLanEnabled.Value,
                _config.LocalApiLanHost.Value,
                _config.LocalApiPort.Value,
                MystiaStewardCompanionPlugin.PluginVersion,
                _localApiToken,
                GetLocalApiLogSettings,
                UpdateLocalApiLogSettings,
                UpdateBepInExConsoleVisibility,
                GetLocalApiConnectionConfig,
                UpdateLocalApiConnectionConfig,
                OpenLocalApiLogFolder,
                EditInventoryFromLocalApi,
                EditInventoryBulkFromLocalApi,
                PrepareOrderFromLocalApi,
                CompleteOrderFromLocalApi,
                CompleteNormalOrderFromLocalApi,
                GetAutomationCommandEpoch(),
                AdvanceAutomationCommandEpoch,
                AcknowledgeAutomationSafetyBarrierFromLocalApi,
                ReadAvailableMissionsFromLocalApi,
                _availableMissionState.Snapshot,
                ListRareGuestInvitationsFromLocalApi,
                InviteAllRareGuestsFromLocalApi,
                InviteRareGuestFromLocalApi,

                customRecipeStore,
                deviceAuthorityStore,
                _log,
                _gameMediaService,
                focusOverlayStore: _gameFocusOverlayStore);
            _localApiServer.Start();
        }
        catch (Exception ex)
        {
            _localApiServer?.Dispose();
            _localApiServer = null;
            _status = L(
                $"本地 API 启动失败：{ex.Message}",
                $"Local API failed to start: {ex.Message}");
            _log.LogWarning($"Local API failed to start: {ex}");
        }
    }

    /// <summary>
    /// 构建并发布本地 API 快照。
    /// </summary>
    /// <param name="force">是否忽略节流和内容签名，强制写入最新快照。</param>
    /// <remarks>
    /// 快照是伴随窗口的主要数据来源。为降低经营中帧耗，本方法会做节流、内容签名去重和大体积运行时目录的间隔发布。
    /// </remarks>
    private void PublishLocalApiSnapshot(bool force = false)
    {
        if (_localApiServer == null) return;
        if (!force && Time.realtimeSinceStartup < _nextLocalApiSnapshotPublishAt)
        {
            _localApiSnapshotPublishPending = true;
            return;
        }

        var dirtyDomains = _localApiSnapshotDirtyDomains == LocalApiSnapshotDirtyDomain.None
            ? (force ? LocalApiSnapshotDirtyDomain.All : LocalApiSnapshotDirtyDomain.Runtime)
            : _localApiSnapshotDirtyDomains;
        var dirtyReason = string.IsNullOrWhiteSpace(_localApiSnapshotDirtyReason)
            ? (force ? "forced publish" : "direct publish")
            : _localApiSnapshotDirtyReason;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            _nextLocalApiSnapshotPublishAt = Time.realtimeSinceStartup + LocalApiSnapshotPublishMinIntervalSeconds;
            var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
            var nightRuntimeGated = IsNightBusinessScene(_activeSceneName) && !lifecycle.IsActive;
            var runtimeBasicsLoaded = !nightRuntimeGated && HasRuntimeBasicsLoaded();
            var publishedState = !nightRuntimeGated && CanPublishRecommendationState()
                ? _state ?? (_businessContext?.Orders.Count > 0 ? GetBusinessRecommendationState() : null)
                : null;
            var dayMap = nightRuntimeGated ? (Label: "", Name: "") : ReadActiveDayMapForSnapshot();
            var runtimeDataInfo = PublishRuntimeDataCatalogForLocalApi(force);
            var specialBusiness = nightRuntimeGated
                ? new SpecialBusinessContext
                {
                    Active = false,
                    ChallengeType = SpecialBusinessChallengeTypes.NotChallenge,
                    Source = $"NightBusinessLifecycle={lifecycle.Phase}",
                }
                : Measure("snapshot.specialBusiness", RuntimeSpecialBusinessContextService.Snapshot);
            var mission = RuntimeMissionDiagnosticCapture.Snapshot();
            var publishedNightBusiness = nightRuntimeGated
                ? _businessContext
                : Measure(
                    "snapshot.missionRecipePriority",
                    () => RuntimeMissionRecipePriorityProjection.Enrich(
                        _businessContext,
                        _runtimeDataCatalog,
                        lifecycle,
                        new RuntimeMissionRecipePriorityMissionBoundary(
                            mission.Generation,
                            mission.RuntimeAvailable,
                            mission.Phase == RuntimeMissionDiagnosticPhase.Ready),
                        RuntimeServeInWorkMissionDiagnosticCapture.Snapshot(),
                        specialBusiness));
            // 经营上下文为减少主线程开销会跨秒复用，耐心条必须在本次发布点重新窄采样。
            // 读取器只按已捕获的精确活动生命周期关联；未知会撤销旧比例，不保留过时低值。
            // 仅在既有快照发布节奏采样，不增加逐帧扫描，也不把耐心变化作为料理需求。
            publishedNightBusiness = Measure("snapshot.rarePatience",
                () => RuntimeOrderPatienceReader.Refresh(publishedNightBusiness));
            var publishedNormalBusiness = nightRuntimeGated ? null
                : Measure("snapshot.normalBusiness", ReadNormalBusinessForSnapshot);
            publishedNormalBusiness = Measure("snapshot.normalPatience",
                () => RuntimeOrderPatienceReader.Refresh(publishedNormalBusiness));
            var participation = ReconcileRareGuestParticipation(lifecycle, publishedNightBusiness);
            participation = TryAutoResumeRareGuestParticipationFromFreshSnapshot(lifecycle, publishedNightBusiness, participation);
            var snapshot = new LocalApiSnapshot
            {
                PluginVersion = MystiaStewardCompanionPlugin.PluginVersion,
                AutomationSessionId = RuntimeOrderPreparationService.AutomationSessionId,
                NightBusinessGeneration = lifecycle.Generation,
                NightBusinessLifecyclePhase = lifecycle.Phase.ToString(),
                RuntimeNightBusinessLifecycleStatus = RuntimeNightBusinessLifecycle.Status,
                NightBusinessAutomationAllowed = automationGate.Allowed,
                OrderActionFactsReady = !_committedActionRefresh.IsPending && !AreInventoryFactsPending(),
                NightBusinessAutomationBlockReason = automationGate.BlockReason,
                RuntimeNightBusinessAutomationStatus = automationGate.Status,
                CapturedAtUtc = DateTime.UtcNow,
                ActiveSceneName = _activeSceneName,
                ActiveDayMapLabel = dayMap.Label,
                ActiveDayMapName = dayMap.Name,
                RuntimeLoaded = runtimeBasicsLoaded,
                RuntimeDaySceneGeneration = RuntimeSceneReadinessCapture.DaySceneGeneration,
                RuntimeDaySceneReady = RuntimeSceneReadinessCapture.CanReadDaySceneRuntime(),
                PrepMenuMissingCookers = RuntimeSceneReadinessCapture.PrepMenuMissingCookers,
                MissionGeneration = mission.Generation,
                Status = _status,
                RuntimeSource = _runtimeSource,
                RuntimeSceneReadinessStatus = RuntimeSceneReadinessCapture.Status,
                RuntimeUiPinningStatus = RuntimeUiPinningService.Status,
                RecommendationState = Measure(
                    "snapshot.recommendationState",
                    () => ProjectRecommendationState(
                        publishedState,
                        // 目录/场景就绪并不证明库存读取成功。只有当前发布的正是实际
                        // 读取状态，且最近读取没有失败，才允许库存页使用其中的数量。
                        // AllAvailable 仅保留目录展示事实，不能使合成99成为可写库存或完整评分规则。
                        inventoryReady: ReferenceEquals(publishedState, _state)
                            && _runtimeLoaded
                            && _lastRuntimeReadUtc != DateTime.MinValue
                            && string.IsNullOrEmpty(_lastRuntimeErrorMessage)
                            && !AreInventoryFactsPending())),
                NightBusiness = publishedNightBusiness,
                RareGuestParticipation = LocalApiRareGuestParticipationSnapshot.From(participation,
                    IsParticipationProjectionComplete(lifecycle, publishedNightBusiness, participation)),
                SpecialBusiness = specialBusiness,
                NormalBusiness = publishedNormalBusiness,
                AutomationEvents = RuntimeOrderPreparationService.SnapshotAutomationRuntimeEvents().ToList(),
                AutomationCookingJobs = RuntimeOrderPreparationService.SnapshotAutomationCookingJobs().ToList(),
                RuntimeDataComplete = runtimeDataInfo.IsComplete,
                RuntimeDataSource = runtimeDataInfo.Source,
                RuntimeDataStatus = runtimeDataInfo.Status,
                RuntimeDataSignature = runtimeDataInfo.Signature,
                PerformanceMs = BuildPerformanceSnapshot(),
            };

            var signatureStarted = BeginFirstOrderStage();
            string contentSignature;
            try { contentSignature = BuildLocalApiSnapshotContentSignature(snapshot); }
            finally { EndFirstOrderStage(RuntimeFirstOrderFrameTrace.Stage.SnapshotSignature, signatureStarted); }
            if (!force && string.Equals(contentSignature, _lastLocalApiSnapshotContentSignature, StringComparison.Ordinal))
            {
                AppendLocalApiSnapshotDiagnostic("skip-unchanged", dirtyDomains, dirtyReason, contentSignature, snapshot);
                ClearLocalApiSnapshotDirtyState();
                _localApiSnapshotErrorLogged = false;
                return;
            }

            snapshot.SnapshotSignature = contentSignature;
            _gameFocusLiveSnapshot = snapshot;
            _localApiServer.SetSnapshotJson(
                Measure("snapshot.serialize", () => JsonSerializer.Serialize(snapshot, LocalApiJsonOptions)),
                contentSignature);
            // 仅在后台可取得新快照后标记本帧；专注面板的只读呈现调度不能延后业务输入。
            _gameFocusPublishedUpdate = _runtimeUpdateSequence;
            _lastLocalApiSnapshotContentSignature = contentSignature;
            _firstOrderFrames?.Published(snapshot.CapturedAtUtc.Ticks, contentSignature);
            AppendLocalApiSnapshotDiagnostic(force ? "publish-forced" : "publish", dirtyDomains, dirtyReason, contentSignature, snapshot);
            ClearLocalApiSnapshotDirtyState();
            _localApiSnapshotErrorLogged = false;
        }
        catch (Exception ex)
        {
            if (_localApiSnapshotErrorLogged) return;
            _localApiSnapshotErrorLogged = true;
            _log?.LogWarning($"Local API snapshot publish failed: {ex.Message}");
        }
        finally
        {
            RecordPerformance("snapshot.publish", stopwatch.Elapsed);
        }
    }

    private void AppendLocalApiSnapshotDiagnostic(
        string outcome,
        LocalApiSnapshotDirtyDomain dirtyDomains,
        string dirtyReason,
        string signature,
        LocalApiSnapshot snapshot)
    {
        if (!AggregateModLogService.Enabled)
        {
            _snapshotDiagnosticGate.Reset();
            return;
        }

        try
        {
            var normalCount = snapshot.NormalBusiness?.Orders.Count ?? -1;
            var rareCount = snapshot.NightBusiness?.Orders.Count ?? -1;
            // 在场稀客与有效订单来自不同采集链；分别记录数量和源状态，避免仅凭订单正常
            // 就把客人列表读取失败误判为空场景。这里只扩展已有聚合诊断，不触发额外游戏读取。
            var rareGuestCount = snapshot.NightBusiness?.ActiveRareGuests.Count ?? -1;
            var specialBusiness = snapshot.SpecialBusiness;
            var specialActive = specialBusiness?.Active == true;
            // 错误和恢复必须即时可见；订单内容、发布原因、源诊断中的累计计数不能成为
            // 即时日志的触发键。它们仍在五秒汇总的最新完整快照内，未变化计数不会丢失。
            var healthState = string.Join(
                "|",
                snapshot.ActiveSceneName,
                snapshot.RuntimeLoaded,
                snapshot.RuntimeSceneReadinessStatus,
                snapshot.RuntimeDataComplete,
                _lastRuntimeErrorMessage,
                snapshot.NightBusiness?.ActiveRareGuestsReadComplete,
                snapshot.NightBusiness?.Error ?? "",
                snapshot.NormalBusiness?.Error ?? "",
                snapshot.NightBusinessAutomationAllowed,
                snapshot.NightBusinessAutomationBlockReason,
                specialActive,
                specialBusiness?.ChallengeType ?? "",
                specialBusiness?.Phase ?? "",
                specialBusiness?.Error ?? "");
            if (!_snapshotDiagnosticGate.ShouldWrite(
                    Time.realtimeSinceStartup, healthState, outcome, out var windowSummary))
            {
                return;
            }

            AggregateModLogService.AppendSection(
                "snapshot",
                "Local API Snapshot",
                string.Join(
                    Environment.NewLine,
                    windowSummary,
                    $"outcome: {outcome}",
                    $"dirty: {dirtyDomains}",
                    $"reason: {dirtyReason}",
                    $"signature: {signature}",
                    $"scene: {snapshot.ActiveSceneName}",
                    $"runtimeLoaded: {snapshot.RuntimeLoaded}",
                    $"runtimeSceneReadiness: {snapshot.RuntimeSceneReadinessStatus}",
                    $"runtimeDataComplete: {snapshot.RuntimeDataComplete}",
                    $"runtimeDataSource: {snapshot.RuntimeDataSource}",
                    $"runtimeDataStatus: {snapshot.RuntimeDataStatus}",
                    $"nightOrders: {rareCount}",
                    $"nightGuests: {rareGuestCount}",
                    $"nightGuestsReadComplete: {snapshot.NightBusiness?.ActiveRareGuestsReadComplete == true}",
                    $"nightSource: {snapshot.NightBusiness?.Source ?? ""}",
                    $"nightError: {snapshot.NightBusiness?.Error ?? ""}",
                    $"normalOrders: {normalCount}",
                    $"specialActive: {specialActive}",
                    $"special: {specialBusiness?.ChallengeType ?? ""} {specialBusiness?.Phase ?? ""}",
                    $"specialDisplayName: {specialBusiness?.DisplayName ?? ""}",
                    $"specialSource: {specialBusiness?.Source ?? ""}",
                    $"specialError: {specialBusiness?.Error ?? ""}",
                    $"normalSource: {snapshot.NormalBusiness?.Source ?? ""}",
                    $"normalError: {snapshot.NormalBusiness?.Error ?? ""}"));
        }
        catch
        {
            // Snapshot diagnostics must never affect gameplay or local API responses.
        }
    }

    /// <summary>
    /// 在快照中读取当前日间地图信息。
    /// </summary>
    /// <remarks>
    /// 日间 UI 尚未就绪时不读取运行时对象，避免进入地图切换或准备面板期间读到半初始化状态。
    /// </remarks>
    private (string Label, string Name) ReadActiveDayMapForSnapshot()
    {
        if (!HasRuntimeBasicsLoaded()) return ("", "");
        if (!IsDaySceneRuntimeScene(_activeSceneName)) return ("", "");
        if (ShouldBlockDaySceneRuntimeReads(_activeSceneName)) return ("", "");
        if (!IsDayScenePanelReady()) return ("", "");

        try
        {
            var map = RuntimeRareGuestInvitationService.ReadCurrentDaySceneMapInfo();
            return (map.Label, map.Name);
        }
        catch
        {
            return ("", "");
        }
    }

    private void FlushPendingLocalApiSnapshot()
    {
        if (!_localApiSnapshotPublishPending) return;
        if (!_localApiSnapshotForcePending && Time.realtimeSinceStartup < _nextLocalApiSnapshotPublishAt) return;

        // 此入口只由 UpdateCore 直接调用，与该帧采集、处理订单命令、专注显示四段互斥。
        var started = BeginFirstOrderStage();
        try { PublishLocalApiSnapshot(_localApiSnapshotForcePending); }
        finally { EndFirstOrderStage(RuntimeFirstOrderFrameTrace.Stage.PublishFromUpdate, started); }
    }

    private void MarkActiveBusinessSnapshotDirtyIfDue()
    {
        if (ShouldGateNightBusinessRuntime()) return;
        if (_localApiServer == null || _config == null) return;
        var now = Time.realtimeSinceStartup;
        if (now < _nextActiveBusinessSnapshotRefreshAt) return;
        // 即便关闭一般自动刷新，明确启用的耐心调度规则仍需要新鲜比例。沿用750ms
        // 采样节奏，不增加逐帧读取；两者都关闭时也延后配置复查，避免逐帧获取策略锁。
        if (!_config.AutoRefreshRuntime.Value && !RuntimeAutomationControlState.SnapshotRareGuestAutoResumeSettings().Enabled)
        {
            _nextActiveBusinessSnapshotRefreshAt = now + ActiveBusinessSnapshotRefreshSeconds;
            return;
        }
        // 这里仅标记既有周期快照为脏，不承担订单身份、场景撤销或写权限核验。未到原有
        // 750ms 截止时间时，不能先执行内部含主菜单查找的可读性探针。Hook 版本检查仍在
        // 上面的 RefreshBusinessContextOnOrderCaptureChange 每帧运行，事件刷新不经此门禁。
        if (!RuntimePeriodicSnapshotRefresh.TrySchedule(now, ref _nextActiveBusinessSnapshotRefreshAt,
                ActiveBusinessSnapshotRefreshSeconds, _activeBusinessSnapshotReadProbe ??= CanReadActiveBusinessSnapshot)) return;
        MarkLocalApiSnapshotDirty(
            LocalApiSnapshotDirtyDomain.NormalBusiness | LocalApiSnapshotDirtyDomain.SpecialBusiness | LocalApiSnapshotDirtyDomain.Automation,
            "active business refresh");
    }

    private bool CanReadActiveBusinessSnapshot() =>
        CanReadNormalBusinessSnapshot() || HasActiveNightBusinessContext(_businessContext);

    private void MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain domains, string reason, bool force = false)
    {
        if (domains == LocalApiSnapshotDirtyDomain.None) return;

        _localApiSnapshotDirtyDomains |= domains;
        if (!string.IsNullOrWhiteSpace(reason))
        {
            _localApiSnapshotDirtyReason = string.IsNullOrWhiteSpace(_localApiSnapshotDirtyReason)
                ? reason
                : $"{_localApiSnapshotDirtyReason}; {reason}";
            if (_localApiSnapshotDirtyReason.Length > 512)
            {
                _localApiSnapshotDirtyReason = _localApiSnapshotDirtyReason.Substring(_localApiSnapshotDirtyReason.Length - 512);
            }
        }

        if (force)
        {
            _localApiSnapshotForcePending = true;
            _nextLocalApiSnapshotPublishAt = 0f;
        }

        _localApiSnapshotPublishPending = true;
    }

    private void ClearLocalApiSnapshotDirtyState()
    {
        _localApiSnapshotPublishPending = false;
        _localApiSnapshotForcePending = false;
        _localApiSnapshotDirtyDomains = LocalApiSnapshotDirtyDomain.None;
        _localApiSnapshotDirtyReason = "";
    }

    private RuntimeDataCatalogInfo PublishRuntimeDataCatalogForLocalApi(bool force)
    {
        if (!ReferenceEquals(_runtimeDataPayloadCatalog, _runtimeDataCatalog))
        {
            var payload = Measure(
                "runtimeData.serialize",
                () => LocalApiRuntimeDataPayload.Create(_runtimeDataCatalog, LocalApiJsonOptions));
            _runtimeDataPayloadCatalog = _runtimeDataCatalog;
            _runtimeDataPayloadJson = payload.Json;
            _runtimeDataPayloadSignature = payload.Signature;
        }

        if (force
            || !string.Equals(
                _runtimeDataPayloadSignature,
                _lastPublishedRuntimeDataSignature,
                StringComparison.Ordinal))
        {
            _lastPublishedRuntimeDataSignature = _runtimeDataPayloadSignature;
            _localApiServer?.SetRuntimeDataJson(_runtimeDataPayloadJson);
        }

        var catalogReadiness = CurrentRuntimeCatalogRefreshResult(attempted: false);
        return new RuntimeDataCatalogInfo
        {
            IsComplete = catalogReadiness.IsReady,
            Source = _runtimeDataCatalog.Source,
            Status = catalogReadiness.Status,
            Signature = _runtimeDataPayloadSignature,
        };
    }

    /// <summary>
    /// 生成本地 API 快照内容签名。
    /// </summary>
    /// <remarks>
    /// 签名只包含会影响 UI 展示的字段，不包含捕获时间和性能指标，从而避免无意义的快照重复写入。
    /// </remarks>
    private static string BuildLocalApiSnapshotContentSignature(LocalApiSnapshot snapshot)
    {
        var builder = new StringBuilder(2048);
        AppendValue(builder, snapshot.PluginVersion);
        AppendValue(builder, snapshot.AutomationSessionId);
        AppendValue(builder, snapshot.NightBusinessGeneration);
        AppendValue(builder, snapshot.NightBusinessLifecyclePhase);
        AppendValue(builder, snapshot.RuntimeNightBusinessLifecycleStatus);
        AppendValue(builder, snapshot.NightBusinessAutomationAllowed);
        AppendValue(builder, snapshot.OrderActionFactsReady);
        AppendValue(builder, snapshot.NightBusinessAutomationBlockReason);
        AppendValue(builder, snapshot.RuntimeNightBusinessAutomationStatus);
        AppendValue(builder, snapshot.ActiveSceneName);
        AppendValue(builder, snapshot.ActiveDayMapLabel);
        AppendValue(builder, snapshot.ActiveDayMapName);
        AppendValue(builder, snapshot.RuntimeLoaded);
        AppendValue(builder, snapshot.RuntimeDaySceneGeneration);
        if (snapshot.PrepMenuMissingCookers is { } prepRows)
        {
            AppendValue(builder, "prep-menu");
            AppendValue(builder, prepRows.Count);
            foreach (var row in prepRows)
            {
                AppendValue(builder, row.CookerTypeId);
                AppendValue(builder, row.RecipeId);
                AppendValue(builder, row.FoodId);
            }
        }
        AppendValue(builder, snapshot.RuntimeDaySceneReady);
        AppendValue(builder, snapshot.MissionGeneration);
        AppendValue(builder, snapshot.Status);
        AppendValue(builder, snapshot.RuntimeSource);
        AppendValue(builder, snapshot.RuntimeSceneReadinessStatus);
        AppendValue(builder, snapshot.RuntimeUiPinningStatus);
        AppendRecommendationSnapshot(builder, snapshot.RecommendationState);
        AppendNightBusiness(builder, snapshot.NightBusiness);
        AppendRareGuestParticipation(builder, snapshot.RareGuestParticipation);
        AppendSpecialBusiness(builder, snapshot.SpecialBusiness);
        AppendNormalBusiness(builder, snapshot.NormalBusiness);
        AppendAutomationRuntimeEvents(builder, snapshot.AutomationEvents);
        AppendAutomationCookingJobs(builder, snapshot.AutomationCookingJobs);
        AppendValue(builder, snapshot.RuntimeDataComplete);
        AppendValue(builder, snapshot.RuntimeDataSource);
        AppendValue(builder, snapshot.RuntimeDataStatus);
        AppendValue(builder, snapshot.RuntimeDataSignature);
        return LocalApiSnapshotSignature.Compute(builder.ToString());
    }

    private static void AppendAutomationRuntimeEvents(StringBuilder builder, IEnumerable<AutomationRuntimeEvent> events)
    {
        foreach (var item in events.OrderBy(item => item.Sequence))
        {
            AppendValue(builder, item.Sequence);
            AppendValue(builder, item.Code);
            AppendValue(builder, item.Outcome);
            AppendValue(builder, item.ReasonCode);
            AppendValue(builder, item.Terminal);
            AppendValue(builder, item.TargetKind);
            AppendValue(builder, item.TraceId);
            AppendValue(builder, item.OrderKey);
            AppendValue(builder, item.OrderRuntimeKind);
            AppendValue(builder, item.OrderId);
            AppendValue(builder, item.OrderControllerId);
            AppendValue(builder, item.OrderLifecycleSequence);
        }
    }

    private static void AppendAutomationCookingJobs(
        StringBuilder builder,
        IEnumerable<AutomationCookingJobSnapshot> jobs)
    {
        foreach (var job in jobs.OrderBy(item => item.JobId, StringComparer.Ordinal))
        {
            AppendValue(builder, job.JobId);
            AppendValue(builder, job.TargetKind);
            AppendValue(builder, job.TraceId);
            AppendValue(builder, job.OrderKey);
            AppendValue(builder, job.State);
            AppendValue(builder, job.Outcome);
            AppendValue(builder, job.ReasonCode);
            AppendValue(builder, job.TransactionStage);
            AppendValue(builder, job.SpecialTargetRevision);
            AppendValue(builder, job.AllowYuumaControlledProgression);
            AppendValue(builder, job.ControlState);
            AppendValue(builder, job.ControlReasonCode);
            AppendValue(builder, job.ControlMessage);
            AppendValue(builder, job.ControlAuthorityRevision);
            AppendValue(builder, job.ControlStage);
            AppendValue(builder, job.ControlSuspendedAtUtc?.ToString("O") ?? "");
            AppendValue(builder, job.HoldsControllerReservation);
            AppendValue(builder, job.ControllerLeaseReleaseReason);
            AppendValue(builder, job.OrderRuntimeKind);
            AppendValue(builder, job.OrderId);
            AppendValue(builder, job.OrderControllerId);
            AppendValue(builder, job.OrderLifecycleSequence);
            AppendValue(builder, job.ControllerId);
            AppendValue(builder, job.ResultId);
            AppendValue(builder, job.Generation);
            AppendValue(builder, job.ContentRevision);
            AppendValue(builder, job.CookerPhase);
            AppendValue(builder, Math.Clamp((int)Math.Floor(job.CookerProgress * 10f), -1, 10));
            AppendValue(builder, job.OwnershipObservationFailures);
            AppendValue(builder, job.RegressiveObservations);
            AppendValue(builder, job.DeliveryFailureAttempts);
            AppendValue(builder, job.ManualHandoffReadFailures);
            AppendValue(builder, job.WarmerStoreCommitted);
            AppendValue(builder, job.WarmerStoreCommitUncertain);
            AppendValue(builder, job.WarmerResetAttempts);
            AppendValue(builder, job.FoodDeliveryCommitted);
            AppendValue(builder, job.FoodDeliveryCommitUncertain);
            AppendValue(builder, job.FoodDeliveryCleanupAttempts);
            AppendValue(builder, job.FoodDeliveryCleanupCompleted);
            AppendValue(builder, job.FoodDeliveryCleanupTerminal);
            AppendValue(builder, job.FoodDeliveryEvaluationState);
            AppendValue(builder, job.FoodDeliveryEvaluationAttempts);
            AppendValue(builder, Math.Max(
                0,
                (int)Math.Floor(job.FoodDeliveryEvaluationEffectiveSeconds * 10d)));
        }
    }

    private static void AppendRecommendationSnapshot(StringBuilder builder, RecommendationStateSnapshot? snapshot)
    {
        if (snapshot == null)
        {
            AppendValue(builder, "<recommendation:null>");
            return;
        }

        AppendValue(builder, snapshot.InventoryReadReady);
        AppendValue(builder, snapshot.NightCookingRules?.Signature);
        // 图鉴就绪/收录变化也必须改变快照签名，保证相同库存数量下客户端仍能收到更新。
        AppendValue(builder, snapshot.BeverageUnlockReadReady);
        AppendInts(builder, snapshot.UnlockedBeverageIds);
        AppendInts(builder, snapshot.AvailableRecipeIds);
        AppendInts(builder, snapshot.AvailableBeverageIds);
        AppendInts(builder, snapshot.AvailableIngredientIds);
        AppendValue(builder, snapshot.StoredDarkCuisineCount);
        AppendIntDictionary(builder, snapshot.OwnedIngredientQty);
        AppendIntDictionary(builder, snapshot.OwnedBeverageQty);
        AppendInts(builder, snapshot.PlacedCookerTypeIds);
        AppendValue(builder, snapshot.PlacedCookerSnapshotComplete);
        AppendValue(builder, snapshot.PlacedCookerControllerCount);
        AppendValue(builder, snapshot.PlacedCookerEmptyControllerCount);
        AppendValue(builder, snapshot.PlacedCookerLockedControllerCount);
        AppendValue(builder, snapshot.PlacedCookerReadFailureCount);
        foreach (var cooker in snapshot.PlacedCookers.OrderBy(cooker => cooker.ControllerIndex))
        {
            AppendValue(builder, cooker.ControllerIndex);
            AppendInts(builder, cooker.TypeIds);
            AppendStrings(builder, cooker.TypeNames);
            AppendValue(builder, cooker.Name);
            AppendValue(builder, cooker.CookerId);
            // 表示业务规则的数值以原始浮点位写入；此处不能使用专为耐心比例取整的 double 重载。
            AppendValue(builder, cooker.NativeEffect?.Behavior);
            if (cooker.NativeEffect is { } native)
            {
                AppendValue(builder, BitConverter.SingleToInt32Bits(native.BaseTimeMultiplier));
                AppendValue(builder, BitConverter.SingleToInt32Bits(native.BaseReorderBonus));
                AppendValue(builder, BitConverter.SingleToInt32Bits(native.ExtraTimeMultiplier));
                AppendValue(builder, BitConverter.SingleToInt32Bits(native.MeatTimeMultiplier));
                AppendValue(builder, BitConverter.SingleToInt32Bits(native.ExtraReorderBonus));
                AppendValue(builder, native.MeatTagId);
                if (native.FullQteFailureProbability is float probability)
                    AppendValue(builder, BitConverter.SingleToInt32Bits(probability));
            }
            AppendValue(builder, cooker.DisplayName);
            AppendValue(builder, cooker.Effect);
            AppendValue(builder, cooker.MetadataStatus);
            AppendValue(builder, cooker.CouldOpen);
            AppendValue(builder, cooker.AutomationAvailable);
            AppendValue(builder, cooker.AutomationAvailability);
            AppendValue(builder, cooker.UnavailableReason);
            AppendValue(builder, cooker.AutomationAvailabilityDiagnostic);
            AppendValue(builder, cooker.Source);
        }

        AppendValue(builder, snapshot.PlacedCookerStatus);
        AppendValue(builder, snapshot.PopularFoodTag);
        AppendValue(builder, snapshot.PopularHateFoodTag);
        // 完整规则可能只改变第二个标签或酒水侧；旧的两个标量无法代表这些评分变化。
        AppendValue(builder, snapshot.PopularityTagsAvailable);
        foreach (var tags in new[] { snapshot.PopularFoodTags, snapshot.PopularHateFoodTags,
                     snapshot.PopularBeverageTags, snapshot.PopularHateBeverageTags })
        {
            var values = tags.Distinct(StringComparer.Ordinal).ToArray();
            // 长度分隔各集合，避免同名标签从喜爱移到厌恶后仍得到相同串联签名。
            AppendValue(builder, values.Length);
            AppendStrings(builder, values);
        }
        AppendValue(builder, snapshot.FamousShopEnabled);
    }

    private static void AppendNightBusiness(StringBuilder builder, NightBusinessContext? context)
    {
        if (context == null)
        {
            AppendValue(builder, "<night-business:null>");
            return;
        }

        AppendValue(builder, context.Place);
        AppendValue(builder, context.PlaceLabel);
        AppendValue(builder, context.Source);
        AppendValue(builder, context.Error);
        // 订单集合的完整性影响颜色槽回收和调度许可，不能仅依赖来源文案间接变化。
        AppendValue(builder, context.OrdersReadComplete);
        // 完整性变化同样属于可见状态；即使名单未变，也必须让客户端收到“未知/完整”的切换。
        AppendValue(builder, context.ActiveRareGuestsReadComplete);
        foreach (var guest in context.ActiveRareGuests
                     .OrderBy(guest => guest.DeskCode)
                     .ThenBy(guest => guest.GuestId ?? -1)
                     .ThenBy(guest => guest.GuestName, StringComparer.Ordinal))
        {
            AppendValue(builder, guest.DeskCode);
            AppendValue(builder, guest.GuestId);
            AppendValue(builder, guest.GuestName);
            AppendValue(builder, guest.Source);
            AppendValue(builder, guest.Fund);
            AppendValue(builder, guest.BaseFundCarry);
            AppendValue(builder, guest.MaxFundCarry);
            AppendValue(builder, guest.ExtraFundByBuff);
            AppendValue(builder, guest.WillPayMoney);
        }

        foreach (var order in context.Orders
                     .OrderBy(order => order.DeskCode)
                     .ThenBy(order => order.GuestId ?? -1)
                     .ThenBy(order => order.FoodTagId)
                     .ThenBy(order => order.BeverageTagId)
                     .ThenBy(order => order.Source, StringComparer.Ordinal))
        {
            AppendValue(builder, order.TraceId);
            AppendValue(builder, order.OrderLifecycleSequence);
            AppendValue(builder, order.DeskCode);
            AppendValue(builder, order.GuestId);
            AppendValue(builder, order.RuntimeGuestId);
            AppendValue(builder, order.GuestName);
            AppendValue(builder, order.SpecialBusinessRole);
            AppendValue(builder, order.SpecialBusinessRoleLabel);
            AppendValue(builder, order.AutomationAllowed);
            AppendValue(builder, order.AutomationBlockReason);
            AppendValue(builder, order.PatienceRemainingRatio?.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            AppendValue(builder, order.FoodTagId);
            AppendValue(builder, order.FoodTag);
            AppendValue(builder, order.BeverageTagId);
            AppendValue(builder, order.BeverageTag);
            AppendValue(builder, order.Source);
            AppendValue(builder, order.FirstSeenAtUtc?.ToString("O"));
            AppendValue(builder, order.LastSeenAtUtc?.ToString("O"));
            AppendValue(builder, order.IsFreeOrder);
            AppendValue(builder, order.Fund);
            AppendValue(builder, order.BaseFundCarry);
            AppendValue(builder, order.MaxFundCarry);
            AppendValue(builder, order.ExtraFundByBuff);
            AppendValue(builder, order.WillPayMoney);
            AppendValue(builder, order.RemainingOrderCount);
            AppendValue(builder, order.FreeOrderCount);
            AppendValue(builder, order.HasReorderOverride);
            AppendValue(builder, order.NextQueuedFreeOrder);
            AppendValue(builder, order.ServedFoodHasReorderPoison);
            AppendValue(builder, order.HasServedFood);
            AppendValue(builder, order.HasServedBeverage);
            AppendValue(builder, order.ServedFoodId);
            AppendValue(builder, order.ServedFoodCookerId);
            AppendValue(builder, order.ServedBeverageId);
            // 长度段区分“落桌但标签未知”、已验证空数组及两侧不同的标签分组。
            AppendValue(builder, order.ServedFoodTagIds?.Count);
            if (order.ServedFoodTagIds != null) AppendInts(builder, order.ServedFoodTagIds);
            AppendValue(builder, order.ServedBeverageTagIds?.Count);
            if (order.ServedBeverageTagIds != null) AppendInts(builder, order.ServedBeverageTagIds);
            var missionPriority = order.MissionRecipePriority;
            if (missionPriority == null)
            {
                AppendValue(builder, "<mission-recipe-priority:null>");
                continue;
            }

            AppendValue(builder, missionPriority.TraceId);
            AppendValue(builder, missionPriority.DeskCode);
            AppendValue(builder, missionPriority.GuestId);
            AppendValue(builder, missionPriority.RuntimeGuestId);
            AppendValue(builder, missionPriority.FoodId);
            AppendValue(builder, missionPriority.RecipeId);
            AppendValue(builder, missionPriority.MissionGeneration);
            AppendValue(builder, missionPriority.BusinessGeneration);
        }
    }

    private static void AppendSpecialBusiness(StringBuilder builder, SpecialBusinessContext? context)
    {
        if (context == null)
        {
            AppendValue(builder, "<special-business:null>");
            return;
        }

        AppendValue(builder, context.Active);
        AppendValue(builder, context.ChallengeType);
        AppendValue(builder, context.DisplayName);
        AppendValue(builder, context.Category);
        AppendValue(builder, context.RuleSummary);
        AppendStrings(builder, context.FoodTargetTags);
        AppendInts(builder, context.RequiredExtraIngredientIds);
        AppendStrings(builder, context.BeverageTargetTags);
        AppendValue(builder, context.TargetFund);
        AppendValue(builder, context.TargetLabel);
        AppendValue(builder, context.Phase);
        AppendValue(builder, context.CurrentValue);
        AppendValue(builder, context.MaxValue);
        AppendValue(builder, context.TargetValue);
        AppendValue(builder, context.TargetTimeProgress);
        AppendValue(builder, context.TargetTagTimeProgress);
        AppendValue(builder, context.WackyKoishiShieldBroken);
        AppendStrings(builder, context.WackyKoishiFoodPreferenceTags);
        AppendStrings(builder, context.WackyKoishiFoodHateTags);
        AppendStrings(builder, context.WackyKoishiBeveragePreferenceTags);
        // 评分规则属于真实快照语义。即使订单和HUD进度不变，映射失效也必须促使客户端
        // 获取新快照并撤销旧方案；数量前缀与固定等级顺序避免集合边界或枚举顺序歧义。
        AppendValue(builder, context.WackyKoishiRulesAvailable);
        AppendValue(builder, context.WackyKoishiRuleRevision);
        AppendValue(builder, context.WackyKoishiLevelToDamage.Count);
        AppendIntDictionary(builder, context.WackyKoishiLevelToDamage);
        AppendValue(builder, context.WackyKoishiRulesError);
        AppendValue(builder, context.CurrentSpellCount);
        AppendValue(builder, context.TargetSpellCount);
        AppendValue(builder, context.RecommendationPolicy);
        AppendValue(builder, context.AutomationPolicy);
        AppendValue(builder, context.Source);
        AppendValue(builder, context.Error);
        AppendValue(builder, context.LastTargetUpdatedUtc?.ToString("O"));
    }

    private static void AppendNormalBusiness(StringBuilder builder, NormalBusinessContext? context)
    {
        if (context == null)
        {
            AppendValue(builder, "<normal-business:null>");
            return;
        }

        AppendValue(builder, context.Source);
        AppendValue(builder, context.Error);
        // 订单集合的完整性影响颜色槽回收和调度许可，不能仅依赖来源文案间接变化。
        AppendValue(builder, context.OrdersReadComplete);
        foreach (var order in context.Orders
                     .OrderBy(order => order.OrderKey, StringComparer.Ordinal)
                     .ThenBy(order => order.DeskCode)
                     .ThenBy(order => order.GuestName, StringComparer.Ordinal))
        {
            AppendValue(builder, order.TraceId);
            AppendValue(builder, order.OrderKey);
            AppendValue(builder, order.PatienceRemainingRatio?.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            AppendValue(builder, order.OrderLifecycleSequence);
            AppendValue(builder, order.DeskCode);
            AppendValue(builder, order.GuestId);
            AppendValue(builder, order.RuntimeGuestId);
            AppendValue(builder, order.GuestName);
            AppendValue(builder, order.SpecialBusinessRole);
            AppendValue(builder, order.SpecialBusinessRoleLabel);
            AppendStrings(builder, order.FoodPreferenceTags);
            AppendStrings(builder, order.BeveragePreferenceTags);
            AppendValue(builder, order.IsFreeOrder);
            AppendValue(builder, order.Fund);
            AppendValue(builder, order.BaseFundCarry);
            AppendValue(builder, order.MaxFundCarry);
            AppendValue(builder, order.ExtraFundByBuff);
            AppendValue(builder, order.WillPayMoney);
            AppendValue(builder, order.RemainingOrderCount);
            AppendValue(builder, order.FreeOrderCount);
            AppendValue(builder, order.HasReorderOverride);
            AppendValue(builder, order.NextQueuedFreeOrder);
            AppendValue(builder, order.ServedFoodHasReorderPoison);
            AppendValue(builder, order.FoodId);
            AppendValue(builder, order.FoodName);
            AppendValue(builder, order.BeverageId);
            AppendValue(builder, order.BeverageName);
            AppendValue(builder, order.ServedBeverageId);
            AppendValue(builder, order.HasServedFood);
            AppendValue(builder, order.HasServedBeverage);
            AppendValue(builder, order.ReadyToEvaluate);
            AppendValue(builder, order.HasEvaluated);
            AppendValue(builder, order.ControllerAvailable);
            AppendValue(builder, order.CanAutomate);
            AppendValue(builder, order.ActionBlockReason);
            AppendValue(builder, order.FirstSeenAtUtc?.ToString("O"));
            AppendValue(builder, order.Source);
        }
    }

    private static void AppendIntDictionary(StringBuilder builder, IReadOnlyDictionary<int, int> values)
    {
        foreach (var item in values.OrderBy(item => item.Key))
        {
            AppendValue(builder, item.Key);
            AppendValue(builder, item.Value);
        }
    }

    private static void AppendInts(StringBuilder builder, IEnumerable<int> values)
    {
        foreach (var value in values.OrderBy(value => value))
        {
            AppendValue(builder, value);
        }
    }

    private static void AppendStrings(StringBuilder builder, IEnumerable<string> values)
    {
        foreach (var value in values.OrderBy(value => value, StringComparer.Ordinal))
        {
            AppendValue(builder, value);
        }
    }

    private static void AppendValue(StringBuilder builder, string? value)
    {
        if (value == null)
        {
            builder.Append("<null>|");
            return;
        }

        builder.Append(value.Length).Append(':').Append(value).Append('|');
    }

    private static void AppendValue(StringBuilder builder, bool value)
    {
        builder.Append(value ? "1|" : "0|");
    }

    private static void AppendValue(StringBuilder builder, bool? value)
    {
        builder.Append(value.HasValue ? (value.Value ? "1|" : "0|") : "<null>|");
    }

    private static void AppendValue(StringBuilder builder, int value)
    {
        builder.Append(value).Append('|');
    }

    private static void AppendValue(StringBuilder builder, int? value)
    {
        builder.Append(value?.ToString() ?? "<null>").Append('|');
    }

    private static void AppendValue(StringBuilder builder, long value)
    {
        builder.Append(value.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('|');
    }

    private static void AppendValue(StringBuilder builder, double? value)
    {
        if (!value.HasValue)
        {
            builder.Append("<null>|");
            return;
        }

        var clamped = Math.Clamp(value.Value, 0d, 1d);
        builder.Append(Math.Round(clamped * 100d).ToString(System.Globalization.CultureInfo.InvariantCulture)).Append("%|");
    }

    private T Measure<T>(string key, Func<T> action)
    {
        var detailStage = key switch {
            // 从事件刷新和快照发布进入的普客采集共用同一入口，计时从调用 Load 之前开始。
            "business.normal.total" => RuntimeFirstOrderFrameTrace.Stage.NormalLoad,
            "snapshot.normalPatience" => RuntimeFirstOrderFrameTrace.Stage.NormalPatience,
            "snapshot.rarePatience" => RuntimeFirstOrderFrameTrace.Stage.RarePatience,
            "snapshot.serialize" => RuntimeFirstOrderFrameTrace.Stage.Serialize,
            _ => RuntimeFirstOrderFrameTrace.Stage.Count
        };
        var detailStarted = detailStage == RuntimeFirstOrderFrameTrace.Stage.Count ? default : BeginFirstOrderStage();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            return action();
        }
        finally
        {
            var elapsed = stopwatch.Elapsed;
            EndFirstOrderStage(detailStage, detailStarted);
            RecordPerformance(key, elapsed);
        }
    }

    private void RecordPerformance(string key, TimeSpan elapsed)
    {
        if (string.IsNullOrWhiteSpace(key)) return;

        var milliseconds = Math.Round(elapsed.TotalMilliseconds, 2);
        _performanceMs[key] = milliseconds;
        _performanceUpdatedAt[key] = Time.realtimeSinceStartup;
        if (_performanceDiagnosticsEnabled)
        {
            _performanceDiagnostics.Record(key, elapsed.TotalMilliseconds);
            _frameStallDiagnostics.RecordStage(key, elapsed.TotalMilliseconds);
        }
    }

    private Dictionary<string, double> BuildPerformanceSnapshot()
    {
        var minUpdatedAt = Time.realtimeSinceStartup - PerformanceSnapshotMaxAgeSeconds;
        return _performanceMs
            .Where(item => _performanceUpdatedAt.TryGetValue(item.Key, out var updatedAt) && updatedAt >= minUpdatedAt)
            .OrderByDescending(item => item.Value)
            .Take(12)
            .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
    }

    private void RecordPerformanceEntries(string prefix, IReadOnlyDictionary<string, double> entries)
    {
        var updatedAt = Time.realtimeSinceStartup;
        foreach (var entry in entries)
        {
            var key = $"{prefix}{entry.Key}";
            _performanceMs[key] = entry.Value;
            _performanceUpdatedAt[key] = updatedAt;
            if (_performanceDiagnosticsEnabled) _performanceDiagnostics.Record(key, entry.Value);
        }
    }

    /// <summary>
    /// 高频入口只读取高精度时钟和当前线程CLR编译计数，不创建Stopwatch/闭包。
    /// 在目标方法调用前采样，首调用JIT不会落在其内部scope外而无法区分；禁用时不读计数。
    /// 测量值只进有界窗口，不修改发布脏标记，不让诊断自身制造新的快照发布。
    /// </summary>
    private RuntimePerformanceDiagnostics.StageStamp BeginDiagnosticStage() => _performanceDiagnosticsEnabled
        ? RuntimePerformanceDiagnostics.StageStamp.Start(collectAllocations: _firstOrderFrames?.Collecting == true) : default;

    private void EndDiagnosticStage(string key, RuntimePerformanceDiagnostics.StageStamp started)
    {
        if (!_performanceDiagnosticsEnabled || started.Timestamp == 0) return;
        var jit = started.ReadJitDelta();
        var milliseconds = started.ElapsedMilliseconds;
        if (_firstOrderFrames?.Collecting == true)
            RecordFirstOrderStage(key, milliseconds, jit, started.AllocatedBytes);
        _performanceDiagnostics.Record(key, milliseconds);
        _performanceDiagnostics.RecordJit(key, jit);
        // 总量由专用字段保存；这里只保留当前帧最大的业务子阶段，不相加嵌套耗时。
        if (key != "main.update" && key != "main.lateUpdate")
            _frameStallDiagnostics.RecordStage(key, milliseconds);
    }

    /// <summary>服务scope与控制器入口沿用相同的当前线程口径；关闭后丢弃旧记录。</summary>
    private void RecordServiceJitStage(string key, RuntimePerformanceDiagnostics.JitMeasurement measurement)
    {
        if (_disposed || !_performanceDiagnosticsEnabled) return;
        _performanceDiagnostics.RecordJit(key, measurement);
    }

    /// <summary>服务内部同步子阶段沿用同一有界窗口，保留嵌套耗时不相加的帧关联规则。</summary>
    private void RecordServiceDiagnosticStage(string key, double milliseconds)
    {
        if (_disposed || !_performanceDiagnosticsEnabled) return;
        _performanceDiagnostics.Record(key, milliseconds);
        _frameStallDiagnostics.RecordStage(key, milliseconds);
    }

    private void FlushPerformanceDiagnostics()
    {
        if (!_performanceDiagnosticsEnabled) return;
        try
        {
            if (_performanceDiagnostics.TryDrain(Time.realtimeSinceStartup, out var report))
            {
                // 只读取已有托管快照补上下文，禁止为性能日志再遍历 IL2CPP 订单或查找场景对象。
                // 阶段存在嵌套（例如 snapshot.publish 包含 serialize），不可相加当作帧总耗时。
                var gate = RuntimeNightBusinessAutomationGate.Snapshot;
                FlushHookPerformanceWindow();
                AggregateModLogService.AppendDeferredSection("performance", "Main-thread performance window",
                    string.Join(Environment.NewLine, report,
                        $"scene: {_activeSceneName}",
                        $"normalOrders: {_normalBusinessContext?.Orders.Count ?? -1}",
                        $"rareOrders: {_businessContext?.Orders.Count ?? -1}",
                        $"support: runtimeLoaded={_runtimeLoaded}; runtimeAvailable={gate.RuntimeAvailable}; automationAllowed={gate.Allowed}; reason={gate.BlockReason}",
                        $"uiTargets: {RuntimeUiPinningService.Status}",
                        // 这是本面板实例累计的呈现等待帧数；只在窗口落盘时格式化，不冒充CPU耗时或窗口增量。
                        $"focusPresentation: {GetGameFocusPresentationDiagnostics()}",
                        $"managedPreparation: {GetManagedPreparationDiagnostics()}",
                        $"inventoryFacts: {GetInventoryFactDiagnostics()}",
                        $"normalOrderFacts: {(_repository == null ? "unavailable" : RuntimeNormalOrderSnapshotService.GetFactDiagnostics(_repository).ToString())}",
                        $"rareOrderFacts: {(_repository == null ? "unavailable" : NightBusinessReflectionProvider.GetFactDiagnostics(_repository).ToString())}",
                        "scope: Mod main-thread stages only; nested stages must not be summed; not game FPS"));
            }
            // 与阶段窗口独立使用 Stopwatch 时基；保留八条最慢入口间隔及前一帧数据，
            // 避免把五秒窗口内不同帧、不同阶段的最大值错误地拼成同一次卡顿。
            if (_frameStallDiagnostics.TryDrain(Stopwatch.GetTimestamp(), Stopwatch.Frequency, out var frameReport))
                AggregateModLogService.AppendDeferredSection("performance", "Correlated frame stalls", frameReport);
        }
        catch
        {
            // 用户诊断辅助失败不能改变游戏、授权或自动化执行路径。
        }
    }

    /// <summary>
    /// 尝试刷新从游戏运行时导出的结构化静态目录。
    /// </summary>
    /// <remarks>
    /// 推荐引擎的料理、酒水、材料和稀客目录最终以游戏运行时为准。读取成功后替换当前仓库数据源；
    /// 失败时保留空目录状态并按重试间隔再次尝试。
    /// </remarks>
    private RuntimeCatalogRefreshResult TryRefreshRuntimeDataCatalog()
    {
        if (_repository == null)
        {
            return new RuntimeCatalogRefreshResult(
                CoreReady: false,
                IdentityReady: false,
                Attempted: false,
                Status: "runtime data repository is unavailable");
        }

        if (_runtimeDataCatalog.IsComplete
            && _runtimeMappedGuestSnapshot?.IsComplete == true)
        {
            return new RuntimeCatalogRefreshResult(
                CoreReady: true,
                IdentityReady: true,
                Attempted: false,
                Status: _runtimeDataCatalog.Status);
        }

        if (Time.realtimeSinceStartup < _nextRuntimeDataCatalogRefreshAt)
        {
            return CurrentRuntimeCatalogRefreshResult(attempted: false);
        }

        _nextRuntimeDataCatalogRefreshAt = Time.realtimeSinceStartup + RuntimeDataCatalogRetrySeconds;

        try
        {
            if (!_runtimeDataCatalog.IsComplete)
            {
                var staticDataSnapshot = Measure(
                    "runtimeData.staticData",
                    () => new RuntimeStaticDataCatalog().Snapshot());
                _runtimeStaticDataSnapshot = staticDataSnapshot;
                _runtimeDataCatalog = staticDataSnapshot.DataCatalog;
                if (!_runtimeDataCatalog.IsComplete)
                {
                    return CurrentRuntimeCatalogRefreshResult(attempted: true);
                }

                _repository = DataRepository.FromRuntime(_runtimeDataCatalog);
            }

            var mappedGuestSnapshot = Measure(
                "runtimeData.mappedGuests",
                () => new RuntimeMappedGuestCatalog(_repository).Snapshot());
            _runtimeMappedGuestSnapshot = mappedGuestSnapshot;
            if (!mappedGuestSnapshot.IsComplete)
            {
                return CurrentRuntimeCatalogRefreshResult(attempted: true);
            }

            _businessFallbackState = null;
            _nextRuntimeDataCatalogRefreshAt = 0f;
            _lastRuntimeCatalogLogStatus = "";
            _runtimeSource = string.IsNullOrWhiteSpace(_runtimeSource)
                ? "game-runtime-static-data"
                : $"{_runtimeSource}; runtime-static-data";
            return CurrentRuntimeCatalogRefreshResult(attempted: true);
        }
        catch (Exception ex)
        {
            if (_runtimeDataCatalog.IsComplete)
            {
                _runtimeMappedGuestSnapshot = RuntimeMappedGuestCatalogSnapshot.Empty(
                    $"mapped guest catalog unavailable: {ex.Message}");
            }
            else
            {
                _runtimeDataCatalog = RuntimeDataCatalog.Empty($"runtime data unavailable: {ex.Message}");
            }

            return CurrentRuntimeCatalogRefreshResult(attempted: true);
        }
    }

    private RuntimeCatalogRefreshResult CurrentRuntimeCatalogRefreshResult(bool attempted)
    {
        var coreReady = _runtimeDataCatalog.IsComplete;
        var identityReady = _runtimeMappedGuestSnapshot?.IsComplete == true;
        var status = !coreReady
            ? _runtimeStaticDataSnapshot?.Status ?? _runtimeDataCatalog.Status
            : !identityReady
                ? $"mapped guest catalog unavailable: {_runtimeMappedGuestSnapshot?.Status ?? "not loaded"}"
                : _runtimeDataCatalog.Status;
        return new RuntimeCatalogRefreshResult(coreReady, identityReady, attempted, status);
    }

    private void SetRuntimeCatalogWaitingState(RuntimeCatalogRefreshResult result)
    {
        _runtimeLoaded = false;
        _state = null;
        _businessFallbackState = null;
        _runtimeStateSignature = "";
        _runtimeSource = "";
        _lastRuntimeReadUtc = DateTime.MinValue;
        _status = L(
            $"游戏运行时目录尚未就绪：{RuntimeReasonZh(result.Status)}。Mod 将自动重试。",
            $"Game runtime catalog is not ready: {result.Status}. The Mod will retry automatically.");

        if (!result.Attempted
            || string.Equals(_lastRuntimeCatalogLogStatus, result.Status, StringComparison.Ordinal))
        {
            return;
        }

        _lastRuntimeCatalogLogStatus = result.Status;
        _log?.LogWarning($"Runtime catalog not ready: {result.Status}");
    }

    private bool ShouldReadDaySceneRuntimeState()
    {
        if (!IsDaySceneRuntimeScene(_activeSceneName)) return false;
        if (ShouldBlockDaySceneRuntimeReads(_activeSceneName)) return false;
        return IsDayScenePanelReady();
    }

    /// <summary>
    /// 判断当前是否允许读取可邀请稀客。
    /// </summary>
    /// <param name="reason">不可读取时返回面向 UI 的等待或错误原因。</param>
    private bool CanReadRareGuestInvitationRuntime(out string reason)
    {
        reason = "";
        if (!HasRuntimeBasicsLoaded())
        {
            reason = "游戏运行时数据尚未读取完成，请稍后再试。";
            return false;
        }

        if (IsNonGameplayScene(_activeSceneName))
        {
            reason = "当前未进入存档，无法读取可邀请稀客。";
            return false;
        }

        if (ShouldBlockDaySceneRuntimeReads(_activeSceneName))
        {
            reason = "经营准备界面正在初始化，暂不读取可邀请稀客。";
            return false;
        }

        if (IsNightBusinessScene(_activeSceneName))
        {
            reason = "当前处于夜间经营，稀客邀请只支持日间场景。";
            return false;
        }

        if (!IsDaySceneRuntimeScene(_activeSceneName))
        {
            reason = "当前不在日间场景，无法读取可邀请稀客。";
            return false;
        }

        if (!IsDayScenePanelReady())
        {
            reason = "日间场景 UI 正在初始化，暂不读取可邀请稀客。";
            return false;
        }

        return true;
    }

    private bool HasRuntimeBasicsLoaded()
    {
        if (IsNonGameplayScene(_activeSceneName)) return false;
        return IsRuntimeCatalogReady();
    }

    private bool CanPublishRecommendationState()
    {
        if (IsNonGameplayScene(_activeSceneName)) return false;
        if (!IsRuntimeCatalogReady()) return false;
        if (_state != null) return true;
        return HasActiveNightBusinessContext(_businessContext);
    }

    private bool IsRuntimeCatalogReady()
    {
        return _runtimeDataCatalog.IsComplete
            && _runtimeMappedGuestSnapshot?.IsComplete == true;
    }

    private bool CanReadNormalBusinessSnapshot()
    {
        if (_repository == null) return false;
        if (ShouldGateNightBusinessRuntime()) return false;

        if (IsNonGameplayScene(_activeSceneName)) return false;
        if (IsIzakayaPrepActive(_activeSceneName)) return false;
        return IsNightBusinessScene(_activeSceneName);
    }

    private NormalBusinessContext? ReadNormalBusinessForSnapshot()
    {
        if (!CanReadNormalBusinessSnapshot())
        {
            _normalBusinessContext = null;
            _nextNormalBusinessRefreshAt = 0f;
            return null;
        }

        return RefreshNormalBusinessContext(force: false);
    }

    /// <summary>
    /// 读取或刷新普客订单快照。
    /// </summary>
    /// <remarks>
    /// 普客 HUD 订单可能早于稀客经营上下文稳定出现，因此这里只以夜间经营场景为读取门禁。
    /// 订单是否可执行仍由 <see cref="RuntimeNormalOrderSnapshotService"/> 合并 live 订单和捕获控制器后判断。
    /// </remarks>
    private NormalBusinessContext? RefreshNormalBusinessContext(bool force, bool reconcileFacts = true)
    {
        if (!CanReadNormalBusinessSnapshot())
        {
            _normalBusinessContext = null;
            _nextNormalBusinessRefreshAt = 0f;
            return null;
        }

        var repository = _repository;
        if (repository == null) return null;

        if (!force
            && _normalBusinessContext != null
            && Time.realtimeSinceStartup < _nextNormalBusinessRefreshAt
            && (!_normalBusinessContext.OrdersReadComplete || !IsOrderFactReconciliationDue(normal: true)))
        {
            return _normalBusinessContext;
        }

        var captureVersion = NormalOrderRuntimeCapture.ChangeVersion;

        try
        {
            var service = new RuntimeNormalOrderSnapshotService(repository);
            var fullOrderFacts = reconcileFacts || IsOrderFactReconciliationDue(normal: true);
            _normalBusinessContext = Measure("business.normal.total", () => service.Load(fullOrderFacts));
            CompleteOrderFactReconciliation(normal: true, fullOrderFacts, _normalBusinessContext.OrdersReadComplete);
            _normalContextReadRevision++;
            RecordOrderArrivals(_normalBusinessContext);
            RecordPerformanceEntries("business.normal.", service.PerformanceMs);
            _normalBusinessContextCaptureVersion = captureVersion;
            _nextNormalBusinessRefreshAt = Time.realtimeSinceStartup + NormalBusinessSnapshotCacheSeconds;
            return _normalBusinessContext;
        }
        catch (Exception ex)
        {
            _normalBusinessContext = new NormalBusinessContext
            {
                Source = "error",
                Error = ex.Message,
            };
            _normalBusinessContextCaptureVersion = captureVersion;
            _nextNormalBusinessRefreshAt = Time.realtimeSinceStartup + NormalBusinessSnapshotCacheSeconds;
            return _normalBusinessContext;
        }
    }

    private LocalApiConnectionConfigDto GetLocalApiConnectionConfig() => GetLocalApiConnectionConfigWithWarning(null);

    private LocalApiConnectionConfigDto GetLocalApiConnectionConfigWithWarning(string? warning)
    {
        var port = Math.Clamp(_config?.LocalApiPort.Value ?? 32145, 1024, 65535);
        return new LocalApiConnectionConfigDto
        {
            Ok = true,
            LocalEndpoint = _localApiServer?.BaseUrl ?? $"http://127.0.0.1:{port}",
            LanEnabled = _config?.LocalApiLanEnabled.Value ?? false,
            LanRunning = _localApiServer?.LanRunning ?? false,
            LanBindHost = _config?.LocalApiLanHost.Value ?? "auto",
            Port = port,
            Token = _localApiToken,
            LanEndpoints = _localApiServer?.LanEndpoints ?? Array.Empty<LocalApiLanEndpointDto>(),
            AvailableLanEndpoints = _localApiServer?.AvailableLanEndpoints ?? Array.Empty<LocalApiLanEndpointDto>(),
            LanError = warning ?? (string.IsNullOrWhiteSpace(_localApiServer?.LanError) ? null : _localApiServer?.LanError),
        };
    }

    private LocalApiConnectionConfigDto UpdateLocalApiConnectionConfig(LocalApiConnectionConfigUpdate update)
    {
        if (_config == null)
        {
            return new LocalApiConnectionConfigDto
            {
                Ok = false,
                Error = "configuration is not available",
            };
        }

        // 所有字段先一起验证，拒绝地址/密码时不产生任何部分配置变更。
        LocalApiConnectionPolicy.Validate(update, _localApiServer?.AvailableLanEndpoints ?? Array.Empty<LocalApiLanEndpointDto>());
        var nextEnabled = update.LanEnabled ?? _config.LocalApiLanEnabled.Value;
        var nextHost = update.LanBindHost ?? _config.LocalApiLanHost.Value;
        var nextToken = update.Token ?? _localApiToken;
        if (nextEnabled) LocalApiConnectionPolicy.Validate(new LocalApiConnectionConfigUpdate { LanBindHost = nextHost },
            _localApiServer?.AvailableLanEndpoints ?? Array.Empty<LocalApiLanEndpointDto>());
        try { _config.SaveLocalApiConnection(nextEnabled, nextHost, nextToken); }
        catch (Exception)
        {
            // 不回显配置异常（可能包含路径或输入），也不把未知磁盘结果描述成成功回滚。
            return new LocalApiConnectionConfigDto { Ok = false,
                Error = "设置保存结果未能确认，磁盘配置可能已改变；本次运行连接未切换。请重新读取服务配置，不要重复提交。" };
        }
        if (update.Token != null)
        {
            _localApiToken = update.Token;
            _localApiServer?.SetToken(update.Token);
            CompanionProcessLauncher.UpdateConnectionToken(update.Token);
        }
        // 保持回环监听与本次 HTTP 连接，成功回执携带新凭据供当前客户端串行接续。
        try { _localApiServer?.ApplyLanSettings(nextEnabled, nextHost); }
        catch (Exception)
        {
            // 已保存且密码已切换时必须返回真实新凭据；LAN 启动失败不能伪装整份表单未应用。
            return GetLocalApiConnectionConfigWithWarning("连接设置已保存，但局域网监听未能启动；本机连接仍可使用，请重新读取状态。");
        }
        return GetLocalApiConnectionConfig();
    }

    private LocalApiLogSettings GetLocalApiLogSettings()
    {
        var consoleState = BepInExConsoleWindow.Instance.ReadState();
        if (_config == null)
        {
            return new LocalApiLogSettings
            {
                AggregateModLogPath = AggregateModLogService.ResolvePath(""),
                AggregateModLogMaxFileBytes = AggregateModLogService.MaxFileBytes,
                AggregateModLogMaxFileCount = AggregateModLogService.DefaultMaxFileCount,
                AggregateModLogMaxTotalBytes = AggregateModLogService.GetMaxTotalBytes(AggregateModLogService.DefaultMaxFileCount),
                BepInExConsoleSupported = consoleState.Supported,
                BepInExConsoleConfiguredVisible = consoleState.ConfiguredVisible,
                BepInExConsoleActive = consoleState.Active,
                BepInExConsoleVisible = consoleState.Visible,
                BepInExConsoleStatus = consoleState.Status,
            };
        }

        var maxFileCount = AggregateModLogService.NormalizeMaxFileCount(_config.AggregateModLogMaxFileCount.Value);
        return new LocalApiLogSettings
        {
            AggregateModLogEnabled = _config.EnableAggregateModLog.Value,
            AggregateModLogPath = AggregateModLogService.ResolvePath(_config.AggregateModLogPath.Value),
            AggregateModLogMaxFileBytes = AggregateModLogService.MaxFileBytes,
            AggregateModLogMaxFileCount = maxFileCount,
            AggregateModLogMaxTotalBytes = AggregateModLogService.GetMaxTotalBytes(maxFileCount),
            BepInExConsoleSupported = consoleState.Supported,
            BepInExConsoleConfiguredVisible = consoleState.ConfiguredVisible,
            BepInExConsoleActive = consoleState.Active,
            BepInExConsoleVisible = consoleState.Visible,
            BepInExConsoleStatus = consoleState.Status,
        };
    }

    private void UpdateLocalApiLogSettings(bool? aggregateLog, int? aggregateLogMaxFileCount)
    {
        if (_config == null) return;
        if (aggregateLog.HasValue)
        {
            _config.EnableAggregateModLog.Value = aggregateLog.Value;
        }

        if (aggregateLogMaxFileCount.HasValue)
        {
            _config.AggregateModLogMaxFileCount.Value = AggregateModLogService.NormalizeMaxFileCount(aggregateLogMaxFileCount.Value);
        }

        AggregateModLogService.Configure(
            _config.EnableAggregateModLog.Value,
            _config.AggregateModLogPath.Value,
            _config.AggregateModLogMaxFileCount.Value);
    }

    private BepInExConsoleWindowState UpdateBepInExConsoleVisibility(bool visible)
    {
        var state = BepInExConsoleWindow.Instance.ApplyVisibility(visible);
        if (state.Ok
            && visible
            && _config?.SetConsoleUtf8.Value == true
            && _log != null)
        {
            ConsoleEncodingHelper.TryUseUtf8(_log);
        }

        return state;
    }

    private string OpenLocalApiLogFolder(string target)
    {
        var settings = GetLocalApiLogSettings();
        var path = target.ToLowerInvariant() switch
        {
            "aggregate" => settings.AggregateModLogPath,
            "packages" => Path.Combine(LocalApiServer.ResolveDiagnosticPackageDirectory(), "diagnostics.zip"),
            _ => settings.AggregateModLogPath,
        };
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new InvalidOperationException("Log directory is not available.");
        }

        Directory.CreateDirectory(directory);
        OpenDirectory(directory);
        return directory;
    }

    /// <summary>
    /// 处理本地 API 发起的单项库存编辑请求。
    /// </summary>
    /// <remarks>
    /// 若当前线程不是 Unity 主线程，会将请求入队并阻塞等待主线程在 <see cref="Update"/> 中执行。
    /// 超时会返回给 HTTP 调用方，避免后台请求无限挂起。
    /// </remarks>
    private RuntimeInventoryEditResult EditInventoryFromLocalApi(string itemType, int itemId, int quantity,
        int? expectedQuantity, LocalApiWritePermit permit)
    {
        ThrowIfNightBusinessRuntimeUnavailable();
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            return permit.Execute(() => ApplyInventoryEdit(itemType, itemId, quantity, expectedQuantity));
        }

        using var pending = new PendingInventoryEdit
        {
            Permit = permit,
            ItemType = itemType,
            ItemId = itemId,
            Quantity = quantity,
            ExpectedQuantity = expectedQuantity,
        };
        lock (_inventoryEditLock)
        {
            ThrowIfDisposed();
            ThrowIfNightBusinessRuntimeUnavailable();
            if (_pendingInventoryEdits.Count >= MaxPendingMainThreadCommandsPerQueue)
            {
                throw new InvalidOperationException("Inventory edit queue is full. Retry after the game resumes processing frames.");
            }
            _pendingInventoryEdits.Enqueue(pending);
        }

        return pending.WaitForResult(
            TimeSpan.FromSeconds(2.5),
            "Inventory edit timed out before the Unity main thread started it.");
    }

    /// <summary>
    /// 处理本地 API 发起的批量库存编辑请求。
    /// </summary>
    /// <remarks>
    /// 批量操作可能触发多次运行时库存写入，因此等待时间比单项编辑略长。
    /// </remarks>
    private RuntimeInventoryBulkEditResult EditInventoryBulkFromLocalApi(string itemType, IReadOnlyList<int> itemIds, int quantity, LocalApiWritePermit permit)
    {
        ThrowIfNightBusinessRuntimeUnavailable();
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            return permit.Execute(() => ApplyInventoryBulkEdit(itemType, itemIds, quantity));
        }

        using var pending = new PendingInventoryBulkEdit
        {
            Permit = permit,
            ItemType = itemType,
            ItemIds = itemIds.ToArray(),
            Quantity = quantity,
        };
        lock (_inventoryEditLock)
        {
            ThrowIfDisposed();
            ThrowIfNightBusinessRuntimeUnavailable();
            if (_pendingInventoryBulkEdits.Count >= MaxPendingMainThreadCommandsPerQueue)
            {
                throw new InvalidOperationException("Inventory bulk edit queue is full. Retry after the game resumes processing frames.");
            }
            _pendingInventoryBulkEdits.Enqueue(pending);
        }

        return pending.WaitForResult(
            TimeSpan.FromSeconds(6),
            "Inventory bulk edit timed out before the Unity main thread started it.");
    }

    private OrderPreparationResult PrepareOrderFromLocalApi(OrderPreparationRequest request)
    {
        return RunOrderActionFromLocalApi(request, OrderActionKind.PrepareRare);
    }

    private OrderPreparationResult CompleteOrderFromLocalApi(OrderPreparationRequest request)
    {
        return RunOrderActionFromLocalApi(request, OrderActionKind.CompleteRare);
    }

    private OrderPreparationResult CompleteNormalOrderFromLocalApi(OrderPreparationRequest request)
    {
        return RunOrderActionFromLocalApi(request, OrderActionKind.CompleteNormal);
    }

    private AutomationSafetyBarrierAckResult AcknowledgeAutomationSafetyBarrierFromLocalApi(long sequence)
    {
        var result = RuntimeOrderPreparationService.AcknowledgeAutomationSafetyBarrier(sequence);
        if (result.Ok)
        {
            MarkLocalApiSnapshotDirty(
                LocalApiSnapshotDirtyDomain.Automation | LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.NormalBusiness,
                "automation safety barrier acknowledged",
                force: true);
        }

        return result;
    }

    private int AdvanceAutomationCommandEpoch(long automationEpoch)
    {
        return _automationCommandFence.Advance(automationEpoch, nextEpoch =>
        {
            var cancelled = 0;
            var retained = new Queue<PendingOrderPreparation>();
            while (_pendingOrderPreparations.Count > 0)
            {
                var command = _pendingOrderPreparations.Dequeue();
                if (command.AutomationEpoch < nextEpoch)
                {
                    if (command.Cancel(new OperationCanceledException("Automation command was superseded by an ownership cancellation.")))
                    {
                        cancelled++;
                    }
                    continue;
                }

                retained.Enqueue(command);
            }

            while (retained.Count > 0)
            {
                _pendingOrderPreparations.Enqueue(retained.Dequeue());
            }

            return cancelled;
        });
    }

    private long GetAutomationCommandEpoch()
    {
        return _automationCommandFence.CurrentEpoch;
    }

    private RuntimeAvailableMissionSnapshot ReadAvailableMissionsFromLocalApi()
    {
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            return CaptureAvailableMissions();
        }

        using var pending = new PendingAvailableMissionRead();
        lock (_availableMissionReadLock)
        {
            ThrowIfDisposed();
            if (_pendingAvailableMissionReads.Count >= MaxPendingMainThreadCommandsPerQueue)
            {
                throw new InvalidOperationException(
                    "Available mission read queue is full. Retry after the game resumes processing frames.");
            }
            _pendingAvailableMissionReads.Enqueue(pending);
        }

        return pending.WaitForResult(
            TimeSpan.FromSeconds(3.5),
            "Available mission read timed out before the Unity main thread started it.");
    }

    private RuntimeAvailableMissionSnapshot CaptureAvailableMissions()
    {
        var missionBefore = RuntimeMissionDiagnosticCapture.Snapshot();
        var sourceBefore = RuntimeAvailableMissionSourceCapture.Snapshot();
        if (Environment.CurrentManagedThreadId != _mainThreadId)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                "available-mission-owner-thread-mismatch");
        }
        if (!RuntimeScheduledMissionSourceReader.TryResolve(out var readerFailure))
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.NotAttachedStatus,
                readerFailure);
        }
        if (missionBefore.Phase != RuntimeMissionDiagnosticPhase.Ready
            || !missionBefore.RuntimeAvailable
            || missionBefore.Generation < 1)
        {
            var status = missionBefore.Phase switch
            {
                RuntimeMissionDiagnosticPhase.Detached =>
                    RuntimeAvailableMissionSnapshot.NotAttachedStatus,
                RuntimeMissionDiagnosticPhase.Unavailable =>
                    RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                RuntimeMissionDiagnosticPhase.WaitingForLoad =>
                    RuntimeAvailableMissionSnapshot.WaitingForLoadStatus,
                _ => RuntimeAvailableMissionSnapshot.LoadingStatus,
            };
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                status,
                $"mission-runtime-not-ready:{missionBefore.Phase}:{missionBefore.LastError}");
        }
        if (missionBefore.OwnerThreadId != _mainThreadId)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                "mission-runtime-owner-thread-mismatch");
        }
        if (!sourceBefore.HooksAttached)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.NotAttachedStatus,
                $"available-mission-source-hooks-not-attached:{sourceBefore.HookStatus}");
        }
        if (!sourceBefore.RuntimeAvailable
            || sourceBefore.MissionGeneration != missionBefore.Generation
            || sourceBefore.OwnerThreadId != _mainThreadId
            || sourceBefore.SourceRevision < 1)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                $"available-mission-source-runtime-not-ready:{sourceBefore.LastError}");
        }
        if (!RuntimeMappedGuestCatalog.TryGetLoadedSnapshot(
                out var mappedGuestSnapshot)
            || !mappedGuestSnapshot.IsComplete)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                sourceBefore.SourceRevision,
                RuntimeAvailableMissionSnapshot.WaitingForLoadStatus,
                "mapped-guest-runtime-not-ready");
        }

        try
        {
            var source = RuntimeScheduledMissionSourceReader.ReadAvailableFresh(
                missionBefore,
                mappedGuestSnapshot,
                sourceBefore);
            IReadOnlyDictionary<string, RuntimeMissionPresentation> presentations;
            var presentationDayGeneration =
                RuntimeSceneReadinessCapture.DaySceneGeneration;
            var readPresentations = presentationDayGeneration > 0
                && RuntimeSceneReadinessCapture.CanReadDaySceneRuntime();
            if (readPresentations)
            {
                try
                {
                    presentations = RuntimeMissionPresentationReader.ReadMany(
                        source.MissionReferences
                            .Where(reference => reference.HasReceiver)
                            .Select(reference => reference.Receiver)
                            .Distinct(StringComparer.Ordinal)
                            .ToArray(),
                        mappedGuestSnapshot,
                        missionBefore.Generation,
                        presentationDayGeneration);
                }
                catch
                {
                    presentations =
                        new Dictionary<string, RuntimeMissionPresentation>(
                            StringComparer.Ordinal);
                }
            }
            else
            {
                presentations =
                    new Dictionary<string, RuntimeMissionPresentation>(
                        StringComparer.Ordinal);
            }
            var missionAfter = RuntimeMissionDiagnosticCapture.Snapshot();
            var sourceAfter = RuntimeAvailableMissionSourceCapture.Snapshot();
            if (Environment.CurrentManagedThreadId != _mainThreadId
                || missionAfter.Generation != missionBefore.Generation
                || missionAfter.ChangeVersion != missionBefore.ChangeVersion
                || missionAfter.OwnerThreadId != _mainThreadId
                || missionAfter.Phase != RuntimeMissionDiagnosticPhase.Ready
                || !missionAfter.RuntimeAvailable
                || source.SourceMissionChangeVersion != missionBefore.ChangeVersion
                || !sourceAfter.HooksAttached
                || !sourceAfter.RuntimeAvailable
                || sourceAfter.MissionGeneration != sourceBefore.MissionGeneration
                || sourceAfter.SourceRevision != sourceBefore.SourceRevision
                || sourceAfter.OwnerThreadId != sourceBefore.OwnerThreadId
                || !RuntimeMappedGuestCatalog.TryGetLoadedSnapshot(
                    out var mappedGuestSnapshotAfter)
                || !ReferenceEquals(
                    mappedGuestSnapshotAfter,
                    mappedGuestSnapshot))
            {
                return PublishAvailableMissionUnavailable(
                    missionBefore.Generation,
                    sourceAfter.SourceRevision,
                    RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                    "runtime-identity-changed-during-available-mission-read");
            }

            if (readPresentations
                && (RuntimeSceneReadinessCapture.DaySceneGeneration
                        != presentationDayGeneration
                    || !RuntimeSceneReadinessCapture.CanReadDaySceneRuntime()))
            {
                presentations =
                    new Dictionary<string, RuntimeMissionPresentation>(
                        StringComparer.Ordinal);
            }

            var candidates = source.Complete
                ? BuildAvailableMissionCandidates(source, presentations)
                : Array.Empty<RuntimeAvailableMissionCandidate>();
            var snapshot = _availableMissionState.Publish(
                new RuntimeAvailableMissionCaptureInput(
                    Complete: source.Complete,
                    MissionGeneration: missionBefore.Generation,
                    SourceRevision: sourceBefore.SourceRevision,
                    SourceMissionChangeVersion: source.SourceMissionChangeVersion,
                    FinishedEvents: source.FinishedEvents,
                    FinishedMissions: source.FinishedMissions,
                    Candidates: candidates,
                    Error: source.Error));
            LogAvailableMissionSnapshot(snapshot);
            return snapshot;
        }
        catch (Exception ex)
        {
            return PublishAvailableMissionUnavailable(
                missionBefore.Generation,
                RuntimeAvailableMissionSourceCapture.Snapshot().SourceRevision,
                RuntimeAvailableMissionSnapshot.MissionDataIncompleteStatus,
                $"available-mission-read-failed:{ex.GetType().Name}:{ex.GetBaseException().Message}");
        }
    }

    private static IReadOnlyList<RuntimeAvailableMissionCandidate>
        BuildAvailableMissionCandidates(
            RuntimeScheduledMissionSourceReadResult source,
            IReadOnlyDictionary<string, RuntimeMissionPresentation> presentations)
    {
        var eventsByIdentity = new Dictionary<
            (string Label, int Bucket),
            RuntimeScheduledEventDiagnosticEntry>();
        foreach (var scheduledEvent in source.Events)
        {
            var key = (scheduledEvent.Label, scheduledEvent.Bucket);
            if (!eventsByIdentity.TryAdd(key, scheduledEvent))
            {
                throw new InvalidOperationException(
                    $"duplicate-scheduled-event-identity:{scheduledEvent.Label}:{scheduledEvent.Bucket}");
            }
        }

        var candidates =
            new List<RuntimeAvailableMissionCandidate>(
                source.MissionReferences.Count);
        foreach (var reference in source.MissionReferences)
        {
            if (!eventsByIdentity.TryGetValue(
                    (reference.EventLabel, reference.EventBucket),
                    out var scheduledEvent))
            {
                throw new InvalidOperationException(
                    $"mission-source-event-missing:{reference.EventLabel}:{reference.EventBucket}");
            }

            var presentation = reference.HasReceiver
                && presentations.TryGetValue(
                    reference.Receiver,
                    out var resolvedPresentation)
                    ? resolvedPresentation
                    : reference.HasReceiver
                        ? RuntimeMissionPresentation.Pending(reference.Receiver)
                        : RuntimeMissionPresentation.NoReceiver;
            candidates.Add(
                new RuntimeAvailableMissionCandidate(
                    SourceEventLabel: reference.EventLabel,
                    TriggerType: scheduledEvent.Trigger?.TriggerType ?? int.MinValue,
                    EligibilityDisposition:
                        reference.SourceEventEligibilityDisposition,
                    ReferenceSource: reference.Source,
                    SourcePhase: string.Equals(
                        scheduledEvent.BucketSource,
                        "transition",
                        StringComparison.Ordinal)
                        ? RuntimeAvailableMissionTriggerClassifier
                            .WaitingAfterPerformancePhase
                        : RuntimeAvailableMissionTriggerClassifier.ScheduledPhase,
                    MissionLabel: reference.MissionLabel,
                    DefinitionAvailable: reference.DefinitionAvailable,
                    Title: reference.Title,
                    HasReceiver: reference.HasReceiver,
                    ReceiverLabel: presentation.ReceiverLabel,
                    CharacterName: presentation.CharacterName,
                    SceneNames: presentation.SceneNames.ToArray(),
                    PresentationStatus: presentation.PresentationStatus,
                    DefinitionConditionCount:
                        reference.DefinitionConditionCount,
                    PreNodes: reference.PreNodes.ToArray(),
                    LoopedMission: reference.LoopedMission,
                    Active: reference.Active,
                    Finished: reference.Finished));
        }
        return candidates;
    }

    private void RefreshMissionPresentations()
    {
        var daySceneGeneration = RuntimeSceneReadinessCapture.DaySceneGeneration;
        if (daySceneGeneration < 1
            || !RuntimeSceneReadinessCapture.CanReadDaySceneRuntime()
            || _runtimeMappedGuestSnapshot is not { IsComplete: true } mappedGuests)
        {
            return;
        }

        RuntimeMissionDiagnosticCapture.RefreshPresentations(
            daySceneGeneration,
            mappedGuests);
    }

    private RuntimeAvailableMissionSnapshot PublishAvailableMissionUnavailable(
        long missionGeneration,
        long sourceRevision,
        string status,
        string error)
    {
        var snapshot = _availableMissionState.SetUnavailable(
            missionGeneration,
            sourceRevision,
            status,
            error);
        LogAvailableMissionSnapshot(snapshot);
        return snapshot;
    }

    private void LogAvailableMissionSnapshot(
        RuntimeAvailableMissionSnapshot snapshot)
    {
        var signature = string.Join(
            "|",
            snapshot.RuntimeAvailable,
            snapshot.MissionGeneration,
            snapshot.SourceRevision,
            snapshot.Status,
            snapshot.Error,
            string.Join(",", snapshot.Missions.Select(mission => mission.Label)));
        if (string.Equals(
                signature,
                _lastAvailableMissionLogSignature,
                StringComparison.Ordinal))
        {
            return;
        }

        _lastAvailableMissionLogSignature = signature;
        var message =
            $"Available mission read: available={snapshot.RuntimeAvailable}; "
            + $"missionGeneration={snapshot.MissionGeneration}; "
            + $"sourceRevision={snapshot.SourceRevision}; "
            + $"status={snapshot.Status}; count={snapshot.Missions.Count}; "
            + $"labels=[{string.Join(",", snapshot.Missions.Select(mission => mission.Label))}]; "
            + $"error={snapshot.Error}";
        if (snapshot.RuntimeAvailable)
        {
            _log?.LogInfo(message);
        }
        else
        {
            _log?.LogDebug(message);
        }
    }

    private RareGuestInvitationResult InviteAllRareGuestsFromLocalApi(
        string scope,
        string kizunaLevels,
        RareGuestInvitationWriteExpectation writeExpectation,
        LocalApiWritePermit permit)
    {
        return RunRareGuestInvitationFromLocalApi(
            RareGuestInvitationAction.InviteAll,
            scope: scope,
            kizunaLevels: kizunaLevels,
            writeExpectation: writeExpectation, permit: permit);
    }

    private RareGuestInvitationResult ListRareGuestInvitationsFromLocalApi(string scope, string kizunaLevels)
    {
        return RunRareGuestInvitationFromLocalApi(RareGuestInvitationAction.List, scope: scope, kizunaLevels: kizunaLevels);
    }

    private RareGuestInvitationResult InviteRareGuestFromLocalApi(
        int guestId,
        string scope,
        RareGuestInvitationWriteExpectation writeExpectation,
        LocalApiWritePermit permit)
    {
        return RunRareGuestInvitationFromLocalApi(
            RareGuestInvitationAction.InviteOne,
            guestId,
            scope,
            writeExpectation: writeExpectation, permit: permit);
    }

    /// <summary>
    /// 处理本地 API 发起的稀客邀请读取或邀请请求。
    /// </summary>
    /// <remarks>
    /// 稀客邀请读取依赖日间场景运行时对象。后台线程调用时会入队并等待主线程返回结果。
    /// </remarks>
    private RareGuestInvitationResult RunRareGuestInvitationFromLocalApi(
        RareGuestInvitationAction action,
        int guestId = -1,
        string scope = "",
        string kizunaLevels = "",
        RareGuestInvitationWriteExpectation writeExpectation = default,
        LocalApiWritePermit? permit = null)
    {
        if (ShouldGateNightBusinessRuntime())
        {
            const string reason = "夜间经营会话正在初始化或结束，当前不接受运行时请求。";
            return new RareGuestInvitationResult
            {
                Ok = false,
                RuntimeAvailable = false,
                Status = reason,
                Error = reason,
                Scope = string.IsNullOrWhiteSpace(scope) ? "current" : scope.Trim(),
            };
        }

        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            return ApplyAuthorizedRareGuestInvitation(action, guestId, scope, kizunaLevels, writeExpectation, permit);
        }

        using var pending = new PendingRareGuestInvitation
        {
            Permit = permit,
            Action = action,
            GuestId = guestId,
            Scope = scope,
            KizunaLevels = kizunaLevels,
            WriteExpectation = writeExpectation,
        };
        lock (_rareGuestInvitationLock)
        {
            ThrowIfDisposed();
            if (_pendingRareGuestInvitations.Count >= MaxPendingMainThreadCommandsPerQueue)
            {
                throw new InvalidOperationException("Rare guest invitation queue is full. Retry after the game resumes processing frames.");
            }
            _pendingRareGuestInvitations.Enqueue(pending);
        }

        return pending.WaitForResult(
            TimeSpan.FromSeconds(3.5),
            "Rare guest invitation timed out before the Unity main thread started it.");
    }

    /// <summary>
    /// 处理本地 API 发起的订单自动化请求。
    /// </summary>
    /// <remarks>
    /// 订单自动化会读写订单对象、厨具、桌面显示和库存，必须统一在主线程串行执行。
    /// </remarks>
    private OrderPreparationResult RunOrderActionFromLocalApi(OrderPreparationRequest request, OrderActionKind action)
    {
        if (ShouldGateNightBusinessRuntime())
        {
            return BuildUnavailableOrderResult(
                request,
                "当前夜间经营会话正在初始化或结束，未执行任何游戏操作。",
                RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason);
        }

        AdvanceAutomationCommandEpoch(request.AutomationEpoch);
        if (Thread.CurrentThread.ManagedThreadId != _mainThreadId)
        {
            using var pending = new PendingOrderPreparation
            {
                Request = request,
                Action = action,
                AutomationEpoch = request.AutomationEpoch,
            };
            var enqueued = _automationCommandFence.RunExclusive(currentEpoch =>
            {
                ThrowIfDisposed();
                if (ShouldGateNightBusinessRuntime()) return false;
                if (request.AutomationEpoch != currentEpoch || request.IsBusinessInputCurrent?.Invoke() == false)
                {
                    return false;
                }
                if (_pendingOrderPreparations.Count >= MaxPendingMainThreadCommandsPerQueue)
                {
                    throw new InvalidOperationException("Order action queue is full. Retry after the game resumes processing frames.");
                }
                _pendingOrderPreparations.Enqueue(pending);
                return true;
            });
            if (!enqueued)
            {
                return ShouldGateNightBusinessRuntime()
                    ? BuildUnavailableOrderResult(
                        request,
                        "当前夜间经营会话正在初始化或结束，未执行任何游戏操作。",
                        RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason)
                    : BuildSupersededOrderResult(request);
            }

            return pending.WaitForResult(
                TimeSpan.FromSeconds(3.5),
                "Order action timed out before the Unity main thread started it.");
        }

        return _automationCommandFence.RunExclusive(currentEpoch =>
        {
            if (request.AutomationEpoch != currentEpoch || request.IsBusinessInputCurrent?.Invoke() == false)
            {
                return BuildSupersededOrderResult(request);
            }

            return action switch
            {
                OrderActionKind.PrepareRare => ApplyOrderPreparation(request),
                OrderActionKind.CompleteRare => ApplyOrderCompletion(request),
                OrderActionKind.CompleteNormal => ApplyNormalOrderCompletion(request),
                _ => ApplyOrderPreparation(request),
            };
        });
    }

    private static OrderPreparationResult BuildSupersededOrderResult(OrderPreparationRequest request)
    {
        var result = BuildUnavailableOrderResult(request, "自动化请求对应的配置或运行状态已变化，本次未执行任何游戏操作。");
        result.Automation.Outcome = "cancelled";
        result.Automation.Stage = "command";
        result.Automation.ReasonCode = "automation-command-superseded";
        return result;
    }

    /// <summary>
    /// 执行稀客订单准备动作并刷新快照。
    /// </summary>
    private OrderPreparationResult ApplyOrderPreparation(OrderPreparationRequest request)
    {
        if (!CanRunTimedNightBusinessOrderAction(out var reason, out var reasonCode))
        {
            return BuildUnavailableOrderResult(request, reason, reasonCode);
        }

        var sessionGeneration = RuntimeNightBusinessLifecycle.Generation;
        var started = BeginDiagnosticStage();
        OrderPreparationResult result;
        // 记录完整运行时服务调用，包含其内部 GetExecutionGuard、反射与原生动作；
        // 此数值不能解释为纯原生函数耗时。异常仍按原路径传播，只在 finally 保留耗时。
        using var participationPermit = AcquireRareOrderParticipationAdmission(request, sessionGeneration, _businessContext, out var participationBlocked);
        if (participationBlocked != null) return participationBlocked;
        try { result = RuntimeOrderPreparationService.Prepare(request); }
        finally { EndDiagnosticStage("action.rare.prepare", started); }
        if (!IsNightBusinessSessionCurrent(sessionGeneration)) return result;
        ScheduleCommittedActionRefresh(request, result, sessionGeneration, normal: false);
        _status = result.Ok
            ? L("已准备下一笔稀客订单。", "Next rare-customer order prepared.")
            : L($"准备下一笔稀客订单未完成：{result.Error}", $"Preparing next rare-customer order did not finish: {result.Error}");
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.Automation, "rare order prepared");
        return result;
    }

    /// <summary>
    /// 单独观测控制器原有场景/会话入口检查。只包裹原方法，不复用或缓存检查结果；
    /// 队列代次、写权限和服务内部执行门禁仍在各自原位置逐次验证。
    /// </summary>
    private bool CanRunTimedNightBusinessOrderAction(out string reason, out string reasonCode)
    {
        var started = BeginDiagnosticStage();
        try { return CanRunNightBusinessOrderAction(out reason, out reasonCode); }
        finally { EndDiagnosticStage("action.gate", started); }
    }

    /// <summary>
    /// 检查是否允许执行夜间经营订单自动化。
    /// </summary>
    private bool CanRunNightBusinessOrderAction(out string reason, out string reasonCode)
    {
        reason = "";
        reasonCode = "";
        _activeSceneName = GetActiveSceneName();
        if (ShouldGateNightBusinessRuntime())
        {
            reason = "当前夜间经营会话正在初始化或结束，暂不执行订单自动化。";
            reasonCode = RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason;
            return false;
        }
        if (IsIzakayaPrepActive(_activeSceneName))
        {
            reason = "经营准备界面正在初始化，暂不执行订单自动化。";
            return false;
        }

        if (!IsNightBusinessScene(_activeSceneName))
        {
            reason = "当前不在夜晚经营场景，暂不执行订单自动化。";
            return false;
        }

        var automationGate = RuntimeNightBusinessAutomationGate.Refresh();
        if (!automationGate.Allowed)
        {
            reasonCode = automationGate.BlockReason;
            reason = string.Equals(
                    automationGate.BlockReason,
                    RuntimeNightBusinessAutomationGate.TutorialActiveReason,
                    StringComparison.Ordinal)
                ? "当前为教学经营，自动化已暂停，未执行任何游戏操作。"
                : string.Equals(
                    automationGate.BlockReason,
                    RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason,
                    StringComparison.Ordinal)
                    ? "暂时无法严格确认教学状态，自动化保持暂停，未执行任何游戏操作。"
                    : "当前夜间经营会话不可用，自动化已暂停，未执行任何游戏操作。";
            return false;
        }

        if (_committedActionRefresh.IsPending)
        {
            reasonCode = RuntimeCommittedActionRefresh.PendingReason;
            reason = "送酒已提交，等待本代订单与库存事实重新读取；尚未执行下一动作。";
            return false;
        }

        if (AreInventoryFactsPending())
        {
            reasonCode = InventoryFactsPendingReason;
            reason = "库存发生变化，等待当前代次的真实数量核对；尚未执行游戏操作。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 在当前场景不允许执行订单自动化时构造统一失败结果。
    /// </summary>
    private static OrderPreparationResult BuildUnavailableOrderResult(
        OrderPreparationRequest request,
        string reason,
        string reasonCode = "")
    {
        var result = new OrderPreparationResult
        {
            Ok = false,
            Error = reason,
            Order = new OrderPreparationOrder
            {
                DeskCode = request.DeskCode,
                GuestId = request.GuestId,
                GuestName = request.GuestName,
                FoodTag = request.FoodTag,
                BeverageTag = request.BeverageTag,
            },
            RecipeId = request.RecipeId,
            RecipeName = request.RecipeName,
            BeverageId = request.BeverageId,
            BeverageName = request.BeverageName,
        };
        var automationGateInterrupted = reasonCode is RuntimeNightBusinessAutomationGate.TutorialActiveReason
            or RuntimeNightBusinessAutomationGate.TutorialStateUnavailableReason;
        var lifecycleUnavailable = string.Equals(
            reasonCode,
            RuntimeNightBusinessAutomationGate.LifecycleUnavailableReason,
            StringComparison.Ordinal);
        result.Automation.Outcome = automationGateInterrupted
            ? "interrupted"
            : lifecycleUnavailable
                ? "cancelled"
                : "retryable-failure";
        result.Automation.Stage = "runtime";
        result.Automation.ReasonCode = string.IsNullOrWhiteSpace(reasonCode) ? "runtime-unavailable" : reasonCode;
        result.Automation.RetryAfterMs = automationGateInterrupted || lifecycleUnavailable ? 0 : 1000;
        if (reasonCode is RuntimeCommittedActionRefresh.PendingReason or InventoryFactsPendingReason)
        {
            // 专用事实等待不算动作失败或开锅成功，不清除已送酒状态，也不重放旧命令。
            result.Automation.Outcome = "waiting";
            result.Automation.RetryAfterMs = 250;
        }
        result.Steps.Add(new OrderPreparationStep
        {
            Code = result.Automation.ReasonCode,
            Name = "场景检查",
            Ok = false,
            Message = reason,
        });
        return result;
    }

    private OrderPreparationResult ApplyOrderCompletion(OrderPreparationRequest request)
    {
        if (!CanRunTimedNightBusinessOrderAction(out var reason, out var reasonCode))
        {
            return BuildUnavailableOrderResult(request, reason, reasonCode);
        }

        var sessionGeneration = RuntimeNightBusinessLifecycle.Generation;
        var started = BeginDiagnosticStage();
        OrderPreparationResult result;
        using var participationPermit = AcquireRareOrderParticipationAdmission(request, sessionGeneration, _businessContext, out var participationBlocked);
        if (participationBlocked != null) return participationBlocked;
        try { result = RuntimeOrderPreparationService.CompleteFirst(request); }
        finally { EndDiagnosticStage("action.rare.complete", started); }
        if (!IsNightBusinessSessionCurrent(sessionGeneration)) return result;
        _status = result.Ok
            ? L("已完成当前第一笔稀客订单。", "First rare-customer order completed.")
            : L($"完成当前第一笔稀客订单失败：{result.Error}", $"Completing first rare-customer order failed: {result.Error}");
        // 结果失败/等待时也保留原有强制刷新；本轮仅拆分计时，不改变其执行条件。
        started = BeginDiagnosticStage();
        try { RefreshBusinessContext(false, force: true); }
        finally { EndDiagnosticStage("action.refresh.rare", started); }
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.Automation, "rare order completed");
        return result;
    }

    private OrderPreparationResult ApplyNormalOrderCompletion(OrderPreparationRequest request)
    {
        if (!CanRunTimedNightBusinessOrderAction(out var reason, out var reasonCode))
        {
            return BuildUnavailableOrderResult(request, reason, reasonCode);
        }

        var sessionGeneration = RuntimeNightBusinessLifecycle.Generation;
        var started = BeginDiagnosticStage();
        OrderPreparationResult result;
        try { result = RuntimeOrderPreparationService.CompleteNormalFirst(request); }
        finally { EndDiagnosticStage("action.normal.complete", started); }
        if (!IsNightBusinessSessionCurrent(sessionGeneration)) return result;
        _status = result.Ok
            ? L("已处理当前第一笔普客订单。", "First normal-customer order handled.")
            : L($"处理当前第一笔普客订单未完成：{result.Error}", $"Handling first normal-customer order did not finish: {result.Error}");
        started = BeginDiagnosticStage();
        try
        {
            // 让帧回执在下一 Update 与库存一起重采，避免先发布“新送酒+旧库存”的混合快照，
            // 同时省去这一次随后必被覆盖的即时普客全量读取。其它动作保持原强制刷新语义。
            if (!ScheduleCommittedActionRefresh(request, result, sessionGeneration, normal: true))
                RefreshNormalBusinessContext(force: true);
        }
        finally { EndDiagnosticStage("action.refresh.normal", started); }
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.NormalBusiness | LocalApiSnapshotDirtyDomain.Automation, "normal order action completed");
        return result;
    }

    private static bool IsNightBusinessSessionCurrent(long generation)
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        return lifecycle.IsActive && lifecycle.Generation == generation;
    }

    /// <summary>
    /// 回执只能安排下一帧读取。现在就撤销库存“已新鲜读取”标记，避免发布尚未重采的旧数量；
    /// 旧值仍可供只读展示，真正的执行门禁由 OrderActionFactsReady 和现帧检查共同承担。
    /// </summary>
    private bool ScheduleCommittedActionRefresh(OrderPreparationRequest request,
        OrderPreparationResult result, long generation, bool normal)
    {
        if (!_committedActionRefresh.Schedule(generation, _runtimeUpdateSequence, normal, request, result)) return false;
        _lastRuntimeReadUtc = DateTime.MinValue;
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Automation | LocalApiSnapshotDirtyDomain.Runtime,
            "committed action facts pending");
        return true;
    }

    /// <summary>
    /// 将一次真实库存读取和必要的强制订单读取放在同一主线程边界，之后才恢复新增动作。
    /// 不修改通用五秒缓存策略、不使用旧 _state 的非空性证明成功，也不填造送酒事实。
    /// 暂时失败每秒最多重试一次；关闭普通自动刷新仍会完成已提交动作的必要观察。
    /// </summary>
    private void ProcessCommittedActionRefresh()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!_committedActionRefresh.TryBegin(lifecycle.Generation, _runtimeUpdateSequence,
                Time.realtimeSinceStartup, lifecycle.IsActive, out var batch)) return;
        _committedRefreshAttemptFrame = _runtimeUpdateSequence;
        var inventoryRead = false;
        var normalRead = false;
        var rareRead = false;
        using var timing = RuntimePerformanceDiagnostics.MeasureStage("action.refresh.committedFacts");
        try
        {
            using (RuntimePerformanceDiagnostics.MeasureStage("action.refresh.inventory"))
                inventoryRead = TryRefreshRuntimeState(manual: false, reconcileInventory: false);
            if (!inventoryRead || !IsNightBusinessSessionCurrent(batch.Generation)) return;
            if (batch.Normal)
            {
                var before = _normalContextReadRevision;
                var context = RefreshNormalBusinessContext(force: true);
                normalRead = _normalContextReadRevision != before && context?.OrdersReadComplete == true
                    && string.IsNullOrEmpty(context.Error);
            }
            if (!IsNightBusinessSessionCurrent(batch.Generation)) return;
            if (batch.Rare)
            {
                var before = _rareContextReadRevision;
                RefreshBusinessContext(manual: false, force: true);
                rareRead = _rareContextReadRevision != before && _businessContext?.OrdersReadComplete == true
                    && string.IsNullOrEmpty(_businessContext.Error);
            }
        }
        finally
        {
            lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
            _committedActionRefresh.Complete(batch, lifecycle.Generation, lifecycle.IsActive,
                inventoryRead, normalRead, rareRead);
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Automation | LocalApiSnapshotDirtyDomain.Runtime
                | LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.NormalBusiness,
                "committed action facts sampled");
        }
    }

    /// <summary>只使用刚读出的托管订单，不额外查询游戏；诊断身份按种类、代次、生命周期关联。</summary>
    private void RecordOrderArrivals(NightBusinessContext context)
    {
        if (!_performanceDiagnosticsEnabled) return;
        var timestamp = Stopwatch.GetTimestamp();
        var generation = RuntimeNightBusinessLifecycle.Generation;
        foreach (var order in context.Orders)
        {
            _frameStallDiagnostics.ObserveOrder(timestamp, generation, normal: false,
                order.OrderLifecycleSequence, order.TraceId);
            _firstOrderFrames?.Observe(generation, order.OrderLifecycleSequence, false, order.TraceId);
        }
    }

    private void RecordOrderArrivals(NormalBusinessContext context)
    {
        if (!_performanceDiagnosticsEnabled) return;
        var timestamp = Stopwatch.GetTimestamp();
        var generation = RuntimeNightBusinessLifecycle.Generation;
        foreach (var order in context.Orders)
        {
            _frameStallDiagnostics.ObserveOrder(timestamp, generation, normal: true,
                order.OrderLifecycleSequence, order.TraceId);
            _firstOrderFrames?.Observe(generation, order.OrderLifecycleSequence, true, order.TraceId);
        }
    }

    /// <summary>
    /// 消费后台线程提交的订单自动化队列。
    /// </summary>
    /// <remarks>
    /// 每帧最多执行一个有效命令；已经超时取消的排队命令只出队不执行。
    /// </remarks>
    private void ProcessPendingOrderPreparations()
    {
        while (true)
        {
            var processState = _automationCommandFence.RunExclusive(currentEpoch =>
            {
                var pending = _pendingOrderPreparations.Count == 0 ? null : _pendingOrderPreparations.Dequeue();
                if (pending == null) return 0;
                var superseded = pending.AutomationEpoch != currentEpoch || pending.Request.IsBusinessInputCurrent?.Invoke() == false;
                if (!pending.TryBegin()) return 1;

                try
                {
                    // 输入在排队期间过期时，向调度器明确回报本次尚未执行任何游戏动作。
                    // TryBegin 与等待线程的超时取消互斥。已取消的请求已在上方跳过，
                    // 成功取得请求的主线程才可完成回执，随后继续寻找本帧可执行的有效命令。
                    if (superseded)
                    {
                        pending.Complete(BuildSupersededOrderResult(pending.Request));
                        return 1;
                    }
                    var result = pending.Action switch
                    {
                        OrderActionKind.PrepareRare => ApplyOrderPreparation(pending.Request),
                        OrderActionKind.CompleteRare => ApplyOrderCompletion(pending.Request),
                        OrderActionKind.CompleteNormal => ApplyNormalOrderCompletion(pending.Request),
                        _ => ApplyOrderPreparation(pending.Request),
                    };
                    pending.Complete(result);
                }
                catch (Exception ex)
                {
                    pending.Fail(ex);
                }

                return 2;
            });
            if (processState == 0 || processState == 2) return;
        }
    }

    private void ProcessPendingAvailableMissionReads()
    {
        while (true)
        {
            PendingAvailableMissionRead? pending;
            lock (_availableMissionReadLock)
            {
                pending = _pendingAvailableMissionReads.Count == 0
                    ? null
                    : _pendingAvailableMissionReads.Dequeue();
            }

            if (pending == null) return;
            if (!pending.TryBegin()) continue;

            try
            {
                pending.Complete(CaptureAvailableMissions());
            }
            catch (Exception ex)
            {
                pending.Fail(ex);
            }

            return;
        }
    }

    /// <summary>
    /// 消费后台线程提交的稀客邀请队列。
    /// </summary>
    private void ProcessPendingRareGuestInvitations()
    {
        while (true)
        {
            PendingRareGuestInvitation? pending;
            lock (_rareGuestInvitationLock)
            {
                pending = _pendingRareGuestInvitations.Count == 0 ? null : _pendingRareGuestInvitations.Dequeue();
            }

            if (pending == null) return;
            if (!pending.TryBegin()) continue;

            try
            {
                pending.Complete(ApplyAuthorizedRareGuestInvitation(
                    pending.Action,
                    pending.GuestId,
                    pending.Scope,
                    pending.KizunaLevels,
                    pending.WriteExpectation, pending.Permit));
            }
            catch (Exception ex)
            {
                pending.Fail(ex);
            }

            return;
        }
    }

    /// <summary>
    /// 执行稀客邀请列表读取或邀请动作。
    /// </summary>
    private RareGuestInvitationResult ApplyAuthorizedRareGuestInvitation(
        RareGuestInvitationAction action, int guestId, string scope, string kizunaLevels,
        RareGuestInvitationWriteExpectation expectation, LocalApiWritePermit? permit)
    {
        if (action == RareGuestInvitationAction.List)
            return ApplyRareGuestInvitation(action, guestId, scope, kizunaLevels, expectation);
        if (permit == null) throw new InvalidOperationException("稀客邀请缺少已验证的主设备写入许可。");
        // 主线程内在同一权威锁下复核并写入；切主不能插入检查与实际邀请之间。
        return permit.Execute(() => ApplyRareGuestInvitation(action, guestId, scope, kizunaLevels, expectation));
    }

    private RareGuestInvitationResult ApplyRareGuestInvitation(
        RareGuestInvitationAction action,
        int guestId,
        string scope,
        string kizunaLevels = "",
        RareGuestInvitationWriteExpectation writeExpectation = default)
    {
        if (!CanRunRareGuestInvitationAction(out var waitReason))
        {
            return new RareGuestInvitationResult
            {
                Ok = false,
                RuntimeAvailable = false,
                Status = waitReason,
                Error = waitReason,
                Scope = string.IsNullOrWhiteSpace(scope) ? "current" : scope.Trim(),
            };
        }

        if (action != RareGuestInvitationAction.List
            && !RuntimeRareGuestInvitationService.TryValidateWriteExpectation(
                writeExpectation,
                out var staleReason))
        {
            return new RareGuestInvitationResult
            {
                Ok = false,
                RuntimeAvailable = false,
                Status = staleReason,
                Error = staleReason,
                Scope = string.IsNullOrWhiteSpace(scope) ? "current" : scope.Trim(),
            };
        }

        var result = action switch
        {
            RareGuestInvitationAction.List => RuntimeRareGuestInvitationService.ListAvailable(_repository, _log, scope, kizunaLevels),
            RareGuestInvitationAction.InviteOne => RuntimeRareGuestInvitationService.InviteOne(
                _repository,
                guestId,
                _log,
                scope,
                writeExpectation),
            _ => RuntimeRareGuestInvitationService.InviteAllAvailable(
                _repository,
                _log,
                scope,
                kizunaLevels,
                writeExpectation),
        };
        if (action != RareGuestInvitationAction.List)
        {
            _status = result.Ok
                ? result.Status
                : L($"邀请稀客失败：{result.Error ?? result.Status}", $"Rare guest invitation failed: {result.Error ?? result.Status}");
            MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Runtime, "rare guest invitation changed");
        }
        return result;
    }

    private bool CanRunRareGuestInvitationAction(out string reason)
    {
        return CanReadRareGuestInvitationRuntime(out reason);
    }

    /// <summary>
    /// 轮询出锅直送队列并发布产生的自动化消息。
    /// </summary>
    /// <remarks>
    /// 离开夜间经营场景时立即取消自动料理 job，避免下一次经营复用旧厨具对象引用。
    /// </remarks>
    private void ProcessAutomationCookingJobs()
    {
        if (ShouldGateNightBusinessRuntime()) return;
        if (!RuntimeOrderPreparationService.HasAutomationCookingJobs) return;

        if (!IsNightBusinessScene(_activeSceneName))
        {
            return;
        }

        if (Time.realtimeSinceStartup < _nextAutomationCookingJobProcessAt) return;
        _nextAutomationCookingJobProcessAt = Time.realtimeSinceStartup + AutomationCookingJobProcessIntervalSeconds;

        var timeoutEligible = Time.timeScale > 0f
            && _runtimeLoaded
            && IsNightBusinessScene(_activeSceneName)
            && !IsIzakayaPrepActive(_activeSceneName);
        var processResult = Measure(
            "automation.collect",
            () => RuntimeOrderPreparationService.ProcessAutomationCookingJobs(timeoutEligible));
        foreach (var message in processResult.Messages)
        {
            _status = message;
            _log?.LogInfo(message);
        }

        if (processResult.Changed)
        {
            MarkLocalApiSnapshotDirty(
                LocalApiSnapshotDirtyDomain.Automation | LocalApiSnapshotDirtyDomain.NormalBusiness | LocalApiSnapshotDirtyDomain.RareBusiness,
                "automation cooking job changed");
        }
    }

    /// <summary>
    /// 消费单项库存编辑队列。
    /// </summary>
    private void ProcessPendingInventoryEdits()
    {
        while (true)
        {
            PendingInventoryEdit? pending;
            lock (_inventoryEditLock)
            {
                pending = _pendingInventoryEdits.Count == 0 ? null : _pendingInventoryEdits.Dequeue();
            }

            if (pending == null) return;
            if (!pending.TryBegin()) continue;

            try
            {
                // 等待主线程期间允许切主；实际写入必须重新核验原请求的设备和修订。
                pending.Complete(pending.Permit.Execute(() => ApplyInventoryEdit(
                    pending.ItemType, pending.ItemId, pending.Quantity, pending.ExpectedQuantity)));
            }
            catch (Exception ex)
            {
                pending.Fail(ex);
            }

            return;
        }
    }

    /// <summary>
    /// 消费批量库存编辑队列。
    /// </summary>
    private void ProcessPendingInventoryBulkEdits()
    {
        while (true)
        {
            PendingInventoryBulkEdit? pending;
            lock (_inventoryEditLock)
            {
                pending = _pendingInventoryBulkEdits.Count == 0 ? null : _pendingInventoryBulkEdits.Dequeue();
            }

            if (pending == null) return;
            if (!pending.TryBegin()) continue;

            try
            {
                pending.Complete(pending.Permit.Execute(() => ApplyInventoryBulkEdit(pending.ItemType, pending.ItemIds, pending.Quantity)));
            }
            catch (Exception ex)
            {
                pending.Fail(ex);
            }

            return;
        }
    }

    /// <summary>
    /// 在主线程执行库存数量写入，并刷新依赖库存的运行时快照。
    /// </summary>
    private RuntimeInventoryEditResult ApplyInventoryEdit(string itemType, int itemId, int quantity,
        int? expectedQuantity)
    {
        var result = RuntimeInventoryEditor.SetQuantity(itemType, itemId, quantity, expectedQuantity);
        _status = result.Error == null
            ? L(
                $"库存已修改：{result.ItemType} #{result.ItemId} {result.PreviousQuantity} -> {result.Quantity}",
                $"Inventory changed: {result.ItemType} #{result.ItemId} {result.PreviousQuantity} -> {result.Quantity}")
            : L($"库存修改失败：{result.Error}", $"Inventory edit failed: {result.Error}");
        RefreshRuntimeState(false);
        RefreshBusinessContext(false);
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Runtime | LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.NormalBusiness, "inventory edited");
        return result;
    }

    /// <summary>
    /// 在主线程执行批量库存写入，并汇总成功、未变化和失败数量。
    /// </summary>
    private RuntimeInventoryBulkEditResult ApplyInventoryBulkEdit(string itemType, IReadOnlyList<int> itemIds, int quantity)
    {
        var normalizedType = itemType;
        var changed = 0;
        var unchanged = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var itemId in itemIds.Where(id => id >= 0).Distinct().OrderBy(id => id))
        {
            try
            {
                var result = RuntimeInventoryEditor.SetQuantity(itemType, itemId, quantity);
                normalizedType = result.ItemType;
                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    failed++;
                    if (errors.Count < 8) errors.Add($"#{itemId}: {result.Error}");
                    continue;
                }

                if (result.Changed) changed++;
                else unchanged++;
            }
            catch (Exception ex)
            {
                failed++;
                if (errors.Count < 8) errors.Add($"#{itemId}: {ex.Message}");
            }
        }

        var total = changed + unchanged + failed;
        _status = L(
            $"批量库存修改：{normalizedType} 共 {total} 项，变更 {changed}，未变 {unchanged}，失败 {failed}",
            $"Inventory bulk edit: {normalizedType} total {total}, changed {changed}, unchanged {unchanged}, failed {failed}");
        RefreshRuntimeState(false);
        RefreshBusinessContext(false);
        MarkLocalApiSnapshotDirty(LocalApiSnapshotDirtyDomain.Runtime | LocalApiSnapshotDirtyDomain.RareBusiness | LocalApiSnapshotDirtyDomain.NormalBusiness, "inventory bulk edited");

        return new RuntimeInventoryBulkEditResult
        {
            ItemType = normalizedType,
            RequestedQuantity = Math.Clamp(quantity, 0, 9999),
            Total = total,
            Changed = changed,
            Unchanged = unchanged,
            Failed = failed,
            Errors = errors,
        };
    }

    /// <summary>
    /// 清除全部已加载运行时状态。
    /// </summary>
    /// <remarks>
    /// 用于主菜单、未加载存档等场景。会同时清空订单捕获、出锅直送队列和厨具高亮，避免跨存档残留。
    /// </remarks>
    private void ClearLoadedRuntime(string status)
    {
        _state = null;
        _runtimeLoaded = false;
        _businessContext = new NightBusinessContext
        {
            Error = status,
        };
        _normalBusinessContext = null;
        _nextNormalBusinessRefreshAt = 0f;
        ResetNightBusinessRefreshCache();
        ResetNormalBusinessRefreshCache();
        _runtimeMappedGuestSnapshot = null;
        RuntimeMappedGuestCatalog.ResetSnapshot();
        _runtimeSource = "";
        _runtimeStateSignature = "";
        _lastRuntimeReadUtc = DateTime.MinValue;
        _status = status;
    }

    /// <summary>
    /// 清除夜间经营专属状态，但保留基础推荐运行时数据。
    /// </summary>
    private void ClearNightBusinessRuntime(string status)
    {
        ClearNightBusinessControllerState(status);
    }

    private void ClearNightBusinessControllerState(string status)
    {
        _committedActionRefresh.Reset();
        _businessContext = new NightBusinessContext
        {
            Source = status,
        };
        _normalBusinessContext = null;
        _nextNormalBusinessRefreshAt = 0f;
        ResetNightBusinessRefreshCache();
        ResetNormalBusinessRefreshCache();
        ClearPlacedCookersFromCurrentState("not in night business scene");
        _status = status;
    }

    private void ResetNightBusinessRefreshCache()
    {
        _nextRareFactsReconcileAt = 0f;
        _businessContextSpecialOrderVersion = long.MinValue;
        _businessContextSceneName = "";
        _nextStableBusinessContextRescanAt = 0f;
    }

    private void ResetNormalBusinessRefreshCache()
    {
        _nextNormalFactsReconcileAt = 0f;
        _normalBusinessContextCaptureVersion = long.MinValue;
    }

    /// <summary>
    /// 从当前推荐状态中移除摆放厨具快照。
    /// </summary>
    /// <remarks>
    /// 不在夜间经营场景时厨具对象引用会失效，但库存和解锁料理仍可继续用于推荐。
    /// </remarks>
    private void ClearPlacedCookersFromCurrentState(string status)
    {
        if (_state == null) return;
        if (_state.PlacedCookers.Count == 0
            && _state.NightCookingRules.Status == "inactive"
            && _state.PlacedCookerTypeIds.Count == 0
            && !_state.PlacedCookerSnapshotComplete
            && _state.PlacedCookerControllerCount == 0
            && _state.PlacedCookerEmptyControllerCount == 0
            && _state.PlacedCookerLockedControllerCount == 0
            && _state.PlacedCookerReadFailureCount == 0
            && string.Equals(_state.PlacedCookerStatus, status, StringComparison.Ordinal))
        {
            return;
        }

        _state.PlacedCookers.Clear();
        _state.NightCookingRules = NightCookingRules.Inactive;
        _state.PlacedCookerTypeIds.Clear();
        _state.PlacedCookerSnapshotComplete = false;
        _state.PlacedCookerControllerCount = 0;
        _state.PlacedCookerEmptyControllerCount = 0;
        _state.PlacedCookerLockedControllerCount = 0;
        _state.PlacedCookerReadFailureCount = 0;
        _state.PlacedCookerStatus = status;
        _runtimeStateSignature = BuildRecommendationStateSignature(_state);
        _businessFallbackState = null;
    }

    /// <summary>
    /// 判断夜间经营上下文是否可用于推荐和订单自动化。
    /// </summary>
    private static bool HasActiveNightBusinessContext(NightBusinessContext? context)
    {
        if (context == null) return false;
        var status = $"{context.Source}; {context.Error}";
        if (string.IsNullOrWhiteSpace(context.Source) && !string.IsNullOrWhiteSpace(context.Error)) return false;
        if (status.Contains("not in", StringComparison.OrdinalIgnoreCase)
            || status.Contains("not loaded", StringComparison.OrdinalIgnoreCase)
            || status.Contains("non-game", StringComparison.OrdinalIgnoreCase)
            || status.Contains("No active business scene", StringComparison.OrdinalIgnoreCase)
            || status.Contains("不在", StringComparison.OrdinalIgnoreCase)
            || status.Contains("未加载", StringComparison.OrdinalIgnoreCase)
            || status.Contains("当前无经营场景", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 取得经营页可用的推荐状态。
    /// </summary>
    /// <remarks>
    /// 若基础运行时状态暂不可读但夜间订单存在，则构造一次目录兜底供订单展示；
    /// 兜底没有完整库存及流行规则来源，不能借全可用 ID 恢复自动推荐许可。
    /// </remarks>
    private RecommendationState GetBusinessRecommendationState()
    {
        if (_state != null) return _state;
        var fallbackRules = RuntimeNightBusinessLifecycle.IsActive ? NightCookingRules.Unavailable : NightCookingRules.Inactive;
        if (_repository == null) return new RecommendationState { NightCookingRules = fallbackRules };

        if (_businessFallbackState == null || _businessFallbackState.NightCookingRules != fallbackRules)
        {
            _businessFallbackState = RecommendationState.AllAvailable(_repository);
            _businessFallbackState.NightCookingRules = fallbackRules;
            ApplyConfigOverrides(_businessFallbackState);
        }

        return _businessFallbackState;
    }

    /// <summary>
    /// 生成推荐状态签名，用于判断运行时状态是否发生会影响推荐的变化。
    /// </summary>
    private static string BuildRecommendationStateSignature(RecommendationState state)
    {
        unchecked
        {
            var hash = 17;
            hash = HashIds(hash, state.AvailableRecipeIds);
            hash = HashIds(hash, state.AvailableBeverageIds);
            // 运行态去重不能吞掉单独的图鉴变化；这两个字段仅发布展示事实，不修改候选集。
            hash = (hash * 31) + (state.BeverageUnlockReadReady ? 1 : 0);
            hash = HashIds(hash, state.UnlockedBeverageIds);
            hash = HashIds(hash, state.AvailableIngredientIds);
            foreach (var item in state.OwnedIngredientQty.OrderBy(item => item.Key))
            {
                hash = (hash * 31) + item.Key;
                hash = (hash * 31) + item.Value;
            }
            foreach (var item in state.OwnedBeverageQty.OrderBy(item => item.Key))
            {
                hash = (hash * 31) + item.Key;
                hash = (hash * 31) + item.Value;
            }

            hash = RuntimeCookerSnapshotContentSignature.Append(hash, state);
            hash = (hash * 31) + state.NightCookingRules.Signature.GetHashCode(StringComparison.Ordinal);
            hash = (hash * 31) + (state.PopularFoodTag?.GetHashCode() ?? 0);
            hash = (hash * 31) + (state.PopularHateFoodTag?.GetHashCode() ?? 0);
            // 在运行态去重前纳入完整规则，避免第二个流行标签变化被旧标量签名吞掉。
            hash = (hash * 31) + (state.PopularityTagsAvailable ? 1 : 0);
            foreach (var tags in new[] { state.PopularFoodTags, state.PopularHateFoodTags,
                         state.PopularBeverageTags, state.PopularHateBeverageTags })
            {
                var values = tags.Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal).ToArray();
                hash = (hash * 31) + values.Length;
                foreach (var tag in values) hash = (hash * 31) + tag.GetHashCode();
            }
            hash = (hash * 31) + (state.FamousShopEnabled ? 1 : 0);
            return hash.ToString("X8");
        }
    }

    private static int HashIds(int seed, IEnumerable<int> values)
    {
        unchecked
        {
            var hash = seed;
            foreach (var value in values.OrderBy(value => value))
            {
                hash = (hash * 31) + value;
            }

            return hash;
        }
    }

    private void LogRuntimeError(Exception ex, bool manual)
    {
        var message = ex.Message;
        if (!manual && string.Equals(_lastRuntimeErrorMessage, message, StringComparison.Ordinal)) return;

        _lastRuntimeErrorMessage = message;
        _log?.LogError(ex);
    }

    private void ApplyConfigOverrides(RecommendationState state)
    {
        if (_config == null) return;
        if (!string.IsNullOrWhiteSpace(_config.PopularFoodTagOverride.Value))
        {
            var overrideTag = _config.PopularFoodTagOverride.Value.Trim();
            state.PopularFoodTag = overrideTag;
            // 手动覆盖只替换食品喜爱集合；不授予完整采集标志，也不覆盖酒水及厌恶侧。
            state.PopularFoodTags = Array.AsReadOnly(new[] { overrideTag });
        }

        if (!string.IsNullOrWhiteSpace(_config.PopularHateFoodTagOverride.Value))
        {
            var overrideTag = _config.PopularHateFoodTagOverride.Value.Trim();
            state.PopularHateFoodTag = overrideTag;
            state.PopularHateFoodTags = Array.AsReadOnly(new[] { overrideTag });
        }

        if (_config.FamousShopOverride.Value)
        {
            state.FamousShopEnabled = true;
            // 显式名店覆盖保留旧配置含义；真实完整路径由标签集合驱动，不能只改变展示布尔值。
            state.PopularFoodTags = Array.AsReadOnly(state.PopularFoodTags.Append("招牌")
                .Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal).ToArray());
        }
    }

    private static void OpenDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true,
            });
            return;
        }

        var opener = OperatingSystem.IsMacOS() ? "open" : "xdg-open";
        Process.Start(new ProcessStartInfo
        {
            FileName = opener,
            ArgumentList = { directory },
            UseShellExecute = false,
        });
    }

    private bool IsNonGameplayScene(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return true;
        var normalized = sceneName.Trim();
        var compact = normalized.Replace(" ", "", StringComparison.Ordinal);
        if (IsMainMenuPanelActive()
            || normalized.Contains("entry", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("title", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("menu", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("loading", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "Main", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("Main Scene", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("MainScene", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("MainMenu", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (_config == null) return false;
        return ContainsConfiguredKeyword(sceneName, _config.NonGameplaySceneKeywords.Value);
    }

    /// <summary>
    /// 判断当前场景是否允许读取基础运行时推荐状态。
    /// </summary>
    /// <param name="sceneName">Unity 当前激活场景名。</param>
    /// <param name="reason">不可读取时返回面向 UI 的原因。</param>
    private bool CanReadRuntimeStateInCurrentScene(string sceneName, out string reason)
    {
        reason = "";
        if (IsNonGameplayScene(sceneName))
        {
            reason = L(
                "当前游戏运行时数据不可用：当前处于非游戏内页面。",
                "Live game runtime data unavailable: this is not an in-game page.");
            return false;
        }

        if (IsIzakayaPrepActive(sceneName))
        {
            if (IsIzakayaPrepPanelReady()) return true;

            reason = L(
                "经营准备界面正在初始化；等待游戏准备面板完成打开后读取运行态。",
                "Izakaya prep is initializing; waiting for the game prep panel to finish opening before reading live runtime state.");
            return false;
        }

        if (IsNightBusinessScene(sceneName))
        {
            if (RuntimeNightBusinessLifecycle.IsActive) return true;

            reason = L(
                "夜间经营运行时尚未就绪或正在结束；暂不读取游戏对象。",
                "Night-business runtime is not ready or is closing; game objects are not read.");
            return false;
        }

        if (!IsDaySceneRuntimeScene(sceneName))
        {
            reason = L(
                "等待日间场景运行态初始化完成；暂不读取游戏运行态。",
                "Waiting for day-scene runtime data before reading live runtime state.");
            return false;
        }

        if (!IsDayScenePanelReady())
        {
            reason = L(
                "日间场景正在初始化；暂不读取游戏运行态。",
                "Day scene is initializing; live runtime state is not read yet.");
            return false;
        }

        return true;
    }

    private static bool IsDayScenePanelReady()
    {
        return RuntimeSceneReadinessCapture.CanReadDaySceneRuntime() && IsDayScenePanelActive();
    }

    private static bool IsIzakayaPrepPanelReady()
    {
        return RuntimeSceneReadinessCapture.IzakayaPrepReady && IsIzakayaPrepPanelActiveInWorkPrepRoot();
    }

    private static bool IsNightBusinessScene(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return false;

        var normalized = sceneName.Trim();
        return string.Equals(normalized, "Work", StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, "WorkScene", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("WorkScene", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIzakayaPrepScene(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return false;

        var normalized = sceneName.Trim();
        if (normalized.Contains("WorkPrep", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("IzakayaConfig", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("IzakayaPrep", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalized.Contains("Prep", StringComparison.OrdinalIgnoreCase)
            && (normalized.Contains("Work", StringComparison.OrdinalIgnoreCase)
                || normalized.Contains("Izakaya", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 判断当前是否是可读取日间运行时对象的场景。
    /// </summary>
    private bool IsDaySceneRuntimeScene(string sceneName)
    {
        if (string.IsNullOrWhiteSpace(sceneName)) return false;
        if (IsNonGameplayScene(sceneName)) return false;
        if (IsNightBusinessScene(sceneName)) return false;
        if (IsIzakayaPrepScene(sceneName)) return false;
        return IsDayScenePanelActive();
    }

    private static bool IsIzakayaPrepActive(string sceneName)
    {
        if (IsIzakayaPrepScene(sceneName)) return true;
        if (IsNightBusinessScene(sceneName)) return false;
        return IsIzakayaPrepPanelActiveInWorkPrepRoot();
    }

    /// <summary>
    /// 判断日间运行时读取是否应被经营准备面板阻塞。
    /// </summary>
    /// <remarks>
    /// 部分场景名仍像日间场景，但经营准备面板已经激活，此时读取稀客候选容易拿到过期对象。
    /// </remarks>
    private static bool ShouldBlockDaySceneRuntimeReads(string sceneName)
    {
        if (IsIzakayaPrepScene(sceneName)) return true;
        if (IsNightBusinessScene(sceneName)) return false;
        return IsIzakayaPrepPanelActiveInWorkPrepRoot();
    }

    private static bool IsIzakayaPrepPanelActiveInWorkPrepRoot()
    {
        return FindActiveIzakayaPrepPanelInWorkPrepRoot() != null;
    }

    private static bool IsMainMenuPanelActive()
    {
        return FindActiveGameObject("MainMenuPannel") != null
            || FindActiveGameObject("MainMenuPannel(Clone)") != null
            || FindActiveGameObject("EventMainMenuPannel") != null
            || FindActiveGameObject("EventMainMenuPannel(Clone)") != null;
    }

    private static bool IsDayScenePanelActive()
    {
        return FindActiveGameObject("DaySceneSustainedPannel") != null
            || FindActiveGameObject("DaySceneSustainedPannel(Clone)") != null;
    }

    private static GameObject? FindActiveGameObject(string name)
    {
        try
        {
            var gameObject = GameObject.Find(name);
            return gameObject != null && gameObject.activeInHierarchy ? gameObject : null;
        }
        catch
        {
            return null;
        }
    }

    private static GameObject? FindActiveIzakayaPrepPanelInWorkPrepRoot()
    {
        try
        {
            var panel = GameObject.Find("IzakayaConfigPannelNew(Clone)")
                ?? GameObject.Find("IzakayaConfigPannelNew");
            if (panel == null || !panel.activeInHierarchy) return null;
            return HasWorkPrepAncestor(panel.transform) ? panel : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasWorkPrepAncestor(Transform? transform)
    {
        for (var current = transform; current != null; current = current.parent)
        {
            var name = current.name ?? "";
            if (name.Contains("WorkPrep", StringComparison.OrdinalIgnoreCase)
                || name.Contains("WorkPrepScenePannelRoot", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string GetActiveSceneName()
    {
        try
        {
            return SceneManager.GetActiveScene().name ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static bool ContainsConfiguredKeyword(string value, string keywords)
    {
        if (string.IsNullOrWhiteSpace(value) || string.IsNullOrWhiteSpace(keywords)) return false;

        foreach (var keyword in keywords.Split(new[] { ',', ';', '|', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = keyword.Trim();
            if (normalized.Length == 0) continue;
            if (value.IndexOf(normalized, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        }

        return false;
    }

    private string FormatSourceDescription(string source)
    {
        return source == "Game runtime live data"
            ? L("游戏实时运行时数据", "Game runtime live data")
            : source;
    }

    private static string RuntimeReasonZh(string reason)
    {
        return reason switch
        {
            "RunTimeStorage type is not loaded." => "RunTimeStorage 类型尚未加载。",
            "RunTimePlayerData type is not loaded." => "RunTimePlayerData 类型尚未加载。",
            "RunTimeStorage live-data methods are not available." => "RunTimeStorage 实时数据方法不可用。",
            "RunTimePlayerData live-data methods are not available." => "RunTimePlayerData 实时数据方法不可用。",
            "Game runtime data is empty; game progress may not be loaded." => "游戏运行时基础数据为空，可能处于夜间经营或进度尚未完全加载。",
            _ => reason,
        };
    }

    private static string L(string zh, string en)
    {
        return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh" ? zh : en;
    }
}
