using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save;
using UnityEngine;

namespace MystiaStewardCompanion.Ui;

internal sealed partial class StewardOverlayController
{
    private const string InventoryFactsPendingReason = "inventory-facts-pending";
    private readonly RuntimeInventoryFactMirror _inventoryFacts = new();
    private long _eventFactsGeneration = long.MinValue;
    private long _lastCookerFactVersion = long.MinValue;
    private long _runtimeFactRefreshFrame = -1;
    private float _nextEventFactRefreshAt;
    private float _nextInventoryReconcileAt;
    private float _nextRareFactsReconcileAt;
    private float _nextNormalFactsReconcileAt;
    // 仅保留未应用用户覆盖的原始托管事实，窄更新不能把上次配置生成的可用集合当成游戏库存。
    private RecommendationState? _runtimeFactBaseline;
    private DataRepository? _runtimeFactRepository;
    private long _runtimeFactBaselineGeneration = long.MinValue;
    private float _nextCompleteRuntimeFactsAt;
    // 纯时间推进不进入签名。每半秒只比较一组托管规则，同帧发布复用本次采样。
    private float _nextNightRuleCheckAt;
    private long _nightRuleReadFrame = -1;
    private NightCookingRules _observedNightRules = NightCookingRules.Inactive;
    private long _completeRuntimeFactReads, _changedRuntimeFactReads;
    private bool _cookerFactsPending;
    private RecommendationState? _projectedStateSource;
    private string _projectedStateSignature = "";
    private bool _projectedInventoryReady;
    private RecommendationStateSnapshot? _projectedState;

    /// <summary>
    /// 只按纯版本合并通知。事件捕获不执行全量读取；在已有主线程边界按需要刷新，
    /// 读取失败最多每秒重试。正常周期仍执行完整校准，以覆盖未通知的原生/第三方路径。
    /// </summary>
    private void ProcessRuntimeFactEvents()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        EnsureEventFactGeneration(lifecycle.Generation);
        if (!lifecycle.IsActive || _config == null || ShouldGateNightBusinessRuntime()) return;
        // 已提交动作的专用重采有自己的失败退避。事件只保留脏集，不在下一帧绕过它重复全读。
        if (_committedActionRefresh.IsPending) return;
        RuntimeInventoryChangeObserver.EnsureAttached();
        var inventory = RuntimeInventoryChangeObserver.Capture(lifecycle.Generation);
        var cookerVersion = RuntimeCookingGenerationTracker.ChangeVersion;
        if (cookerVersion != _lastCookerFactVersion)
        {
            _cookerFactsPending = true;
        }
        if (_config.AutoRefreshRuntime.Value && Time.realtimeSinceStartup >= _nextNightRuleCheckAt)
            SampleNightRules();
        var rulesChanged = _runtimeFactBaseline?.NightCookingRules.Signature != _observedNightRules.Signature;
        if (!inventory.Pending && !_cookerFactsPending && !rulesChanged && !IsCompleteRuntimeFactsDue()) return;
        if (inventory.Pending) _lastRuntimeReadUtc = DateTime.MinValue;
        // 关闭普通自动刷新时保留显式刷新/提交后事实读取；不会偷偷恢复陈旧库存的执行资格。
        if (!_config.AutoRefreshRuntime.Value || inventory.InFlight || !_runtimeLoaded
            || _runtimeFactRefreshFrame == _runtimeUpdateSequence || Time.realtimeSinceStartup < _nextEventFactRefreshAt) return;
        _nextEventFactRefreshAt = Time.realtimeSinceStartup + 1f;
        using var timing = RuntimePerformanceDiagnostics.MeasureStage("capture.changed.runtime");
        if (TryRefreshRuntimeState(manual: false, reconcileInventory: false, changedFactsOnly: true))
        {
            // 同一帧多个事件只读取一次；后来的版本保留到下一次读取，不延后已排队事件的截止时间。
            // 厨具确认统一由真实读取成功路径处理，不能仅因整个provider返回就覆盖未完成/新版本。
            _nextEventFactRefreshAt = Time.realtimeSinceStartup
                + (_cookerFactsPending && _runtimeFactBaseline?.PlacedCookerSnapshotComplete != true
                    ? 1f : SpecialOrderRefreshDebounceSeconds);
        }
    }

    private void EnsureEventFactGeneration(long generation)
    {
        if (_eventFactsGeneration == generation) return;
        _eventFactsGeneration = generation;
        _inventoryFacts.Invalidate();
        RuntimeInventoryChangeObserver.ResetForSession(generation);
        _nextEventFactRefreshAt = 0f; _nextInventoryReconcileAt = 0f;
        _nextRareFactsReconcileAt = 0f; _nextNormalFactsReconcileAt = 0f;
        _lastCookerFactVersion = long.MinValue; _cookerFactsPending = true;
        _nightRuleReadFrame = -1; _nextNightRuleCheckAt = 0f; _observedNightRules = NightCookingRules.Inactive;
        InvalidateRuntimeFactBaseline();
    }

    /// <summary>本帧多个刷新入口共用同一份现场观察。真正提交动作前仍单独从游戏重读确认。</summary>
    private NightCookingRules SampleNightRules()
    {
        if (_nightRuleReadFrame != _runtimeUpdateSequence)
        {
            _observedNightRules = RuntimeNightCookingRuleReader.Read();
            _nightRuleReadFrame = _runtimeUpdateSequence;
            _nextNightRuleCheckAt = Time.realtimeSinceStartup + .5f;
        }
        return _observedNightRules;
    }

    /// <summary>
    /// 未覆盖域仍以原完整刷新周期为上限；事件成功只更新库存/厨具，不能延后配方、玩家和图鉴核对。
    /// 到期也由事件入口推进，因此普通周期恰好被同帧窄读取合并后不会漏掉下一次完整读取。
    /// </summary>
    private bool IsCompleteRuntimeFactsDue() => _runtimeFactBaseline == null
        || Time.realtimeSinceStartup >= _nextCompleteRuntimeFactsAt;

    private bool CanReadChangedRuntimeFacts() => _runtimeLoaded && !IsCompleteRuntimeFactsDue()
        && ReferenceEquals(_runtimeFactRepository, _repository)
        && _runtimeFactBaselineGeneration == RuntimeNightBusinessLifecycle.Generation;

    private void InvalidateRuntimeFactBaseline()
    {
        _runtimeFactBaseline = null; _runtimeFactRepository = null;
        _runtimeFactBaselineGeneration = long.MinValue; _nextCompleteRuntimeFactsAt = 0f;
    }

    private void RememberRuntimeFacts(RecommendationState rawState, bool completeRuntimeRead)
    {
        _runtimeFactBaseline = RuntimeRecommendationStateFacts.Clone(rawState);
        _runtimeFactRepository = _repository;
        _runtimeFactBaselineGeneration = RuntimeNightBusinessLifecycle.Generation;
        if (completeRuntimeRead && _config != null)
            _nextCompleteRuntimeFactsAt = Time.realtimeSinceStartup + Math.Max(1f, _config.AutoRefreshSeconds.Value);
        if (completeRuntimeRead) _completeRuntimeFactReads++; else _changedRuntimeFactReads++;
    }

    /// <summary>
    /// 所有真正读取厨具的入口共用确认水位，避免动作后完整读取已消费锅次、下一帧又重复刷新。
    /// 快照不完整或读取中锅次变化均保留待办；日间/准备期未读厨具不得确认。
    /// </summary>
    private void CompleteCookerFactRead(long versionBefore, bool readCookers, bool complete)
    {
        if (!readCookers) return;
        if (complete && RuntimeCookingGenerationTracker.ChangeVersion == versionBefore)
        { _lastCookerFactVersion = versionBefore; _cookerFactsPending = false; }
        else _cookerFactsPending = true;
    }

    private bool AreInventoryFactsPending()
    {
        var lifecycle = RuntimeNightBusinessLifecycle.Snapshot;
        if (!lifecycle.IsActive) return false;
        var ticket = RuntimeInventoryChangeObserver.Capture(lifecycle.Generation);
        return ticket.Pending || ticket.InFlight;
    }

    /// <summary>
    /// 仅在已有五秒诊断窗口读取纯托管计数并格式化；未知Hook和待校准状态必须可见，
    /// 防止把始终回退全读的实机运行误判为增量命中。数量读取计数只含成功提交的镜像。
    /// </summary>
    private string GetInventoryFactDiagnostics()
    {
        var ticket = RuntimeInventoryChangeObserver.Capture(RuntimeNightBusinessLifecycle.Generation);
        return $"observer={RuntimeInventoryChangeObserver.Status}; generation={ticket.SessionGeneration}; revision={ticket.Revision}; "
            + $"pending={ticket.Pending}; inFlight={ticket.InFlight}; complete={ticket.Complete}; fullRequired={ticket.FullRefreshRequired}; "
            + $"dirtyIngredients={ticket.IngredientIds.Count}; dirtyBeverages={ticket.BeverageIds.Count}; overflow={ticket.OverflowCount}; "
            + $"fullReads={_inventoryFacts.FullReads}; incrementalReads={_inventoryFacts.IncrementalReads}; "
            + $"successfulNativeReads={_inventoryFacts.NativeReads}; runtimeFullReads={_completeRuntimeFactReads}; "
            + $"runtimeChangedReads={_changedRuntimeFactReads}; cookerPending={_cookerFactsPending}; reason={ticket.Reason}";
    }

    private static bool IsInventoryTicketCurrent(RuntimeInventoryChangeSnapshot ticket)
    {
        if (RuntimeNightBusinessLifecycle.Generation != ticket.SessionGeneration) return false;
        var current = RuntimeInventoryChangeObserver.Capture(ticket.SessionGeneration);
        return current.SessionGeneration == ticket.SessionGeneration && current.ThreadId == ticket.ThreadId
            && current.Revision == ticket.Revision && !current.InFlight;
    }

    /// <summary>完整校准有独立时限，增量成功不能不断延后它；显式刷新始终要求完整读取。</summary>
    private bool IsInventoryReconciliationDue(bool manual, bool requested) => manual || requested
        || Time.realtimeSinceStartup >= _nextInventoryReconcileAt;

    private void CompleteInventoryReconciliation(bool fullRead)
    {
        if (fullRead && _config != null)
            _nextInventoryReconcileAt = Time.realtimeSinceStartup + Math.Max(1f, _config.AutoRefreshSeconds.Value);
    }

    /// <summary>
    /// 订单静态事实也必须独立对账：上下文的刷新/稳定缓存时间会被新订单事件推进，
    /// 不能拿这些时间当完整核对期限，否则连续到单可能让未通知字段永久沿用旧值。
    /// </summary>
    private bool IsOrderFactReconciliationDue(bool normal) => Time.realtimeSinceStartup >=
        (normal ? _nextNormalFactsReconcileAt : _nextRareFactsReconcileAt);

    private void CompleteOrderFactReconciliation(bool normal, bool fullRead, bool ordersReadComplete)
    {
        // 部分集合或异常不证明未变化订单已检查；只有本次完整成功才能推进对应域的期限。
        if (!fullRead || !ordersReadComplete) return;
        if (normal) _nextNormalFactsReconcileAt = Time.realtimeSinceStartup + NormalBusinessSnapshotCacheSeconds;
        else _nextRareFactsReconcileAt = Time.realtimeSinceStartup + StableBusinessContextRescanSeconds;
    }

    private void ResetEventFactCaches()
    {
        _inventoryFacts.Invalidate();
        _projectedStateSource = null; _projectedState = null; _projectedStateSignature = "";
        _nextEventFactRefreshAt = 0f; _nextInventoryReconcileAt = 0f; _cookerFactsPending = true;
        _nextRareFactsReconcileAt = 0f; _nextNormalFactsReconcileAt = 0f;
        _nightRuleReadFrame = -1; _nextNightRuleCheckAt = 0f; _observedNightRules = NightCookingRules.Inactive;
        InvalidateRuntimeFactBaseline();
        RuntimeInventoryChangeObserver.RequireFullRefresh("scene or runtime source changed");
    }

    /// <summary>
    /// 公开状态投影只在来源内容或事实可用性改变时复制集合。签名同时覆盖同引用的厨具撤回；
    /// 返回值仅供本控制器只读发布，HTTP消费者取得的是独立JSON，不向外暴露可变缓存。
    /// </summary>
    private RecommendationStateSnapshot? ProjectRecommendationState(RecommendationState? state, bool inventoryReady)
    {
        if (state == null) return null;
        var signature = ReferenceEquals(state, _state) ? _runtimeStateSignature : "fallback";
        if (!ReferenceEquals(state, _projectedStateSource) || signature != _projectedStateSignature
            || inventoryReady != _projectedInventoryReady || _projectedState == null)
        {
            _projectedStateSource = state; _projectedStateSignature = signature; _projectedInventoryReady = inventoryReady;
            _projectedState = RecommendationStateSnapshot.From(state, inventoryReady);
        }
        return _projectedState;
    }
}
