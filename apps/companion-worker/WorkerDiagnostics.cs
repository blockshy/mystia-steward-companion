using System.Text.Json;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.Orders;

namespace MystiaStewardCompanion.WorkerHost;

/// <summary>固定维度数值统计；记录发生在子进程同步段，不输出日志、不保留输入或候选。</summary>
internal sealed class WorkerDiagnostics : IRecommendationDiagnosticSink
{
    /// <summary>同一组实物的可预约位至少改变一处；与该请求实际复用结果一起统计。</summary>
    public bool SameLayoutAvailabilityChanged { get; set; }
    /// <summary>整批失配时实际发生变化的规范字段；不输出库存、订单或配置的具体值。</summary>
    public List<string> ChangedInputs { get; } = new();
    private readonly long[] _count = new long[9], _bytes = new long[9];
    private readonly double[] _total = new double[9], _maximum = new double[9];
    private readonly long[,] _cacheCount = new long[6, 6], _cacheBytes = new long[6, 6];
    public void Record(RecommendationDiagnosticStage stage, double milliseconds, long allocatedBytes)
    {
        var index = (int)stage; if ((uint)index >= _count.Length) return;
        _count[index]++; _bytes[index] += allocatedBytes; _total[index] += milliseconds;
        _maximum[index] = Math.Max(_maximum[index], milliseconds);
    }
    public void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes)
    {
        var k = (int)kind; var e = (int)outcome; if ((uint)k >= 6 || (uint)e >= 6) return;
        _cacheCount[k, e]++; _cacheBytes[k, e] += bytes;
    }
    public byte[] Encode(bool enabled, double elapsed, long allocated, OrderCandidateCache cache, int gc0, int gc1, int gc2)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject(); writer.WriteNumber("processId", Environment.ProcessId); writer.WriteBoolean("enabled", enabled);
            writer.WriteNumber("elapsedMs", elapsed); writer.WriteNumber("allocatedBytes", Math.Max(0, allocated));
            writer.WriteNumber("gc0Delta", gc0); writer.WriteNumber("gc1Delta", gc1); writer.WriteNumber("gc2Delta", gc2);
            writer.WriteNumber("cacheEntries", cache.EntryCount); writer.WriteNumber("cacheRetainedBytes", cache.RetainedBytes);
            writer.WriteNumber("cacheHits", cache.Hits); writer.WriteNumber("cacheMisses", cache.Misses);
            writer.WriteBoolean("sameLayoutAvailabilityChanged", SameLayoutAvailabilityChanged);
            writer.WriteStartArray("changedRecommendationInputs");
            foreach (var field in ChangedInputs) writer.WriteStringValue(field);
            writer.WriteEndArray();
            writer.WriteStartArray("stages");
            for (var index = 0; index < _count.Length; index++)
            {
                if (_count[index] == 0) continue;
                writer.WriteStartObject(); writer.WriteString("stage", ((RecommendationDiagnosticStage)index).ToString());
                writer.WriteNumber("count", _count[index]); writer.WriteNumber("totalMs", _total[index]);
                writer.WriteNumber("maxMs", _maximum[index]); writer.WriteNumber("allocatedBytes", _bytes[index]); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteStartArray("cacheEvents");
            for (var kind = 0; kind < 6; kind++) for (var outcome = 0; outcome < 6; outcome++)
            {
                if (_cacheCount[kind, outcome] == 0) continue;
                writer.WriteStartObject(); writer.WriteString("kind", ((RecommendationCacheKind)kind).ToString());
                writer.WriteString("event", ((RecommendationCacheEvent)outcome).ToString());
                writer.WriteNumber("count", _cacheCount[kind, outcome]); writer.WriteNumber("bytes", _cacheBytes[kind, outcome]); writer.WriteEndObject();
            }
            writer.WriteEndArray(); writer.WriteEndObject();
        }
        return stream.ToArray();
    }
}
