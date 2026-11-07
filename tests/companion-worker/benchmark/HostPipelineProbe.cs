using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

namespace MystiaStewardCompanion.LocalApi
{
    internal sealed partial class LocalApiServer
    {
        private long _probeNow = 1000;
        /// <summary>
        /// 同步驱动真实产品阶段，替代的仅是循环调度和网络写入目的地，不替代领域计算或发布。
        /// 父进程分配使用全进程累计计数，覆盖IPC异步继续在线程池上的分配；每段和总量有包含
        /// 关系，不能相加。完整JSON只在计量结束后合并，禁止新实现为测量重新制造整树分配。
        /// </summary>
        internal (JsonObject Metrics, byte[] Body) ProbePipeline()
        {
            _businessLoopDiagnostics.Configure(true);
#if ISOLATED_WORKER
            var previousWorkerRequest = J.Num((_workerWindowLast ?? MystiaStewardCompanion.Save.AggregateModLogService.LastWorkerSample)?["requestId"]);
#endif
            var measurements = new JsonObject();
            var totalAllocated = GC.GetTotalAllocatedBytes(true);
            var totalStarted = Stopwatch.GetTimestamp();
            var gc = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            long allocated = totalAllocated, started = totalStarted;
            void Finish(string name)
            {
                var bytes = GC.GetTotalAllocatedBytes(true) - allocated;
                var milliseconds = (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
                measurements[name] = J.Object(("elapsedMs", milliseconds), ("allocatedBytes", bytes));
                // 测量记录节点自己的构造不计入下一段；总量仍包括固定且两侧相同的记录开销。
                allocated = GC.GetTotalAllocatedBytes(true); started = Stopwatch.GetTimestamp();
            }
            var frame = CaptureBusinessFrame(); Finish("capture");
#if ISOLATED_WORKER
            var result = EvaluateBusinessOrders(ref frame, out var reused, out var calculationMs);
#else
            var result = EvaluateBusinessOrders(frame, out var reused, out var calculationMs);
#endif
            Finish("evaluateIncludingInputWaitAndSummary");
            if (!IsBusinessFrameCurrent(frame)) throw new InvalidOperationException("隔离输入未变化，却返回非当前计算帧。");
            var normal = BusinessQueries.BindNormalTargetRows(result["normalExecutionTargets"], frame.Snapshot);
            Finish("bind");
            // 两侧使用相同的单调观察时刻，使纯状态输出可严格比较；本测试没有租约或动作，
            // 不用实际求解耗时去推进一侧重试时钟，也不据此声称验证了真实动作调度延迟。
            _ = AdvanceBusinessAutomation(frame, result, normal, _probeNow); _probeNow += 250; Finish("automationWithoutLease");
            var targets = PublishBusinessGameUi(frame, result, normal); Finish("gameUiValueProjection");
            // calculationMs另行保存为测量值，不把不同耗时写入用于严格功能比较的公开正文。
            var publication = CreateBusinessPublication(frame, result, normal, targets, 0);
            lock (_businessLock)
            {
                _businessFrame = _businessResultFrame = frame; _businessResult = publication; _businessError = null;
                CommitFocusOverlayPlans(publication.FocusOverlayPlans);
            }
            Finish("publication");
#if ISOLATED_WORKER
            var body = GetBusinessStatusBody("protocolVersion=1");
            foreach (var segment in body.Segments) Stream.Null.Write(segment.Span);
#else
            var body = Encoding.UTF8.GetBytes(GetBusinessStatusJson("protocolVersion=1"));
            Stream.Null.Write(body);
#endif
            Finish("httpPrepareAndWrite");
            var totalBytes = GC.GetTotalAllocatedBytes(true) - totalAllocated;
            var totalMs = (Stopwatch.GetTimestamp() - totalStarted) * 1000d / Stopwatch.Frequency;
            process.Refresh(); var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            var metrics = J.Object(("stages", measurements), ("parentAllocatedBytes", totalBytes), ("parentElapsedMs", totalMs),
                ("parentCpuMs", cpuMs), ("parentGc0", GC.CollectionCount(0) - gc[0]),
                ("parentGc1", GC.CollectionCount(1) - gc[1]), ("parentGc2", GC.CollectionCount(2) - gc[2]),
                ("reused", reused), ("calculationMs", calculationMs));
            // 以下完整结果合并及诊断读取发生在计量之外，只用于功能核对与证据归档。
#if ISOLATED_WORKER
            var workerSample = _workerWindowLast ?? MystiaStewardCompanion.Save.AggregateModLogService.LastWorkerSample;
            metrics["worker"] = J.Num(workerSample?["requestId"]) == previousWorkerRequest ? null : J.Clone(workerSample);
            metrics["workerPid"] = _businessWorker?.ProcessId;
            using var complete = new MemoryStream(checked((int)body.Length));
            foreach (var segment in body.Segments) complete.Write(segment.Span);
            var bytesForComparison = complete.ToArray();
#else
            metrics["worker"] = null; metrics["workerPid"] = null;
            var bytesForComparison = body;
#endif
            metrics["httpBytes"] = bytesForComparison.Length;
            return (metrics, bytesForComparison);
        }
    }
}

namespace MystiaStewardCompanion.Save
{
    /// <summary>两侧都启用同等级数值诊断；只替换实际磁盘队列，不模拟游戏日志写入或暂停。</summary>
    internal static class AggregateModLogService
    {
        internal static bool Enabled => true;
        internal static JsonObject? LastWorkerSample;
        internal static void AppendSection(string channel, string title, string content)
        {
            if (title == "Worker process window") LastWorkerSample = J.Obj(JsonNode.Parse(content)?["last"]);
        }
    }
}
