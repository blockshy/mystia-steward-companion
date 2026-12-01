using System.Globalization;
using System.Text;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 相邻 Update 入口与前一帧 Mod 工作的有界关联。调用方只在聚合日志开启时使用，
/// 传入同一 Stopwatch 时基的数值、静态阶段名及托管场景/代次，不传 Unity 对象。
/// 常态观测只更新固定计数及样本槽；小间隔和到单关联也有独立容量，
/// 不格式化、不写盘、不读取GC或系统时间，样本不等价于完整逐帧轨迹。
/// </summary>
internal sealed partial class RuntimeFrameStallDiagnostics
{
    public const int MaximumSamples = 8;
    public const double WindowSeconds = 5;
    public const double DistributionThresholdMs = 16.667;
    public const double SampleThresholdMs = 33.333;
    public const double LongGapThresholdMs = 50;

    private readonly Sample[] _samples = new Sample[MaximumSamples];
    private readonly Sample[] _moderateSamples = new Sample[4];
    private readonly Sample[] _smallGcSamples = new Sample[4];
    private int _moderateSampleCount, _smallGcSampleCount;
    private long _moderateEligible, _smallGcEligible, _observedGc, _skippedGc, _gcInfoMissing, _gcInfoRetryExhausted;
    private double _observedGcPauseMs;
    private string _gcCapability = "not-probed";
    private long _discardedWindows, _discardedIntervals;
    private int _sampleCount;
    private long _intervalCount;
    private long _count16;
    private long _count33;
    private long _count50;
    private long _incompleteUpdateCount;
    private bool _hasWindow;
    private long _windowStartedAt;
    private long _frequency;
    private string _scene = "";
    private long _generation;
    private bool _hasFrame;
    private long _frameSequence;
    /// <summary>供首单明细复用现有帧号，与 Correlated frame stalls 交叉定位。</summary>
    internal long CurrentFrameSequence => _hasFrame ? _frameSequence : 0;
    private Frame _frame;

    /// <summary>
    /// 日志停用、暂停、换场或经营代次改变时清除旧帧和未输出窗口。
    /// 不能把暂停时间或两个不同经营会话拼成一个慢帧；恢复第一帧不产生间隔。
    /// </summary>
    public void Reset()
    {
        // 停用、暂停或换场不能继续关联旧帧；保留纯数值的累计缺口，下一有效窗口说明
        // 尚未达到五秒即被清除的观测，不在用户关闭日志后强行补写。
        if (_hasWindow && _intervalCount > 0) { _discardedWindows++; _discardedIntervals += _intervalCount; }
        Array.Clear(_samples, 0, _samples.Length);
        Array.Clear(_moderateSamples, 0, _moderateSamples.Length);
        Array.Clear(_smallGcSamples, 0, _smallGcSamples.Length);
        _moderateSampleCount = _smallGcSampleCount = 0;
        _moderateEligible = _smallGcEligible = _observedGc = _skippedGc = _gcInfoMissing = _gcInfoRetryExhausted = 0;
        _observedGcPauseMs = 0; _gcCapability = "not-probed";
        _sampleCount = 0;
        _intervalCount = _count16 = _count33 = _count50 = _incompleteUpdateCount = 0;
        _hasWindow = _hasFrame = false;
        _windowStartedAt = _frequency = _generation = _frameSequence = 0;
        _scene = "";
        _frame = default;
        ResetArrivalWindow(resetIdentities: true);
    }

    /// <summary>
    /// 在当前 Update 入口调用，消费已经结束的上一帧。gc0/1/2 为此入口读取的
    /// GC.CollectionCount：差值属于整个 CLR 进程，仅提供相关性，不证明 GC 导致停顿。
    /// scene/generation/running 必须来自已有托管状态，不能为此额外遍历游戏对象。
    /// </summary>
    public void BeginFrame(long timestamp, long frequency, string scene, long generation, bool running,
        int gc0, int gc1, int gc2, RuntimeGcPauseObservation gcPause = default, string gcCapability = "not-probed")
    {
        if (!running || timestamp < 0 || frequency <= 0 || string.IsNullOrWhiteSpace(scene)
            || gc0 < 0 || gc1 < 0 || gc2 < 0)
        {
            Reset();
            return;
        }

        if (_hasWindow && (_frequency != frequency || !string.Equals(_scene, scene, StringComparison.Ordinal)
            || _generation != generation || timestamp < _windowStartedAt
            || (_hasFrame && (timestamp < _frame.Timestamp || gc0 < _frame.Gc0 || gc1 < _frame.Gc1 || gc2 < _frame.Gc2))))
            Reset();

        if (!_hasWindow)
        {
            _hasWindow = true;
            _windowStartedAt = timestamp;
            _frequency = frequency;
            _scene = scene;
            _generation = generation;
        }
        _gcCapability = gcCapability;
        if (gcPause.Available)
        {
            _observedGc++; _skippedGc += gcPause.SkippedCollections;
            _observedGcPauseMs += gcPause.Pause0Ms + gcPause.Pause1Ms;
        }
        else if (gcPause.Status is "no-new-completed-info" or "read-failed" or "unsupported") _gcInfoMissing++;
        else if (gcPause.Status == "completion-info-retry-exhausted") { _gcInfoMissing++; _gcInfoRetryExhausted++; }

        if (_hasFrame)
        {
            var gapMs = (timestamp - _frame.Timestamp) * 1000d / frequency;
            _intervalCount++;
            RecordSmallGapDistribution(gapMs);
            if (gapMs >= DistributionThresholdMs) _count16++;
            if (gapMs >= LongGapThresholdMs) _count50++;
            if (!_frame.UpdateObserved) _incompleteUpdateCount++;
            if (gapMs >= SampleThresholdMs) _count33++;
            if (_frame.UpdateObserved)
            {
                // 缺少前帧完整 Update 时只计分布，不生成伪完整关联。各类固定槽互不挤占，
                // 小幅无GC间隔也能保留；所有分类都报告省略量，不能据少量样本推导全帧归因。
                var sample = new Sample(timestamp, _frame.Sequence, gapMs, _frame.UpdateMs,
                    _frame.LateUpdateMs, _frame.UpdateAllocatedBytes, _frame.LateUpdateAllocatedBytes,
                    _frame.LateUpdateCalls, _frame.SlowestStage, _frame.SlowestStageMs,
                    gc0 - _frame.Gc0, gc1 - _frame.Gc1, gc2 - _frame.Gc2, gcPause, _frame.OrderArrival);
                RecordArrivalSample(sample);
                if (gapMs >= SampleThresholdMs) KeepSlowest(sample, _samples, ref _sampleCount);
                else if (gapMs >= DistributionThresholdMs)
                {
                    _moderateEligible++; KeepSlowest(sample, _moderateSamples, ref _moderateSampleCount);
                }
                else if (sample.Gc0Delta > 0 || sample.Gc1Delta > 0 || sample.Gc2Delta > 0)
                {
                    _smallGcEligible++; KeepSlowest(sample, _smallGcSamples, ref _smallGcSampleCount);
                }
            }
        }

        _hasFrame = true;
        _frame = new Frame
        {
            Timestamp = timestamp,
            Sequence = ++_frameSequence,
            Gc0 = gc0,
            Gc1 = gc1,
            Gc2 = gc2,
            OrderArrival = RecentArrival(timestamp),
        };
    }

    /// <summary>
    /// 当前 Update 的最外层 finally 最后调用，elapsedMs/allocatedBytes 应包含诊断
    /// 汇总及同步日志 flush；分配量是当前线程在这段 Mod 范围的计数差，不是整帧总分配。
    /// 调用方应在任何观察器开始工作前取起点，避免把诊断自身成本漏出完整 Update。
    /// </summary>
    public void RecordUpdate(double elapsedMs, long allocatedBytes)
    {
        if (!_hasFrame || !double.IsFinite(elapsedMs) || elapsedMs < 0 || allocatedBytes < 0) return;
        _frame.UpdateObserved = true;
        _frame.UpdateMs = elapsedMs;
        _frame.UpdateAllocatedBytes = allocatedBytes;
    }

    /// <summary>
    /// 当前帧 LateUpdate 的最外层 finally 调用。未调用时样本明确 lateUpdateCalls=0，
    /// 不把“未观察到”伪装成已经测得零耗时；意外多次调用按实际范围累计。
    /// </summary>
    public void RecordLateUpdate(double elapsedMs, long allocatedBytes)
    {
        if (!_hasFrame || !double.IsFinite(elapsedMs) || elapsedMs < 0 || allocatedBytes < 0) return;
        _frame.LateUpdateCalls++;
        _frame.LateUpdateMs += elapsedMs;
        _frame.LateUpdateAllocatedBytes += allocatedBytes;
    }

    /// <summary>
    /// 记录当前帧最慢业务阶段，仅保留最大值，不相加嵌套阶段。调用方传静态键，
    /// 精确排除整帧总量及已完整拆分的两个父容器，避免父耗时必然覆盖其中动作。
    /// 其它边界（例如 snapshot.publish）仍可含尚未细分的工作，不按前缀一概丢弃。
    /// 阶段可能包含等待、反射、同步日志或原生调用，其计时不代表纯 CPU 执行时间。
    /// </summary>
    public void RecordStage(string staticStage, double elapsedMs)
    {
        if (!_hasFrame || string.IsNullOrEmpty(staticStage)
            || staticStage is "main.update" or "main.lateUpdate" or "frame.updateGap"
                or "main.orderPreparations" or "main.orderCaptureRefresh"
            || !double.IsFinite(elapsedMs)
            || elapsedMs < 0 || elapsedMs <= _frame.SlowestStageMs) return;
        _frame.SlowestStage = staticStage;
        _frame.SlowestStageMs = elapsedMs;
    }

    /// <summary>
    /// 每五秒最多格式化八条最慢入口间隔及八条中小帧代表。timestamp/frequency 必须继续使用 BeginFrame
    /// 的 Stopwatch 时基，不能混入 Unity realtime 或系统 UTC；系统时刻由外层日志头提供。
    /// drain 不清除正在测量的当前帧，以便下一入口能包含本次格式化/flush 的完整成本。
    /// </summary>
    public bool TryDrain(long timestamp, long frequency, out string report)
    {
        report = "";
        if (!_hasWindow) return false;
        if (frequency != _frequency || frequency <= 0 || timestamp < _windowStartedAt
            || (_hasFrame && timestamp < _frame.Timestamp))
        {
            Reset();
            return false;
        }
        var windowSeconds = (timestamp - _windowStartedAt) / (double)frequency;
        if (windowSeconds < WindowSeconds) return false;
        if (_intervalCount == 0)
        {
            _windowStartedAt = timestamp;
            return false;
        }
        // 排名已在固定数组插入时完成；只有真正到期输出时创建字符串，常态帧不分配。
        var builder = new StringBuilder();
        builder.Append("marker: MSC-FRAME-STALL v3\nwindowSeconds: ").Append(Number(windowSeconds))
            .Append("\nscene: ").Append(_scene).Append("\ngeneration: ").Append(_generation)
            .Append("\nintervalCount: ").Append(_intervalCount)
            .Append("\ngapAtLeast16_667Ms: ").Append(_count16)
            .Append("\ngapAtLeast33_333Ms: ").Append(_count33)
            .Append("\ngapAtLeast50Ms: ").Append(_count50)
            .Append("\nsampleCount: ").Append(_sampleCount)
            .Append("\ndroppedCount: ").Append(_count33 - _sampleCount)
            .Append("\nincompleteUpdateCount: ").Append(_incompleteUpdateCount)
            .Append("\ndiscardedPriorWindows: ").Append(_discardedWindows).Append("; intervals=").Append(_discardedIntervals)
            .Append("\nmoderateSampleCount: ").Append(_moderateSampleCount).Append("; omitted=").Append(_moderateEligible - _moderateSampleCount)
            .Append("\nsmallGcSampleCount: ").Append(_smallGcSampleCount).Append("; omitted=").Append(_smallGcEligible - _smallGcSampleCount)
            .Append("\ngcPauseCapability: ").Append(_gcCapability).Append("; queryKind=Any; observedCompletedCollections=").Append(_observedGc)
            .Append("; skippedCollectionIndices=").Append(_skippedGc).Append("; missingInfoObservations=").Append(_gcInfoMissing)
            .Append("; completionInfoRetriesExhausted=").Append(_gcInfoRetryExhausted)
            .Append("; observedCollectionPauseMs=").Append(Number(_observedGcPauseMs));
        AppendArrivalReport(builder, timestamp, frequency);
        AppendSamples(_samples, _sampleCount, "sample");
        AppendSamples(_moderateSamples, _moderateSampleCount, "moderateSample");
        AppendSamples(_smallGcSamples, _smallGcSampleCount, "smallGcSample");
        for (var bucket = 0; bucket < SmallBucketCount; bucket++)
            AppendSamples(_smallSamples, _smallSampleCounts[bucket], "smallFrameSample", bucket * SamplesPerSmallBucket);
        AppendSamples(_arrivalSamples, _arrivalSampleCount, "arrivalFrameSample");
        void AppendSamples(Sample[] source, int count, string label, int offset = 0)
        {
          for (var index = 0; index < count; index++)
          {
            var sample = source[offset + index];
            builder.Append('\n').Append(label).Append(": previousFrame=").Append(sample.PreviousFrame)
                .Append("; windowOffsetMs=").Append(Number((sample.Timestamp - _windowStartedAt) * 1000d / frequency))
                .Append("; ageMs=").Append(Number((timestamp - sample.Timestamp) * 1000d / frequency))
                .Append("; gapMs=").Append(Number(sample.GapMs))
                .Append("; updateMs=").Append(Number(sample.UpdateMs))
                .Append("; lateUpdateMs=").Append(Number(sample.LateUpdateMs))
                .Append("; lateUpdateCalls=").Append(sample.LateUpdateCalls)
                .Append("; updateAllocatedBytes=").Append(sample.UpdateAllocatedBytes)
                .Append("; lateUpdateAllocatedBytes=").Append(sample.LateUpdateAllocatedBytes)
                .Append("; slowestStage=").Append(sample.SlowestStage ?? "none")
                .Append("; slowestStageMs=").Append(Number(sample.SlowestStageMs))
                .Append("; gc0Delta=").Append(sample.Gc0Delta)
                .Append("; gc1Delta=").Append(sample.Gc1Delta)
                .Append("; gc2Delta=").Append(sample.Gc2Delta)
                .Append("; gcInfoStatus=").Append(sample.GcPause.Status ?? "not-observed")
                .Append("; gcInfoIndex=").Append(sample.GcPause.Index).Append("; gcGeneration=").Append(sample.GcPause.Generation)
                .Append("; gcConcurrent=").Append(sample.GcPause.Concurrent).Append("; gcCompacted=").Append(sample.GcPause.Compacted)
                .Append("; gcPauseCount=").Append(sample.GcPause.PauseCount)
                .Append("; gcPause0Ms=").Append(Number(sample.GcPause.Pause0Ms))
                .Append("; gcPause1Ms=").Append(Number(sample.GcPause.Pause1Ms))
                .Append("; gcSkippedIndices=").Append(sample.GcPause.SkippedCollections);
            if (sample.OrderArrival.Sequence > 0)
                builder.Append("; orderObservation=").Append(sample.OrderArrival.Sequence)
                    .Append("; orderKind=").Append(sample.OrderArrival.Normal ? "normal" : "rare")
                    .Append("; orderLifecycle=").Append(sample.OrderArrival.Lifecycle)
                    .Append("; orderTrace=").Append(sample.OrderArrival.TraceId)
                    .Append("; orderObservedAgeMs=").Append(Number((sample.Timestamp - sample.OrderArrival.Timestamp) * 1000d / frequency));
          }
        }
        builder.Append("\nscope: previous-frame Mod Update includes diagnostic flush; allocations are main-thread Mod scopes; ")
            .Append("GC deltas are process-wide correlation, not causation; GC pauses describe latest completed collection, not this frame or this Mod exclusively; stages may overlap; not GPU/FPS measurement");
        report = builder.ToString();
        Array.Clear(_samples, 0, _samples.Length);
        Array.Clear(_moderateSamples, 0, _moderateSamples.Length); Array.Clear(_smallGcSamples, 0, _smallGcSamples.Length);
        _moderateSampleCount = _smallGcSampleCount = 0;
        _moderateEligible = _smallGcEligible = _observedGc = _skippedGc = _gcInfoMissing = _gcInfoRetryExhausted = 0; _observedGcPauseMs = 0;
        _sampleCount = 0;
        _intervalCount = _count16 = _count33 = _count50 = _incompleteUpdateCount = 0;
        _windowStartedAt = timestamp;
        ResetArrivalWindow(resetIdentities: false);
        return true;
    }

    private static void KeepSlowest(Sample sample, Sample[] samples, ref int count)
    {
        var insertion = 0;
        while (insertion < count && samples[insertion].GapMs >= sample.GapMs) insertion++;
        if (insertion >= samples.Length) return;
        var last = Math.Min(count, samples.Length - 1);
        for (var index = last; index > insertion; index--) samples[index] = samples[index - 1];
        samples[insertion] = sample;
        if (count < samples.Length) count++;
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private struct Frame
    {
        public long Timestamp;
        public long Sequence;
        public int Gc0;
        public int Gc1;
        public int Gc2;
        public bool UpdateObserved;
        public double UpdateMs;
        public long UpdateAllocatedBytes;
        public double LateUpdateMs;
        public long LateUpdateAllocatedBytes;
        public int LateUpdateCalls;
        public string? SlowestStage;
        public double SlowestStageMs;
        public Arrival OrderArrival;
    }

    private readonly record struct Sample(long Timestamp, long PreviousFrame, double GapMs,
        double UpdateMs, double LateUpdateMs, long UpdateAllocatedBytes, long LateUpdateAllocatedBytes,
        int LateUpdateCalls, string? SlowestStage, double SlowestStageMs, int Gc0Delta, int Gc1Delta, int Gc2Delta,
        RuntimeGcPauseObservation GcPause, Arrival OrderArrival);
}
