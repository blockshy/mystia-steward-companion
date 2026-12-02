using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Support;
using MystiaStewardCompanion.Worker;

namespace MystiaStewardCompanion.WorkerHost;

/// <summary>
/// 子进程独占的同步纯计算状态：只有一个原32项/32MiB候选缓存，页面与订单共用。
/// 静态组件仅在确认版本变化时解析；完整结果、投影与字节都留在子进程，Mod仅恢复小投影。
/// 本对象没有游戏命令、租约或客户端权威，回复的输入版本也不是执行许可。
/// </summary>
public sealed class WorkerHostEngine
{
    private readonly OrderCandidateCache _cache = new();
    private readonly JsonObject?[] _components = new JsonObject?[WorkerWireProtocol.ComponentNames.Length];
    private readonly long[] _versions = new long[WorkerWireProtocol.ComponentNames.Length];
    private string? _lastOrderInput;
    // 仅存相邻有效订单请求的实物布局与忙闲位；页面查询不覆盖订单基线。
    private string? _observedCookerLayout, _observedAvailability;
    private Dictionary<string, Range>? _previousRanges;
    private byte[] _lastSummary = Array.Empty<byte>();
    private long _resultRevision;

    public WorkerWireFrame Evaluate(WorkerWireFrame frame)
    {
        var started = Stopwatch.StartNew(); var allocated = GC.GetAllocatedBytesForCurrentThread();
        var gc0 = GC.CollectionCount(0); var gc1 = GC.CollectionCount(1); var gc2 = GC.CollectionCount(2);
        var header = frame.Header;
        if (header.ComponentVersions == null || header.ComponentVersions.Length != _versions.Length || frame.Sections.Length != header.Sections.Length)
            throw new WorkerProtocolException("worker-component-versions-invalid");
        var sectionMap = header.Sections.Select((name, index) => (name, index)).ToDictionary(row => row.name, row => row.index, StringComparer.Ordinal);
        var extraName = header.Kind == "orders" ? "rejected" : header.Kind == "page" ? "intent" : throw new WorkerProtocolException("worker-query-kind-invalid");
        if (!sectionMap.ContainsKey("snapshot") || !sectionMap.ContainsKey(extraName)
            || sectionMap.Keys.Any(name => name != "snapshot" && name != extraName && !WorkerWireProtocol.ComponentNames.Contains(name, StringComparer.Ordinal)))
            throw new WorkerProtocolException("worker-query-sections-invalid");
        for (var index = 0; index < _components.Length; index++)
        {
            var changed = sectionMap.TryGetValue(WorkerWireProtocol.ComponentNames[index], out var segment);
            if (changed)
            {
                if (header.ComponentVersions[index] != _versions[index] + 1) throw new WorkerProtocolException("worker-component-revision-invalid");
                var node = ParseObject(frame.Sections[segment]);
                _components[index] = index == 0 ? RuntimeDataNormalizer.Build(node) : node;
                _versions[index] = header.ComponentVersions[index];
                if (index == 0) _cache.Clear();
            }
            else if (_components[index] == null || header.ComponentVersions[index] != _versions[index])
                throw new WorkerProtocolException("worker-component-not-initialized");
        }
        var snapshot = ParseObject(frame.Sections[sectionMap["snapshot"]]);
        var diagnostics = new WorkerDiagnostics();
        var reused = false; double calculationMs;
        byte[] display, summary;
        using (RecommendationDiagnostics.Attach(header.DiagnosticsEnabled ? diagnostics : null))
        {
            if (header.Kind == "orders")
            {
                var rejected = JsonNode.Parse(frame.Sections[sectionMap["rejected"]]) as JsonArray
                    ?? throw new WorkerProtocolException("worker-rejected-array-invalid");
                var payload = BusinessQueries.BuildOrderInput(snapshot, _components[0]!, _components[1]!, _components[2]!, rejected);
                var ranges = header.DiagnosticsEnabled ? new Dictionary<string, Range>(StringComparer.Ordinal) : null;
                var signature = payload.ToOrderCacheKey(header.DiagnosticsEnabled, out var layout, out var availability, ranges);
                diagnostics.SameLayoutAvailabilityChanged = layout != null && layout == _observedCookerLayout &&
                    availability != _observedAvailability;
                reused = _lastOrderInput == signature;
                // 只在同布局忙闲改变且整批失配时比较实际键。单帧可同时有多项变化，
                // 每个字段各记一次；无法定位时保留未归类，不把它计作厨具占用引起。
                if (!reused && diagnostics.SameLayoutAvailabilityChanged && _lastOrderInput != null &&
                    ranges is { Count: > 0 } && _previousRanges is { Count: > 0 } previous)
                {
                    foreach (var field in ranges.Keys.Union(previous.Keys, StringComparer.Ordinal))
                        if (!ranges.TryGetValue(field, out var now) || !previous.TryGetValue(field, out var before)
                            || !signature.AsSpan()[now].SequenceEqual(_lastOrderInput.AsSpan()[before]))
                            diagnostics.ChangedInputs.Add(field);
                }
                var calculation = Stopwatch.StartNew();
                if (!reused)
                {
                    var result = OrderRecommendationService.Evaluate(payload, _cache);
                    calculationMs = calculation.Elapsed.TotalMilliseconds;
                    // 不改变公开字段次序及内容，只把原本由Mod重绑的normalExecutionTargets移到摘要。
                    // 完整正文只归本次响应拥有；父宿主已经保留同revision的不可变字节，
                    // 命中时只发送“正文未变”，无需在子进程再常驻一份完整展示副本。
                    display = Encode(result, omitNormalTargets: true);
                    _lastSummary = Encode(WorkerExecutionProjection.Build(result), omitNormalTargets: false);
                    _lastOrderInput = signature;
                    _resultRevision = checked(_resultRevision + 1);
                }
                else { calculationMs = 0; display = Array.Empty<byte>(); }
                // 仅在请求成功后同时换代。求解或编码抛错时，下次的字段区间仍须对应旧签名。
                _observedCookerLayout = layout;
                _observedAvailability = availability;
                _previousRanges = ranges;
                summary = _lastSummary;
            }
            else
            {
                var intent = ParseObject(frame.Sections[sectionMap["intent"]]);
                var calculation = Stopwatch.StartNew();
                var result = BusinessQueries.EvaluatePage(intent, snapshot, _components[0]!, _components[1]!, _components[2]!, _cache);
                calculationMs = calculation.Elapsed.TotalMilliseconds;
                display = Encode(result, false); summary = Array.Empty<byte>();
            }
        }
        var statistics = diagnostics.Encode(header.DiagnosticsEnabled, started.Elapsed.TotalMilliseconds,
            GC.GetAllocatedBytesForCurrentThread() - allocated, _cache,
            GC.CollectionCount(0) - gc0, GC.CollectionCount(1) - gc1, GC.CollectionCount(2) - gc2);
        return new(new WorkerWireHeader { Kind = header.Kind + "-result", Session = header.Session, Epoch = header.Epoch,
            RequestId = header.RequestId, InputVersion = header.InputVersion, ComponentVersions = (long[])_versions.Clone(),
            ResultRevision = header.Kind == "orders" ? _resultRevision : header.RequestId, Reused = reused,
            CalculationMs = calculationMs, Sections = new[] { "display", "summary", "diagnostics" } }, new[] { display, summary, statistics });
    }

    private static JsonObject ParseObject(byte[] bytes) => JsonNode.Parse(bytes) as JsonObject
        ?? throw new WorkerProtocolException("worker-json-object-required");

    /// <summary>仅子进程编码完整正文；字节作为独立响应段写管道，不再套进字符串JSON造成二次转义。</summary>
    private static byte[] Encode(JsonObject result, bool omitNormalTargets)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var field in result)
            {
                if (omitNormalTargets && field.Key == "normalExecutionTargets") continue;
                writer.WritePropertyName(field.Key);
                if (field.Value == null) writer.WriteNullValue(); else field.Value.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }
}
