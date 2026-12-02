// 只替代时间、原生观察和最终读取边界；真实事件调度/校准期限/投影复用直接链接生产partial。
// DTO替身仅统计复制次数，不能用此专项证明完整协议字段或真实Unity读取已通过。
namespace UnityEngine { internal static class Time { internal static float realtimeSinceStartup; } }
namespace MystiaStewardCompanion.Core
{
    internal sealed class DataRepository { }
    internal sealed record NightCookingRules(string Signature)
    {
        internal static readonly NightCookingRules Inactive = new("inactive");
    }
    internal sealed class RecommendationState
    {
        internal int Value;
        internal bool PlacedCookerSnapshotComplete = true;
        internal NightCookingRules NightCookingRules = NightCookingRules.Inactive;
    }
}
namespace MystiaStewardCompanion.LocalApi
{
    internal sealed class RecommendationStateSnapshot
    {
        internal static int Copies;
        internal int Value;
        internal bool Ready;
        internal static RecommendationStateSnapshot From(Core.RecommendationState state, bool ready)
        { Copies++; return new() { Value = state.Value, Ready = ready }; }
    }
}
namespace MystiaStewardCompanion.Save
{
    internal readonly record struct Lifecycle(long Generation, bool IsActive);
    internal static class RuntimeNightBusinessLifecycle
    {
        internal static Lifecycle Snapshot = new(1, true);
        internal static long Generation => Snapshot.Generation;
    }
    internal static class RuntimeInventoryChangeObserver
    {
        internal static readonly RuntimeInventoryChangeJournal Journal = new();
        internal static string Status => "test boundary";
        internal static void ResetForSession(long generation) => Journal.ResetForSession(generation, Environment.CurrentManagedThreadId);
        internal static void EnsureAttached() => Journal.SetHooksReady(true);
        internal static RuntimeInventoryChangeSnapshot Capture(long generation) => Journal.Capture(generation, Environment.CurrentManagedThreadId);
        internal static void RequireFullRefresh(string reason) => Journal.RequireFullRefresh(reason);
        internal static bool Acknowledge(RuntimeInventoryChangeSnapshot ticket) => Journal.TryAcknowledge(ticket, true, Environment.CurrentManagedThreadId);
        internal static void Change()
        {
            var token = Journal.Begin(RuntimeInventoryDomain.Ingredient, 7, Environment.CurrentManagedThreadId);
            Journal.Complete(token, true, false, Environment.CurrentManagedThreadId);
        }
    }
    internal static class RuntimeCookingGenerationTracker { internal static long ChangeVersion; }
    internal static class RuntimeNightCookingRuleReader
    {
        internal static Core.NightCookingRules Current = new("ready");
        internal static Core.NightCookingRules Read() => Current;
    }
    internal static class RuntimeRecommendationStateFacts
    {
        internal static Core.RecommendationState Clone(Core.RecommendationState source) => new()
        { Value = source.Value, PlacedCookerSnapshotComplete = source.PlacedCookerSnapshotComplete, NightCookingRules = source.NightCookingRules };
    }
    internal static class RuntimePerformanceDiagnostics
    {
        internal readonly struct Scope : IDisposable { public void Dispose() { } }
        internal static Scope MeasureStage(string _) => default;
    }
}
namespace MystiaStewardCompanion.Ui
{
    using Core;
    using LocalApi;
    using Save;
    using UnityEngine;

    internal sealed class Entry<T> { internal T Value; internal Entry(T value) => Value = value; }
    internal sealed class Config
    {
        internal readonly Entry<bool> AutoRefreshRuntime = new(true);
        internal readonly Entry<float> AutoRefreshSeconds = new(3);
    }
    internal sealed class CommittedRefresh { internal bool IsPending; }
    internal sealed partial class StewardOverlayController
    {
        private const float SpecialOrderRefreshDebounceSeconds = .2f;
        private const float NormalBusinessSnapshotCacheSeconds = 1f;
        private const float StableBusinessContextRescanSeconds = 5f;
        private readonly Config _config = new();
        private readonly DataRepository _repository = new();
        private readonly CommittedRefresh _committedActionRefresh = new();
        private bool _runtimeLoaded = true;
        private long _runtimeUpdateSequence;
        private DateTime _lastRuntimeReadUtc = DateTime.UtcNow;
        private RecommendationState? _state;
        private string _runtimeStateSignature = "initial";
        internal int Attempts, FullReads, BaseDomainReads, CookerReads;
        internal bool Succeed = true, Gated;
        internal Action? DuringRead;
        internal bool Fresh => _lastRuntimeReadUtc != DateTime.MinValue;
        internal bool Pending => AreInventoryFactsPending();
        internal void AutoRefresh(bool enabled) => _config.AutoRefreshRuntime.Value = enabled;
        internal void Tick(float now, long frame) { Time.realtimeSinceStartup = now; _runtimeUpdateSequence = frame; ProcessRuntimeFactEvents(); }
        internal bool Due(bool manual = false, bool requested = false) => IsInventoryReconciliationDue(manual, requested);
        internal bool OrderDue(bool normal) => IsOrderFactReconciliationDue(normal);
        internal void OrderRead(bool normal, bool full, bool complete) => CompleteOrderFactReconciliation(normal, full, complete);
        internal bool TicketCurrent(RuntimeInventoryChangeSnapshot ticket) => IsInventoryTicketCurrent(ticket);
        internal void Reset() => ResetEventFactCaches();
        internal string Diagnostics() => GetInventoryFactDiagnostics();
        internal void SetState(RecommendationState state, string signature) { _state = state; _runtimeStateSignature = signature; }
        internal void ReadComplete() => TryRefreshRuntimeState(false, true);
        internal void CommittedPending(bool value) => _committedActionRefresh.IsPending = value;
        internal RecommendationStateSnapshot? Project(RecommendationState? state, bool ready) => ProjectRecommendationState(state, ready);
        private bool ShouldGateNightBusinessRuntime() => Gated;
        private bool TryRefreshRuntimeState(bool manual, bool reconcileInventory, bool changedFactsOnly = false)
        {
            EnsureEventFactGeneration(RuntimeNightBusinessLifecycle.Generation);
            _lastRuntimeReadUtc = DateTime.MinValue;
            _runtimeFactRefreshFrame = _runtimeUpdateSequence; Attempts++;
            var changedOnly = changedFactsOnly && !manual && CanReadChangedRuntimeFacts();
            if (!changedOnly) InvalidateRuntimeFactBaseline();
            var cookerVersion = RuntimeCookingGenerationTracker.ChangeVersion;
            var cookers = !changedOnly || _cookerFactsPending || cookerVersion != _lastCookerFactVersion;
            var ticket = RuntimeInventoryChangeObserver.Capture(RuntimeNightBusinessLifecycle.Generation);
            DuringRead?.Invoke();
            if (!Succeed) return false;
            if (!IsInventoryTicketCurrent(ticket) || !RuntimeInventoryChangeObserver.Acknowledge(ticket)) return false;
            var full = Due(manual, reconcileInventory);
            if (full) FullReads++;
            CompleteInventoryReconciliation(full);
            if (!changedOnly) BaseDomainReads++;
            if (cookers) CookerReads++;
            RememberRuntimeFacts(new RecommendationState { NightCookingRules = SampleNightRules() }, completeRuntimeRead: !changedOnly);
            CompleteCookerFactRead(cookerVersion, cookers, complete: true);
            _lastRuntimeReadUtc = DateTime.UtcNow;
            return true;
        }
    }
}
