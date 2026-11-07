namespace MystiaStewardCompanion.Save;

/// <summary>
/// .NET 6 已公开的最近完成 GC 信息。PauseDurations 是该 collection 的真实暂停阶段，
/// 不是某个 Unity 帧的停顿时长，也不是本 Mod 独占的 GC。固定两个阶段避免保存 Span/数组。
/// PauseCount表示API返回的时长槽数；不把零时长槽推断成另外一次实际暂停事件。
/// </summary>
internal readonly record struct RuntimeGcPauseObservation(string? Status, long Index, int Generation,
    bool Concurrent, bool Compacted, int PauseCount, double Pause0Ms, double Pause1Ms, long SkippedCollections)
{
    internal bool Available => Status == "observed";
}

/// <summary>
/// 进程CollectionCount变化时查询GCMemoryInfo；完成信息滞后时仅限频重查4次，常态帧只
/// 比较三个整数，不分配对象。不能因计数先更新就永久漏掉最后一次后台GC的完成信息。
/// 使用 net6 直接 API，无反射、EventListener 或首次订单冷初始化；缺失/不支持显式报告。
/// CLR 可能在两次观测间完成多次 GC，只能读取最近一个；缺口计数不能伪装成完整暂停总量。
/// </summary>
internal sealed class RuntimeGcPauseDiagnostics
{
    private readonly Func<RuntimeGcPauseObservation>? _readForTest;
    private bool _initialized, _unsupported, _pendingCompletion, _baselinePending;
    private int _gc0, _gc1, _gc2;
    private long _lastIndex;
    private long _nextRetryAt;
    private int _pendingRetries;
    internal RuntimeGcPauseDiagnostics(Func<RuntimeGcPauseObservation>? readForTest = null) => _readForTest = readForTest;
    internal string Capability { get; private set; } = "not-probed";

    internal void Reset()
    {
        _initialized = false; _gc0 = _gc1 = _gc2 = 0; _lastIndex = 0;
        _pendingCompletion = _baselinePending = false; _pendingRetries = 0; _nextRetryAt = 0;
        // 不支持是运行时能力，不因场景改变重复抛错/探测。
        Capability = _unsupported ? "unsupported" : "not-probed";
    }

    internal RuntimeGcPauseObservation Observe(int gc0, int gc1, int gc2, long nowMilliseconds = -1)
    {
        if (_unsupported) return default;
        var baseline = !_initialized || gc0 < _gc0 || gc1 < _gc1 || gc2 < _gc2;
        var changed = baseline || _gc0 != gc0 || _gc1 != gc1 || _gc2 != gc2;
        if (!changed && !_pendingCompletion) return default;
        var now = nowMilliseconds >= 0 ? nowMilliseconds : Environment.TickCount64;
        if (!changed && now < _nextRetryAt) return default;
        if (changed) { _pendingCompletion = false; _pendingRetries = 0; }
        else _pendingRetries++;
        if (baseline) _baselinePending = true;
        _initialized = true; _gc0 = gc0; _gc1 = gc1; _gc2 = gc2;
        try
        {
            var value = _readForTest?.Invoke() ?? ReadRuntime();
            Capability = "supported-GCMemoryInfo-Any";
            if (_baselinePending)
            {
                _baselinePending = _pendingCompletion = false;
                _lastIndex = Math.Max(0, value.Index);
                return value with { Status = value.Index > 0 ? "baseline" : "no-completed-collection", SkippedCollections = 0 };
            }
            if (value.Index <= _lastIndex)
                return MissingCompletion("no-new-completed-info", now);
            var skipped = Math.Max(0, value.Index - _lastIndex - 1); _lastIndex = value.Index;
            _pendingCompletion = false;
            return value with { Status = "observed", SkippedCollections = skipped };
        }
        catch (Exception exception) when (exception is NotSupportedException or MissingMethodException or TypeLoadException)
        {
            _unsupported = true; _pendingCompletion = false; Capability = "unsupported";
            return new("unsupported", 0, 0, false, false, 0, 0, 0, 0);
        }
        catch
        {
            // 不保存异常文本，不把诊断失败升级为游戏失败；沿同一有限重查预算恢复。
            Capability = "read-failed";
            return MissingCompletion("read-failed", now);
        }
    }

    private RuntimeGcPauseObservation MissingCompletion(string status, long now)
    {
        if (_pendingRetries >= 4)
        {
            _pendingCompletion = false;
            return new("completion-info-retry-exhausted", _lastIndex, 0, false, false, 0, 0, 0, 0);
        }
        _pendingCompletion = true;
        // 最早50ms重查，随后100/200/400ms；不逐帧分配GCMemoryInfo，也不无限轮询。
        _nextRetryAt = now + (50L << _pendingRetries);
        return new(status, _lastIndex, 0, false, false, 0, 0, 0, 0);
    }

    private static RuntimeGcPauseObservation ReadRuntime()
    {
        var info = GC.GetGCMemoryInfo(GCKind.Any);
        var pauses = info.PauseDurations;
        return new("observed", info.Index, info.Generation, info.Concurrent, info.Compacted, pauses.Length,
            pauses.Length > 0 ? Math.Max(0, pauses[0].TotalMilliseconds) : 0,
            pauses.Length > 1 ? Math.Max(0, pauses[1].TotalMilliseconds) : 0, 0);
    }
}
