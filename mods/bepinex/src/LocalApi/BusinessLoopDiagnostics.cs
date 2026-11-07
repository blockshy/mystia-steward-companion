using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;

namespace MystiaStewardCompanion.LocalApi;

/// <summary>固定阶段枚举，禁止把订单 ID 或异常文字当成诊断键导致无界增长。</summary>
internal enum BusinessLoopStage { Capture, Payload, Recommendations, Bind, Automation, Targets, Publish, Page, Commands, Iteration }

/// <summary>引用来源变化，仅说明哪份冻结输入被替换；不猜测值语义一定变化或缓存因此失效。</summary>
[Flags]
internal enum BusinessDiagnosticInputChanges { None = 0, First = 1, Snapshot = 2, Catalog = 4, Preferences = 8, Favorites = 16, CustomRecipes = 32 }

/// <summary>
/// 唯一后台业务循环使用的有界分配/耗时窗口。只保存64个精简订单身份及固定数值数组，
/// 不保留JSON树、候选或Unity对象，不直接写日志；到期文本由宿主交异步队列落盘。
/// 阶段作用域必须在同一同步线程内结束，不能跨 await；业务循环等待前先完成本轮记录。
/// 线程分配仅表示这段后台工作的 CLR 分配，不能将其解释为游戏帧率或 GC 停顿因果。
/// </summary>
internal sealed class BusinessLoopDiagnostics : IRecommendationDiagnosticSink
{
    private readonly Metric[] _metrics = new Metric[10];
    private bool _enabled;
    private long _windowStart;
    private long _iterations, _reused, _stale, _failed, _hits, _misses;
    private struct Metric { public long Count, Bytes, MaxBytes; public double Milliseconds, MaxMilliseconds; }
    // 固定 enum 数组汇总整个窗口；不为订单、候选或异常内容创建动态指标。
    private readonly Metric[] _recommendation = new Metric[9];
    private readonly Metric[] _currentRecommendation = new Metric[9];
    private readonly Metric[,] _calculationRecommendation = new Metric[8, 9];
    private readonly long[,] _currentCache = new long[6, 6];
    private readonly long[,,] _calculationCache = new long[8, 6, 6];
    private readonly long[,] _cache = new long[6, 6];
    private readonly long[,] _cacheBytes = new long[6, 6];
    private readonly Identity[] _seenOrders = new Identity[64];
    private readonly Arrival[] _arrivals = new Arrival[16];
    private readonly Calculation[] _calculations = new Calculation[8];
    private int _seenNext, _arrivalCount, _calculationCount;
    private long _sequence, _currentSequence, _currentVersion, _currentGeneration;
    private long _calculationStarted, _newOrders, _arrivalDropped, _calculationEligible, _identityEvictions;
    private long _orderInspectionOmitted;
    private long _disabledIterations;
    private double _calculationMs;
    private string _currentPhase = "";
    private string _currentCapturedUtc = "";
    private BusinessDiagnosticInputChanges _inputChanges;
    private bool _collectCurrentRecommendation;
    private readonly record struct Identity(long Generation, long Lifecycle, string? Trace);
    private readonly record struct Arrival(long Timestamp, long Calculation, long Version, long Generation,
        long Lifecycle, string Trace, bool Rare, long Desk, long Guest, string FirstSeenUtc);
    private readonly record struct Calculation(long Timestamp, long Sequence, long Version, long Generation,
        string CapturedUtc, string Phase, BusinessDiagnosticInputChanges InputChanges, double Milliseconds,
        long NewOrders, bool Reused, bool Stale, bool Failed);
    internal bool Enabled => _enabled;

    internal void Configure(bool enabled)
    {
        if (_enabled == enabled) return;
        if (!enabled) _disabledIterations += _iterations;
        _enabled = enabled;
        Reset(Stopwatch.GetTimestamp());
        Array.Clear(_seenOrders, 0, _seenOrders.Length); _seenNext = 0;
    }

    /// <summary>
    /// 唯一后台循环在计算入口读取现有冻结快照，最多检查32个订单、保留64个身份及16条到单。
    /// 这里的出现时间是“后台首次观察”，不伪装成原生出生；原生日志/firstSeenAtUtc另行关联。
    /// 输入身份采用代次+生命周期+trace，不按姓名合并，也不保存快照树或任何Unity对象。
    /// </summary>
    internal void BeginCalculation(long version, JsonObject snapshot, BusinessDiagnosticInputChanges changes = BusinessDiagnosticInputChanges.None)
    {
        if (!_enabled) return;
        _currentSequence = ++_sequence; _currentVersion = version;
        _collectCurrentRecommendation = true;
        _inputChanges = changes;
        _currentGeneration = Integer(snapshot["nightBusinessGeneration"]);
        _currentCapturedUtc = Text(snapshot["capturedAtUtc"], 40);
        var special = snapshot["specialBusiness"] as JsonObject;
        _currentPhase = Text(special?["phase"], 24);
        if (_currentPhase.Length == 0)
            _currentPhase = Text(snapshot["activeSceneName"], 24) == "Work"
                && Text(snapshot["nightBusinessLifecyclePhase"], 24) == "Active" ? "Ordinary" : "NotActive";
        _newOrders = 0; _calculationMs = 0;
        Array.Clear(_currentRecommendation, 0, _currentRecommendation.Length);
        Array.Clear(_currentCache, 0, _currentCache.Length);
        _calculationStarted = Stopwatch.GetTimestamp();
        var checkedOrders = 0;
        Observe((snapshot["normalBusiness"] as JsonObject)?["orders"] as JsonArray, false);
        Observe((snapshot["nightBusiness"] as JsonObject)?["orders"] as JsonArray, true);
        void Observe(JsonArray? orders, bool rare)
        {
            if (orders == null) return;
            _orderInspectionOmitted += Math.Max(0, orders.Count - Math.Max(0, 32 - checkedOrders));
            for (var row = 0; row < orders.Count && checkedOrders < 32; row++)
            {
                checkedOrders++;
                var value = orders[row];
                if (value is not JsonObject order) continue;
                var trace = Text(order["traceId"], 24); var lifecycle = Integer(order["orderLifecycleSequence"]);
                if (trace.Length == 0 || lifecycle <= 0) continue;
                var identity = new Identity(_currentGeneration, lifecycle, trace);
                var found = false;
                for (var index = 0; index < _seenOrders.Length; index++)
                    if (_seenOrders[index] == identity) { found = true; break; }
                if (found) continue;
                if (_seenOrders[_seenNext].Trace != null) _identityEvictions++;
                _seenOrders[_seenNext] = identity; _seenNext = (_seenNext + 1) % _seenOrders.Length;
                _newOrders++;
                if (_arrivalCount == _arrivals.Length) { _arrivalDropped++; continue; }
                _arrivals[_arrivalCount++] = new Arrival(_calculationStarted, _currentSequence, version,
                    _currentGeneration, lifecycle, trace, rare, Integer(order["deskCode"]), Integer(order["guestId"]),
                    Text(order["firstSeenAtUtc"], 40));
            }
        }
    }

    internal void EndCalculation()
    {
        if (_enabled && _currentSequence != 0)
            _calculationMs = (Stopwatch.GetTimestamp() - _calculationStarted) * 1000d / Stopwatch.Frequency;
        // 后续页面求值会重新绑定同一窗口接收器，但不能混入刚结束的订单计算样本。
        _collectCurrentRecommendation = false;
    }

    public void Record(RecommendationDiagnosticStage stage, double milliseconds, long allocatedBytes)
    {
        if (!_enabled || (uint)stage >= _recommendation.Length || !double.IsFinite(milliseconds)
            || milliseconds < 0 || allocatedBytes < 0) return;
        ref var metric = ref _recommendation[(int)stage];
        metric.Count++; metric.Bytes += allocatedBytes; metric.MaxBytes = Math.Max(metric.MaxBytes, allocatedBytes);
        metric.Milliseconds += milliseconds; metric.MaxMilliseconds = Math.Max(metric.MaxMilliseconds, milliseconds);
        if (_collectCurrentRecommendation && _currentSequence != 0)
        {
            ref var current = ref _currentRecommendation[(int)stage];
            current.Count++; current.Bytes += allocatedBytes; current.MaxBytes = Math.Max(current.MaxBytes, allocatedBytes);
            current.Milliseconds += milliseconds; current.MaxMilliseconds = Math.Max(current.MaxMilliseconds, milliseconds);
        }
    }

    public void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes)
    {
        if (!_enabled || (uint)kind >= 6 || (uint)outcome >= 6) return;
        _cache[(int)kind, (int)outcome]++;
        _cacheBytes[(int)kind, (int)outcome] += Math.Max(0, bytes);
        if (_collectCurrentRecommendation && _currentSequence != 0) _currentCache[(int)kind, (int)outcome]++;
    }

    internal Scope Measure(BusinessLoopStage stage) => _enabled ? new Scope(this, stage) : default;

    internal readonly struct Scope : IDisposable
    {
        private readonly BusinessLoopDiagnostics? _owner;
        private readonly BusinessLoopStage _stage;
        private readonly long _started, _allocated;
        internal Scope(BusinessLoopDiagnostics owner, BusinessLoopStage stage)
        { _owner = owner; _stage = stage; _started = Stopwatch.GetTimestamp(); _allocated = GC.GetAllocatedBytesForCurrentThread(); }
        public void Dispose()
        {
            if (_owner == null) return;
            _owner.Record(_stage, (Stopwatch.GetTimestamp() - _started) * 1000d / Stopwatch.Frequency,
                GC.GetAllocatedBytesForCurrentThread() - _allocated);
        }
    }

    // 数值入口也供纯托管测试注入确定计数，不使用实际睡眠或触发强制 GC。
    internal void Record(BusinessLoopStage stage, double milliseconds, long bytes)
    {
        if (!_enabled || !double.IsFinite(milliseconds) || milliseconds < 0 || bytes < 0) return;
        ref var metric = ref _metrics[(int)stage];
        metric.Count++; metric.Bytes += bytes; metric.MaxBytes = Math.Max(metric.MaxBytes, bytes);
        metric.Milliseconds += milliseconds; metric.MaxMilliseconds = Math.Max(metric.MaxMilliseconds, milliseconds);
    }

    internal void Complete(bool reused, bool stale, bool failed, long hits, long misses)
    {
        if (!_enabled) return;
        _iterations++; if (reused) _reused++; if (stale) _stale++; if (failed) _failed++;
        _hits += Math.Max(0, hits); _misses += Math.Max(0, misses);
        // 首次观察到订单或计算超过20ms才留代表样本；按慢优先保留8条并报告省略数。
        if (_currentSequence != 0 && (_newOrders > 0 || _calculationMs >= 20 || failed))
        {
            _calculationEligible++;
            var sample = new Calculation(_calculationStarted, _currentSequence, _currentVersion, _currentGeneration,
                _currentCapturedUtc, _currentPhase, _inputChanges, _calculationMs, _newOrders, reused, stale, failed);
            var index = 0;
            while (index < _calculationCount && _calculations[index].Milliseconds >= sample.Milliseconds) index++;
            if (index < _calculations.Length)
            {
                for (var move = Math.Min(_calculationCount, _calculations.Length - 1); move > index; move--)
                {
                    _calculations[move] = _calculations[move - 1];
                    for (var stage = 0; stage < 9; stage++) _calculationRecommendation[move, stage] = _calculationRecommendation[move - 1, stage];
                    for (var kind = 0; kind < 6; kind++) for (var outcome = 0; outcome < 6; outcome++)
                        _calculationCache[move, kind, outcome] = _calculationCache[move - 1, kind, outcome];
                }
                _calculations[index] = sample;
                for (var stage = 0; stage < 9; stage++) _calculationRecommendation[index, stage] = _currentRecommendation[stage];
                for (var kind = 0; kind < 6; kind++) for (var outcome = 0; outcome < 6; outcome++)
                    _calculationCache[index, kind, outcome] = _currentCache[kind, outcome];
                if (_calculationCount < _calculations.Length) _calculationCount++;
            }
        }
        _currentSequence = 0;
    }

    internal bool TryDrain(long timestamp, long frequency, out string report, bool force = false)
    {
        report = "";
        if (!_enabled || frequency <= 0) return false;
        if (timestamp < _windowStart) { Reset(timestamp); return false; }
        var seconds = (timestamp - _windowStart) / (double)frequency;
        if ((!force && seconds < 5) || _iterations == 0) return false;
        var text = new StringBuilder("marker: MSC-BUSINESS-WINDOW v1\nwindowSeconds: ");
        text.Append(Number(seconds)).Append("\niterations: ").Append(_iterations)
            .Append("\norderResultReused: ").Append(_reused).Append("\nstale: ").Append(_stale)
            .Append("\nfailed: ").Append(_failed).Append("\ncandidateCacheHits: ").Append(_hits)
            .Append("\ncandidateCacheMisses: ").Append(_misses);
        for (var index = 0; index < _metrics.Length; index++)
        {
            var metric = _metrics[index]; if (metric.Count == 0) continue;
            text.Append("\nstage: ").Append((BusinessLoopStage)index).Append("; count=").Append(metric.Count)
                .Append("; meanMs=").Append(Number(metric.Milliseconds / metric.Count))
                .Append("; maxMs=").Append(Number(metric.MaxMilliseconds)).Append("; allocatedBytes=").Append(metric.Bytes)
                .Append("; maxAllocatedBytes=").Append(metric.MaxBytes);
        }
        for (var index = 0; index < _recommendation.Length; index++)
        {
            var metric = _recommendation[index]; if (metric.Count == 0) continue;
            text.Append("\nrecommendationStage: ").Append((RecommendationDiagnosticStage)index)
                .Append("; count=").Append(metric.Count).Append("; meanMs=").Append(Number(metric.Milliseconds / metric.Count))
                .Append("; maxMs=").Append(Number(metric.MaxMilliseconds)).Append("; allocatedBytes=").Append(metric.Bytes)
                .Append("; maxAllocatedBytes=").Append(metric.MaxBytes);
        }
        for (var kind = 0; kind < 6; kind++) for (var outcome = 0; outcome < 6; outcome++)
            if (_cache[kind, outcome] > 0)
                text.Append("\ncache: ").Append((RecommendationCacheKind)kind).Append("; event=").Append((RecommendationCacheEvent)outcome)
                    .Append("; count=").Append(_cache[kind, outcome]).Append("; bytes=").Append(_cacheBytes[kind, outcome]);
        text.Append("\narrivalSamples: ").Append(_arrivalCount).Append("; omitted=").Append(_arrivalDropped)
            .Append("; identityCapacity=64; identityEvictions=").Append(_identityEvictions)
            .Append("; orderRowsOmittedByInspectionLimit=").Append(_orderInspectionOmitted)
            .Append("\ncalculationSamples: ").Append(_calculationCount).Append("; omitted=").Append(_calculationEligible - _calculationCount)
            .Append("; thresholdMs=20; lastSequence=").Append(_sequence)
            .Append("\ndiscardedIterationsOnDisable: ").Append(_disabledIterations).Append("\nforcedFinalWindow: ").Append(force);
        for (var index = 0; index < _arrivalCount; index++)
        {
            var value = _arrivals[index];
            text.Append("\narrival: calculation=").Append(value.Calculation).Append("; ageMs=").Append(Number((timestamp - value.Timestamp) * 1000d / frequency))
                .Append("; version=").Append(value.Version).Append("; business=").Append(value.Generation)
                .Append("; trace=").Append(value.Trace).Append("; lifecycle=").Append(value.Lifecycle)
                .Append("; kind=").Append(value.Rare ? "rare" : "normal").Append("; desk=").Append(value.Desk)
                .Append("; guestId=").Append(value.Guest).Append("; firstSeenAtUtc=").Append(value.FirstSeenUtc);
        }
        for (var index = 0; index < _calculationCount; index++)
        {
            var value = _calculations[index];
            text.Append("\ncalculation: sequence=").Append(value.Sequence).Append("; ageMs=").Append(Number((timestamp - value.Timestamp) * 1000d / frequency))
                .Append("; version=").Append(value.Version).Append("; business=").Append(value.Generation)
                .Append("; snapshotCapturedAtUtc=").Append(value.CapturedUtc).Append("; phase=").Append(value.Phase)
                .Append("; replacedInputReferences=").Append(value.InputChanges)
                .Append("; elapsedMs=").Append(Number(value.Milliseconds)).Append("; newOrders=").Append(value.NewOrders)
                .Append("; reused=").Append(value.Reused).Append("; stale=").Append(value.Stale).Append("; failed=").Append(value.Failed);
            // 每个代表计算至多9阶段+36类别事件；固定二维/三维数组保存，格式化只在后台五秒窗口。
            // 这样可将某次到单和该次Key/Beam/物化/压缩关联，而非拼接同窗口其他请求的最大值。
            for (var stage = 0; stage < 9; stage++)
            {
                var metric = _calculationRecommendation[index, stage]; if (metric.Count == 0) continue;
                text.Append("\ncalculationStage: sequence=").Append(value.Sequence).Append("; stage=").Append((RecommendationDiagnosticStage)stage)
                    .Append("; count=").Append(metric.Count).Append("; totalMs=").Append(Number(metric.Milliseconds))
                    .Append("; maxMs=").Append(Number(metric.MaxMilliseconds)).Append("; allocatedBytes=").Append(metric.Bytes);
            }
            for (var kind = 0; kind < 6; kind++) for (var outcome = 0; outcome < 6; outcome++)
                if (_calculationCache[index, kind, outcome] > 0)
                    text.Append("\ncalculationCache: sequence=").Append(value.Sequence).Append("; kind=").Append((RecommendationCacheKind)kind)
                        .Append("; event=").Append((RecommendationCacheEvent)outcome).Append("; count=").Append(_calculationCache[index, kind, outcome]);
        }
        text.Append("\nscope: synchronous business-loop CLR allocations; nested stages overlap; commands may wait for Unity; not FPS or GC causation");
        report = text.ToString(); Reset(timestamp); return true;
    }

    private void Reset(long now)
    {
        Array.Clear(_metrics, 0, _metrics.Length); Array.Clear(_recommendation, 0, _recommendation.Length);
        Array.Clear(_cache, 0, _cache.Length); Array.Clear(_cacheBytes, 0, _cacheBytes.Length);
        Array.Clear(_arrivals, 0, _arrivals.Length); Array.Clear(_calculations, 0, _calculations.Length);
        Array.Clear(_calculationRecommendation, 0, _calculationRecommendation.Length);
        Array.Clear(_calculationCache, 0, _calculationCache.Length);
        _arrivalCount = _calculationCount = 0; _arrivalDropped = _calculationEligible = _identityEvictions = _orderInspectionOmitted = 0;
        _windowStart = now; _iterations = _reused = _stale = _failed = _hits = _misses = _currentSequence = 0;
        _collectCurrentRecommendation = false;
    }
    private static long Integer(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<long>(out var number) ? number : value.TryGetValue<int>(out var integer) ? integer : 0 : 0;
    private static string Text(JsonNode? node, int limit) => node is JsonValue value && value.TryGetValue<string>(out var text)
        && text != null && text.Length <= limit && text.IndexOf('\r') < 0 && text.IndexOf('\n') < 0 && text.IndexOf(';') < 0 ? text : "";
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}
