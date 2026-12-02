using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Worker;
using MystiaStewardCompanion.Save;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.LocalApi;

internal sealed partial class LocalApiServer
{
    private WorkerProcessClient? _businessWorker;
    private long _workerCacheHits, _workerCacheMisses, _workerCacheEntries, _workerCacheBytes;
    private long _workerWindowStart, _workerWindowCount, _workerWindowAllocated, _workerWindowSent, _workerWindowReceived;
    private double _workerWindowMilliseconds;
    // 窗内计数覆盖全部 Worker 响应，避免只看首、慢、末三个样本漏掉忙闲跳变。
    private long _workerAvailabilityReused, _workerAvailabilityRecomputed;
    private readonly Dictionary<string, int> _workerConcurrentInputChanges = new(StringComparer.Ordinal);
    // 每窗只保留首条、最慢和末条三个小样本，不能因为订单频繁而让诊断记录无限增长。
    private JsonObject? _workerWindowFirst, _workerWindowSlowest, _workerWindowLast;

    /// <summary>
    /// 每个Mod宿主仅持有一个私有计算子进程。正式包携带独立运行时，开发宿主也使用同一
    /// worker目录约定；找不到程序或程序集版本不符时显式暂停业务，不回退游戏内重计算。
    /// 子进程不接收Token、租约或原生对象，标准输入输出仅用于有界二进制协议。
    /// </summary>
    private WorkerProcessClient BusinessWorker
    {
        get
        {
            _businessStop.Token.ThrowIfCancellationRequested();
            if (_businessWorker == null)
            {
                var directory = Path.GetDirectoryName(typeof(LocalApiServer).Assembly.Location)
                    ?? throw new InvalidOperationException("无法定位计算进程安装目录。");
                var workerDirectory = Path.Combine(directory, "worker");
                var workerAssembly = Path.Combine(workerDirectory, "MystiaStewardCompanion.WorkerHost.dll");
                var executable = Path.Combine(workerDirectory, "MystiaStewardCompanion.WorkerHost.exe");
                static string Hash(string path)
                {
                    using var file = File.OpenRead(path);
                    using var sha256 = SHA256.Create();
                    return Convert.ToHexString(sha256.ComputeHash(file)).ToLowerInvariant();
                }
                var options = new WorkerProcessOptions(executable,
                    Hash(typeof(Business.Application.BusinessQueries).Assembly.Location), Hash(workerAssembly));
                _businessWorker = new(options);
                // 进程退出通知只能撤销托管版本并唤醒后台，绝不访问Unity或等待主线程。
                _businessWorker.Invalidated += InvalidateBusinessInput;
                // 关闭可以与首次创建同时发生；创建后重新检查，避免关闭后的子进程被启动。
                if (_businessStop.IsCancellationRequested)
                {
                    _businessWorker.Dispose();
                    _businessStop.Token.ThrowIfCancellationRequested();
                }
            }
            _businessWorker.DiagnosticsEnabled = AggregateModLogService.Enabled;
            return _businessWorker;
        }
    }

    private static WorkerComponents WorkerComponentsFor(BusinessFrame frame) => new(frame.CatalogJson,
        frame.ProfileJson, frame.CustomRecipesJson);

    /// <summary>
    /// 这里只解析固定维度诊断，绝不把子进程的分配和GC计入游戏进程。调用者的阶段耗时仍
    /// 表示IPC等待及本机摘要消费；worker报告单独标明进程、epoch、版本和传输字节数。
    /// </summary>
    private void ObserveWorkerDiagnostics(WorkerResult result)
    {
        var report = JsonNode.Parse(result.DiagnosticsJson.Span)?.AsObject()
            ?? throw new InvalidDataException("计算进程缺少诊断计数。");
        _workerCacheHits = (long)J.Num(report["cacheHits"]);
        _workerCacheMisses = (long)J.Num(report["cacheMisses"]);
        _workerCacheEntries = (long)J.Num(report["cacheEntries"]);
        _workerCacheBytes = (long)J.Num(report["cacheRetainedBytes"]);
        if (!AggregateModLogService.Enabled) { ResetWorkerDiagnosticWindow(); return; }
        report["epoch"] = result.Epoch;
        report["requestId"] = result.RequestId;
        report["inputVersion"] = result.InputVersion;
        report["resultRevision"] = result.ResultRevision;
        report["reused"] = result.Reused;
        report["componentUpdates"] = result.ComponentUpdates;
        report["sentBodyBytes"] = result.SentBodyBytes;
        report["displayBytes"] = result.DisplayJson.Length;
        report["summaryBytes"] = result.SummaryJson.Length;
        if (_workerWindowFirst != null && J.Str(_workerWindowFirst["epoch"]) != result.Epoch)
            FlushWorkerDiagnostics(force: true);
        if (_workerWindowStart == 0) _workerWindowStart = Stopwatch.GetTimestamp();
        _workerWindowCount++;
        if (J.Bool(report["sameLayoutAvailabilityChanged"]))
        {
            if (result.Reused) _workerAvailabilityReused++;
            else
            {
                _workerAvailabilityRecomputed++;
                // 统计全窗，而非只依赖首、末和最慢三个样本。一帧中的不同变化分别计数。
                foreach (var field in J.Strings(report["changedRecommendationInputs"]).DefaultIfEmpty("unclassified"))
                    _workerConcurrentInputChanges[field] = _workerConcurrentInputChanges.GetValueOrDefault(field) + 1;
            }
        }
        _workerWindowAllocated += (long)J.Num(report["allocatedBytes"]);
        _workerWindowSent += result.SentBodyBytes;
        _workerWindowReceived += result.DisplayJson.Length + result.SummaryJson.Length + result.DiagnosticsJson.Length;
        _workerWindowMilliseconds += J.Num(report["elapsedMs"]);
        _workerWindowFirst ??= report;
        if (_workerWindowSlowest == null || J.Num(report["elapsedMs"]) > J.Num(_workerWindowSlowest["elapsedMs"]))
            _workerWindowSlowest = report;
        _workerWindowLast = report;
        FlushWorkerDiagnostics();
    }

    /// <summary>与主进程诊断分开汇总；每五秒最多一窗，停机/epoch改变时排出最后一窗。</summary>
    private void FlushWorkerDiagnostics(bool force = false)
    {
        if (!AggregateModLogService.Enabled) { ResetWorkerDiagnosticWindow(); return; }
        if (_workerWindowCount == 0 || !force && Stopwatch.GetTimestamp() - _workerWindowStart < 5 * Stopwatch.Frequency) return;
        var report = J.Object(("schemaVersion", 1), ("requests", _workerWindowCount),
            ("workerElapsedMs", _workerWindowMilliseconds), ("workerAllocatedBytes", _workerWindowAllocated),
            ("sentBodyBytes", _workerWindowSent), ("receivedBodyBytes", _workerWindowReceived),
            ("availabilityChangedAndReused", _workerAvailabilityReused),
            ("availabilityChangedAndRecomputed", _workerAvailabilityRecomputed),
            ("concurrentRecommendationChanges", new JsonObject(_workerConcurrentInputChanges.Select(entry =>
                new KeyValuePair<string, JsonNode?>(entry.Key, JsonValue.Create(entry.Value))))),
            ("first", _workerWindowFirst), ("slowest", _workerWindowSlowest), ("last", _workerWindowLast));
        ResetWorkerDiagnosticWindow();
        AggregateModLogService.AppendSection("performance", "Worker process window", report.ToJsonString());
    }

    private void ResetWorkerDiagnosticWindow()
    {
        _workerWindowStart = _workerWindowCount = _workerWindowAllocated = _workerWindowSent = _workerWindowReceived = 0;
        _workerWindowMilliseconds = 0;
        _workerAvailabilityReused = _workerAvailabilityRecomputed = 0;
        _workerConcurrentInputChanges.Clear();
        _workerWindowFirst = _workerWindowSlowest = _workerWindowLast = null;
    }

    /// <summary>
    /// 有限片段组成一个HTTP JSON正文。片段发布后只读且不得归还缓冲池；网络直接写出各段，
    /// 因此多设备轮询不会在游戏进程反复分配完整推荐的字符串和UTF8副本。
    /// </summary>
    private sealed class SegmentedJsonBody
    {
        internal readonly ReadOnlyMemory<byte>[] Segments;
        internal readonly long Length;
        internal SegmentedJsonBody(params ReadOnlyMemory<byte>[] segments)
        {
            Segments = segments;
            foreach (var segment in segments) Length = checked(Length + segment.Length);
        }
        internal static SegmentedJsonBody FromString(string json) => new(Encoding.UTF8.GetBytes(json));

        /// <summary>仅隔离测试需要完整文本；生产传输不调用此方法。</summary>
        internal string ToJsonString()
        {
            using var stream = new MemoryStream(checked((int)Length));
            foreach (var segment in Segments) stream.Write(segment.Span);
            return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
        }
    }
}
