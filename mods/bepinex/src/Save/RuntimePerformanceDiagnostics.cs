using System.Globalization;
using System.Diagnostics;
using System.Text;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 主线程阶段耗时的有界窗口。每次观测只更新托管数值，不写日志、不查询 Unity，
/// 五秒到期才排序并格式化；同一阶段的 mean/max/count/slow 来自真实调用，而非重复快照值。
/// </summary>
internal sealed class RuntimePerformanceDiagnostics
{
    // 只允许拥有窗口的主线程绑定。后台业务/HTTP 即使调用同一静态服务，也不会把耗时
    // 写入 Unity 帧窗口；所有权标记确保旧 Controller 销毁时不能清掉新实例的记录器。
    [ThreadStatic] private static object? _stageOwner;
    [ThreadStatic] private static Action<string, double>? _stageRecorder;
    [ThreadStatic] private static Action<string, JitMeasurement>? _jitRecorder;
    // 只在活动经营尚有首事件待观测时启用。服务侧复用已采样的 wall/JIT，
    // 额外保存同一同步范围的线程分配差值；后台线程没有这些委托。
    [ThreadStatic] private static Action<string, double, JitMeasurement, long>? _frameRecorder;
    [ThreadStatic] private static Action<long, long, bool, string>? _cookRecorder;

    internal static void SetFrameRecorders(object owner,
        Action<string, double, JitMeasurement, long>? frame, Action<long, long, bool, string>? cook)
    {
        if (!ReferenceEquals(owner, _stageOwner)) return;
        _frameRecorder = frame;
        _cookRecorder = cook;
    }

    internal static void ObserveRegisteredCook(long generation, long lifecycle, bool normal, string trace)
    {
        try { _cookRecorder?.Invoke(generation, lifecycle, normal, trace); }
        catch { /* 已登记的锅次绝不能因诊断异常改变成功回执。 */ }
    }

    internal static void BindStageRecorder(object owner, Action<string, double> recorder,
        Action<string, JitMeasurement>? jitRecorder = null)
    {
        _stageOwner = owner;
        _frameRecorder = null;
        _cookRecorder = null;
        _stageRecorder = recorder;
        _jitRecorder = jitRecorder;
    }

    internal static void ClearStageRecorder(object owner)
    {
        if (!ReferenceEquals(_stageOwner, owner)) return;
        _stageOwner = null;
        _stageRecorder = null;
        _jitRecorder = null;
        _frameRecorder = null;
        _cookRecorder = null;
    }

    /// <summary>
    /// 同步服务内部使用的零闭包作用域。调用方必须传固定字面量键，不跨 await/线程；
    /// 未绑定（包括日志关闭）直接返回空结构，不读取时钟、不分配对象或格式化字符串。
    /// </summary>
    internal static StageScope MeasureStage(string key) => _stageRecorder is { } recorder
        ? new StageScope(_stageOwner, recorder, key) : default;

    /// <summary>
    /// 首单窗口专用子阶段。三类首事件已采齐或当前不在采样回调时直接返回空作用域；
    /// 其他五秒汇总仍可独立工作，稳定经营不会为这些新增子项读取 JIT、时间或分配计数。
    /// </summary>
    internal static StageScope MeasureFrameDetail(string key) =>
        _frameRecorder == null ? default : MeasureStage(key);

    internal readonly struct StageScope : IDisposable
    {
        private readonly object? _owner;
        private readonly Action<string, double>? _recorder;
        private readonly string? _key;
        private readonly StageStamp _started;
        private readonly Action<string, JitMeasurement>? _recordJit;
        private readonly Action<string, double, JitMeasurement, long>? _recordFrame;
        internal StageScope(object? owner, Action<string, double> recorder, string key)
        {
            _owner = owner; _recorder = recorder; _key = key; _recordJit = _jitRecorder;
            _recordFrame = _frameRecorder;
            _started = StageStamp.Start(collectJit: _recordJit != null, collectAllocations: _recordFrame != null);
        }
        public void Dispose()
        {
            // 关闭、替换或错误地跨线程释放时丢弃旧作用域；诊断 sink 抛错不能替换游戏异常，
            // 也不能让原已成功的游戏动作被误报失败或再次执行。
            if (_recorder == null || !ReferenceEquals(_stageOwner, _owner)
                || !ReferenceEquals(_stageRecorder, _recorder)
                || !ReferenceEquals(_jitRecorder, _recordJit)) return;
            try
            {
                var jit = _recordJit == null ? default : _started.ReadJitDelta();
                // 先结束编译采样再读墙钟，让结束采样自身的首次成本包含于外层耗时。
                var elapsed = _started.ElapsedMilliseconds;
                if (_recordFrame != null && ReferenceEquals(_recordFrame, _frameRecorder))
                    _recordFrame(_key!, elapsed, jit, _started.AllocatedBytes);
                _recorder(_key!, elapsed);
                _recordJit?.Invoke(_key!, jit);
            }
            catch { /* 性能记录永远不进入游戏控制流。 */ }
        }
    }

    /// <summary>
    /// 同步调用入口的零分配时间戳。由调用者在进入目标方法前采样，包含目标方法首次编译，
    /// 不把方法体内部scope之外的空白直接猜成JIT。只读CoreCLR当前线程计数，不查询Unity。
    /// </summary>
    internal readonly struct StageStamp
    {
        internal long Timestamp { get; }
        private readonly int _thread;
        private readonly long _jitTicks;
        private readonly long _methods;
        private readonly long _ilBytes;
        private readonly bool _jitAvailable;
        private readonly long _allocatedAtStart;
        internal long AllocatedBytes => _allocatedAtStart < 0 ? -1 : GC.GetAllocatedBytesForCurrentThread() - _allocatedAtStart;

        private StageStamp(long timestamp, int thread, long jitTicks, long methods, long ilBytes, bool available, long allocated)
        { Timestamp = timestamp; _thread = thread; _jitTicks = jitTicks; _methods = methods; _ilBytes = ilBytes; _jitAvailable = available; _allocatedAtStart = allocated; }

        internal static StageStamp Start(bool collectJit = true, bool collectAllocations = false)
        {
            var timestamp = Stopwatch.GetTimestamp();
            var allocated = collectAllocations ? GC.GetAllocatedBytesForCurrentThread() : -1;
            if (collectJit)
            {
                try
                {
                    return new StageStamp(timestamp, Environment.CurrentManagedThreadId,
                        System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks,
                        System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true),
                        System.Runtime.JitInfo.GetCompiledILBytes(currentThread: true), true, allocated);
                }
                catch { /* 诊断能力不可用不影响被测动作，也不能把未观测写成已确认零编译。 */ }
            }
            return new StageStamp(timestamp, 0, 0, 0, 0, false, allocated);
        }

        internal double ElapsedMilliseconds => Timestamp == 0 ? 0
            : (Stopwatch.GetTimestamp() - Timestamp) * 1000d / Stopwatch.Frequency;

        internal JitMeasurement ReadJitDelta()
        {
            if (!_jitAvailable || Environment.CurrentManagedThreadId != _thread) return default;
            try
            {
                var ticks = System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks - _jitTicks;
                var methods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true) - _methods;
                var bytes = System.Runtime.JitInfo.GetCompiledILBytes(currentThread: true) - _ilBytes;
                if (ticks < 0 || methods < 0 || bytes < 0) return default;
                return new JitMeasurement(true, ticks / (double)TimeSpan.TicksPerMillisecond, methods, bytes);
            }
            catch { return default; }
        }
    }

    /// <summary>
    /// 当前线程在同步范围内的CLR编译增量；不含工作线程的编译，也不代表原生耗时或GC暂停。
    /// 父子scope有重叠，编译增量与墙钟一样不得跨嵌套范围相加。
    /// </summary>
    internal readonly record struct JitMeasurement(bool Available, double Milliseconds, long Methods, long IlBytes);

    public const double WindowSeconds = 5;
    public const double SlowThresholdMs = 8;
    public const double FrameGapSlowThresholdMs = 50;
    // UI资源创建和自动化动作已继续细分；保留固定192键上限，并显式报告溢出调用，
    // 避免以后增加静态scope时悄悄丢掉后半段，也不允许动态订单键无限增长。
    private const int MaximumMetrics = 192;
    private readonly Dictionary<string, Metric> _metrics = new(StringComparer.Ordinal);
    private long _overflowObservations;
    private double _startedAt = double.NaN;

    public void Reset(double now)
    {
        _metrics.Clear();
        _overflowObservations = 0;
        _startedAt = now;
    }

    public void Record(string key, double milliseconds)
    {
        if (string.IsNullOrEmpty(key) || !double.IsFinite(milliseconds) || milliseconds < 0) return;
        if (!_metrics.TryGetValue(key, out var metric))
        {
            if (_metrics.Count >= MaximumMetrics) { _overflowObservations++; return; }
            metric = new Metric();
            _metrics.Add(key, metric);
        }
        metric.Count++;
        metric.LastMs = milliseconds;
        metric.TotalMs += milliseconds;
        if (metric.Count == 1 || milliseconds > metric.MaximumMs)
        {
            metric.MaximumWallSequence = metric.Count;
            metric.JitAtMaximumWallAvailable = false;
            metric.JitAtMaximumWallMs = 0;
        }
        metric.MaximumMs = Math.Max(metric.MaximumMs, milliseconds);
        // 正常 60Hz Update 间隔约 16.7ms，不能用阶段 8ms 阈值把所有帧都误报为慢帧。
        var threshold = key == "frame.updateGap" ? FrameGapSlowThresholdMs : SlowThresholdMs;
        if (milliseconds >= threshold) metric.SlowCount++;
    }

    /// <summary>附着到已有阶段而非新增动态键；只有已记录的同次墙钟范围才接收编译观测。</summary>
    internal void RecordJit(string key, JitMeasurement measurement)
    {
        if (!_metrics.TryGetValue(key, out var metric)) return;
        if (!measurement.Available || !double.IsFinite(measurement.Milliseconds)
            || measurement.Milliseconds < 0 || measurement.Methods < 0 || measurement.IlBytes < 0)
        { metric.JitUnavailable++; return; }
        metric.JitSamples++;
        metric.JitTotalMs += measurement.Milliseconds;
        if (metric.JitSamples == 1 || measurement.Milliseconds > metric.JitMaximumMs)
            metric.WallAtMaximumJitMs = metric.LastMs;
        metric.JitMaximumMs = Math.Max(metric.JitMaximumMs, measurement.Milliseconds);
        metric.JitMethods += measurement.Methods;
        metric.JitIlBytes += measurement.IlBytes;
        // 墙钟与JIT的最大值可能来自不同调用；保留同次配对，不能拿两个独立max作减法。
        if (metric.Count == metric.MaximumWallSequence)
        {
            metric.JitAtMaximumWallAvailable = true;
            metric.JitAtMaximumWallMs = measurement.Milliseconds;
        }
    }

    public bool TryDrain(double now, out string report)
    {
        report = "";
        if (!double.IsFinite(now)) return false;
        if (!double.IsFinite(_startedAt) || now < _startedAt)
        {
            Reset(now);
            return false;
        }
        if (now - _startedAt < WindowSeconds) return false;
        var seconds = now - _startedAt;
        _startedAt = now;
        if (_metrics.Count == 0) return false;
        var builder = new StringBuilder();
        builder.Append("marker: MSC-PERF-WINDOW v2\nwindowSeconds: ").Append(Number(seconds))
            .Append("\nslowThresholdMs: ").Append(Number(SlowThresholdMs))
            .Append("\nframeGapSlowThresholdMs: ").Append(Number(FrameGapSlowThresholdMs))
            .Append("\njitScope: current-thread synchronous ranges; nested ranges overlap; not native time or FPS")
            .Append("\nmetricCapacity: ").Append(MaximumMetrics).Append("; overflowObservations=").Append(_overflowObservations);
        foreach (var item in _metrics.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            var metric = item.Value;
            builder.Append("\nstage: ").Append(item.Key)
                .Append("; count=").Append(metric.Count)
                .Append("; meanMs=").Append(Number(metric.TotalMs / metric.Count))
                .Append("; maxMs=").Append(Number(metric.MaximumMs))
                .Append("; slow=").Append(metric.SlowCount)
                .Append("; jitSamples=").Append(metric.JitSamples)
                .Append("; jitUnavailable=").Append(metric.JitUnavailable)
                .Append("; jitTotalMs=").Append(Number(metric.JitTotalMs))
                .Append("; jitMaxMs=").Append(Number(metric.JitMaximumMs))
                .Append("; jitMethods=").Append(metric.JitMethods)
                .Append("; jitIlBytes=").Append(metric.JitIlBytes)
                .Append("; jitAtMaxWallAvailable=").Append(metric.JitAtMaximumWallAvailable)
                .Append("; jitAtMaxWallMs=").Append(Number(metric.JitAtMaximumWallMs))
                .Append("; wallAtMaxJitMs=").Append(Number(metric.WallAtMaximumJitMs));
        }
        _metrics.Clear();
        _overflowObservations = 0;
        report = builder.ToString();
        return true;
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private sealed class Metric
    {
        public long Count;
        public double TotalMs;
        public double MaximumMs;
        public long SlowCount;
        public long JitSamples;
        public long JitUnavailable;
        public double JitTotalMs;
        public double JitMaximumMs;
        public long JitMethods;
        public long JitIlBytes;
        public double LastMs;
        public long MaximumWallSequence;
        public bool JitAtMaximumWallAvailable;
        public double JitAtMaximumWallMs;
        public double WallAtMaximumJitMs;
    }
}

/// <summary>
/// 相邻主线程 Update 入口的墙钟间隔，只接受时戳、场景及托管代次。它能标记 Mod 外部的
/// 调度/游戏工作造成的间隔，但不是 GPU 计时或帧率归因；暂停、换场及经营代次变化后首帧不计。
/// </summary>
internal sealed class RuntimeUpdateGapSampler
{
    private long? _previousTimestamp;
    private string _scene = "";
    private long _generation;

    public void Reset() => _previousTimestamp = null;

    public bool Observe(long timestamp, long frequency, string scene, long generation, bool running, out double milliseconds)
    {
        milliseconds = 0;
        if (!running || frequency <= 0 || timestamp < 0)
        {
            Reset();
            return false;
        }
        var previous = _previousTimestamp;
        var sameContext = string.Equals(_scene, scene, StringComparison.Ordinal) && _generation == generation;
        _previousTimestamp = timestamp;
        _scene = scene;
        _generation = generation;
        if (!previous.HasValue || !sameContext || timestamp < previous.Value) return false;
        milliseconds = (timestamp - previous.Value) * 1000d / frequency;
        return true;
    }
}

/// <summary>
/// 快照诊断限频器：首条、场景/可读性/错误变化立即记录，其余发布和未变化跳过按五秒聚合。
/// 输入状态仅含安全诊断事实，不能放订单签名、脉冲值或累计计数，否则会重新退化为逐帧写盘。
/// </summary>
internal sealed class RuntimeSnapshotDiagnosticGate
{
    private string? _lastHealthState;
    private double _lastWrite = double.NaN;
    private long _publish;
    private long _forced;
    private long _unchanged;

    public void Reset()
    {
        _lastHealthState = null;
        _lastWrite = double.NaN;
        _publish = _forced = _unchanged = 0;
    }

    public bool ShouldWrite(double now, string healthState, string outcome, out string summary)
    {
        if (outcome == "skip-unchanged") _unchanged++;
        else if (outcome == "publish-forced") _forced++;
        else _publish++;
        summary = "";
        if (string.Equals(healthState, _lastHealthState, StringComparison.Ordinal)
            && double.IsFinite(now) && double.IsFinite(_lastWrite) && now >= _lastWrite
            && now - _lastWrite < RuntimePerformanceDiagnostics.WindowSeconds) return false;
        summary = $"windowOutcomes: publish={_publish}; forced={_forced}; unchanged={_unchanged}";
        _lastHealthState = healthState;
        _lastWrite = now;
        _publish = _forced = _unchanged = 0;
        return true;
    }
}
