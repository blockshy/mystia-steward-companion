using System.Text;

namespace MystiaStewardCompanion.Save;

internal sealed partial class RuntimeFrameStallDiagnostics
{
    private const int SmallBucketCount = 4;
    private const int SamplesPerSmallBucket = 2;
    private const int MaximumArrivalEvents = 32;
    private const int MaximumArrivalIdentities = 128;
    private const double ArrivalAssociationMilliseconds = 2000;
    private readonly long[] _smallGapAtLeast = new long[SmallBucketCount];
    private readonly Sample[] _smallSamples = new Sample[SmallBucketCount * SamplesPerSmallBucket];
    private readonly int[] _smallSampleCounts = new int[SmallBucketCount];
    private readonly long[] _smallSampleEligible = new long[SmallBucketCount];
    private readonly Sample[] _arrivalSamples = new Sample[MaximumSamples];
    private readonly Arrival[] _arrivalEvents = new Arrival[MaximumArrivalEvents];
    private readonly ArrivalIdentity[] _arrivalIdentities = new ArrivalIdentity[MaximumArrivalIdentities];
    private int _arrivalSampleCount, _arrivalEventCount, _arrivalEventNext, _arrivalIdentityCount, _arrivalIdentityNext;
    private long _arrivalSequence, _arrivalEligible, _arrivalObservations, _arrivalIdentityEvictions;
    private Arrival _latestArrival;

    /// <summary>
    /// 采集完成后记录第一次观察到的精确订单。不是原生 Push 时间：未完整读取/晚读取的
    /// 订单只能标为此刻观察到，不能据此声称还原了出生帧。身份固定128槽，淘汰数量显式输出。
    /// 每次只检查数值和已有短 trace；不读取 Unity、不构造客名/JSON，也不把诊断身份用于执行。
    /// </summary>
    internal void ObserveOrder(long timestamp, long generation, bool normal, long lifecycle, string? traceId)
    {
        if (!_hasFrame || generation <= 0 || generation != _generation || lifecycle <= 0 || timestamp < _frame.Timestamp) return;
        var identity = new ArrivalIdentity(lifecycle, normal);
        for (var index = 0; index < _arrivalIdentityCount; index++)
            if (_arrivalIdentities[index] == identity) return;
        if (_arrivalIdentityCount < MaximumArrivalIdentities) _arrivalIdentityCount++;
        else _arrivalIdentityEvictions++;
        _arrivalIdentities[_arrivalIdentityNext] = identity;
        _arrivalIdentityNext = (_arrivalIdentityNext + 1) % MaximumArrivalIdentities;
        // trace 正常由内部单调跟踪器产生；意外超长值不保留，仍使用精确生命周期关联。
        var arrival = new Arrival(++_arrivalSequence, timestamp, lifecycle, normal,
            traceId == null ? "" : traceId.Length <= 96 ? traceId : "trace-omitted");
        _latestArrival = _frame.OrderArrival = arrival;
        _arrivalEvents[_arrivalEventNext] = arrival;
        _arrivalEventNext = (_arrivalEventNext + 1) % MaximumArrivalEvents;
        if (_arrivalEventCount < MaximumArrivalEvents) _arrivalEventCount++;
        _arrivalObservations++;
    }

    private Arrival RecentArrival(long timestamp) => _latestArrival.Sequence > 0
        && timestamp >= _latestArrival.Timestamp
        && (timestamp - _latestArrival.Timestamp) * 1000d / _frequency <= ArrivalAssociationMilliseconds
        ? _latestArrival : default;

    private void RecordSmallGapDistribution(double gapMs)
    {
        if (gapMs >= 6) _smallGapAtLeast[0]++;
        if (gapMs >= 8) _smallGapAtLeast[1]++;
        if (gapMs >= 12) _smallGapAtLeast[2]++;
        if (gapMs >= 16) _smallGapAtLeast[3]++;
    }

    private void RecordArrivalSample(Sample sample)
    {
        if (sample.GapMs >= 6 && sample.GapMs < DistributionThresholdMs)
        {
            var bucket = sample.GapMs < 8 ? 0 : sample.GapMs < 12 ? 1 : sample.GapMs < 16 ? 2 : 3;
            _smallSampleEligible[bucket]++;
            var offset = bucket * SamplesPerSmallBucket;
            var count = _smallSampleCounts[bucket];
            var insertion = 0;
            while (insertion < count && _smallSamples[offset + insertion].GapMs >= sample.GapMs) insertion++;
            if (insertion < SamplesPerSmallBucket)
            {
                for (var index = Math.Min(count, SamplesPerSmallBucket - 1); index > insertion; index--)
                    _smallSamples[offset + index] = _smallSamples[offset + index - 1];
                _smallSamples[offset + insertion] = sample;
                if (count < SamplesPerSmallBucket) _smallSampleCounts[bucket]++;
            }
        }
        if (sample.GapMs < 6 || sample.OrderArrival.Sequence <= 0
            || sample.Timestamp < sample.OrderArrival.Timestamp
            || (sample.Timestamp - sample.OrderArrival.Timestamp) * 1000d / _frequency > ArrivalAssociationMilliseconds) return;
        _arrivalEligible++;
        KeepSlowest(sample, _arrivalSamples, ref _arrivalSampleCount);
    }

    private void AppendArrivalReport(StringBuilder builder, long timestamp, long frequency)
    {
        builder.Append("\ngapAtLeast6Ms: ").Append(_smallGapAtLeast[0])
            .Append("\ngapAtLeast8Ms: ").Append(_smallGapAtLeast[1])
            .Append("\ngapAtLeast12Ms: ").Append(_smallGapAtLeast[2])
            .Append("\ngapAtLeast16Ms: ").Append(_smallGapAtLeast[3]);
        for (var bucket = 0; bucket < SmallBucketCount; bucket++)
            builder.Append("\nsmallFrameBucket: ").Append(bucket).Append("; kept=").Append(_smallSampleCounts[bucket])
                .Append("; omitted=").Append(_smallSampleEligible[bucket] - _smallSampleCounts[bucket]);
        builder.Append("\narrivalFrames: kept=").Append(_arrivalSampleCount)
            .Append("; omitted=").Append(_arrivalEligible - _arrivalSampleCount)
            .Append("; associationMs=").Append(ArrivalAssociationMilliseconds)
            .Append("\norderObservations: total=").Append(_arrivalObservations).Append("; kept=").Append(_arrivalEventCount)
            .Append("; omitted=").Append(_arrivalObservations - _arrivalEventCount)
            .Append("; identityEvictions=").Append(_arrivalIdentityEvictions)
            .Append("; kind=first-observed-after-capture-not-native-birth; smallBuckets=[6,8),[8,12),[12,16),[16,16.667)");
        var first = (_arrivalEventNext - _arrivalEventCount + MaximumArrivalEvents) % MaximumArrivalEvents;
        for (var index = 0; index < _arrivalEventCount; index++)
        {
            var arrival = _arrivalEvents[(first + index) % MaximumArrivalEvents];
            builder.Append("\norderObservation: sequence=").Append(arrival.Sequence)
                .Append("; kind=").Append(arrival.Normal ? "normal" : "rare")
                .Append("; lifecycle=").Append(arrival.Lifecycle).Append("; trace=").Append(arrival.TraceId)
                .Append("; windowOffsetMs=").Append(Number((arrival.Timestamp - _windowStartedAt) * 1000d / frequency))
                .Append("; ageMs=").Append(Number((timestamp - arrival.Timestamp) * 1000d / frequency));
        }
    }

    private void ResetArrivalWindow(bool resetIdentities)
    {
        Array.Clear(_smallGapAtLeast, 0, _smallGapAtLeast.Length);
        Array.Clear(_smallSamples, 0, _smallSamples.Length);
        Array.Clear(_smallSampleCounts, 0, _smallSampleCounts.Length);
        Array.Clear(_smallSampleEligible, 0, _smallSampleEligible.Length);
        Array.Clear(_arrivalSamples, 0, _arrivalSamples.Length);
        Array.Clear(_arrivalEvents, 0, _arrivalEvents.Length);
        _arrivalSampleCount = _arrivalEventCount = _arrivalEventNext = 0;
        _arrivalEligible = _arrivalObservations = _arrivalIdentityEvictions = 0;
        if (!resetIdentities) return;
        Array.Clear(_arrivalIdentities, 0, _arrivalIdentities.Length);
        _arrivalIdentityCount = _arrivalIdentityNext = 0;
        _latestArrival = default;
        // sequence 在窗口间持续增长，只有会话/时基失效才归零；同一 trace 的重新点单仍按生命周期区分。
        _arrivalSequence = 0;
    }

    private readonly record struct ArrivalIdentity(long Lifecycle, bool Normal);
    private readonly record struct Arrival(long Sequence, long Timestamp, long Lifecycle, bool Normal, string TraceId);
}
