using System.Diagnostics;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Domain.Diagnostics;
using MystiaStewardCompanion.LocalApi;

// 链接生产的纯托管诊断，不加载Unity、不强制GC，不用睡眠伪造计时。
var checks = 0;
void Check(bool value, string message) { checks++; if (!value) throw new InvalidOperationException(message); }
for (var i = 0; i < 100; i++) Disabled();
var before = GC.GetAllocatedBytesForCurrentThread();
for (var i = 0; i < 10000; i++) Disabled();
Check(GC.GetAllocatedBytesForCurrentThread() - before == 0, "关闭诊断的热路径不得分配。");
Check(!RecommendationDiagnostics.IsEnabled, "缺省必须不绑定诊断。");
var sink = new Sink();
using (RecommendationDiagnostics.Attach(sink))
{
    using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.Pairing)) { }
    RecommendationDiagnostics.Cache(RecommendationCacheKind.Beverage, RecommendationCacheEvent.Hit, 42);
    Check(sink.Records == 1 && sink.Caches == 1 && sink.Bytes == 42, "同步作用域或缓存类别转发丢失。");
    // ThreadStatic不能传播到工作线程，否则会把线程分配量和另一个请求混在一起。
    Task.Run(Disabled).GetAwaiter().GetResult();
    Check(sink.Records == 1 && sink.Caches == 1, "诊断错误地跨线程传播。");
    var nested = new Sink();
    using (RecommendationDiagnostics.Attach(nested))
        using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CacheDecode)) { }
    using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CacheEncode)) { }
    Check(nested.Records == 1 && sink.Records == 2, "嵌套绑定必须恢复上层所有者。");
}
Check(!RecommendationDiagnostics.IsEnabled, "离开同步请求后必须解绑。");
using (RecommendationDiagnostics.Attach(new Sink { Throw = true }))
{
    using (RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.BeamSearch)) { }
    RecommendationDiagnostics.Cache(RecommendationCacheKind.RareFood, RecommendationCacheEvent.Stored);
}
var staleBinding = RecommendationDiagnostics.Attach(sink);
var staleScope = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.Selection);
staleBinding.Dispose(); staleScope.Dispose();
Check(sink.Records == 2, "解绑后的旧作用域不得污染后来窗口。");

var window = new BusinessLoopDiagnostics(); window.Configure(true);
var snapshot = new JsonObject { ["nightBusinessGeneration"] = 4, ["normalBusiness"] = new JsonObject { ["orders"] = new JsonArray() } };
var orders = (JsonArray)snapshot["normalBusiness"]!["orders"]!;
orders.Add(Order(1)); orders.Add(Order(2));
window.BeginCalculation(10, snapshot);
window.Record(RecommendationDiagnosticStage.BeamSearch, 8, 512);
window.Record(RecommendationDiagnosticStage.BeamSearch, 12, 1024);
window.Cache(RecommendationCacheKind.NormalFood, RecommendationCacheEvent.Hit, 64);
window.Record((RecommendationDiagnosticStage)999, 1, 1);
window.Cache((RecommendationCacheKind)999, RecommendationCacheEvent.Hit, 1);
window.EndCalculation();
// 页面查询在订单计算之后绑定同一个sink；只累计全窗，不能借用订单sequence。
using (RecommendationDiagnostics.Attach(window))
{
    window.Record(RecommendationDiagnosticStage.PlanProjection, 7, 128);
    RecommendationDiagnostics.Cache(RecommendationCacheKind.Page, RecommendationCacheEvent.Hit, 16);
}
window.Complete(false, false, false, 1, 0);
window.BeginCalculation(11, snapshot); window.EndCalculation(); window.Complete(true, false, false, 0, 0);
Check(window.TryDrain(Stopwatch.GetTimestamp(), Stopwatch.Frequency, out var report, force: true), "关闭须可排出不足五秒窗口。");
Check(report.Contains("arrivalSamples: 2; omitted=0") && report.Contains("trace=N-1; lifecycle=1") && report.Contains("trace=N-2; lifecycle=2"),
    "同客不同生命周期不得合并，也不能每轮重复报到单。");
Check(report.Contains("recommendationStage: BeamSearch; count=2; meanMs=10; maxMs=12; allocatedBytes=1536; maxAllocatedBytes=1024")
    && report.Contains("cache: NormalFood; event=Hit; count=1; bytes=64"), "细阶段与缓存类别统计错误。");
Check(report.Contains("calculationStage: sequence=1; stage=BeamSearch; count=2; totalMs=20; maxMs=12; allocatedBytes=1536")
    && report.Contains("calculationCache: sequence=1; kind=NormalFood; event=Hit; count=1"), "代表请求必须保留自身阶段和缓存事实，不能借用整个窗口的最大值。");
Check(report.Contains("recommendationStage: PlanProjection; count=1;") && report.Contains("cache: Page; event=Hit; count=1;")
    && !report.Contains("calculationStage: sequence=1; stage=PlanProjection")
    && !report.Contains("calculationCache: sequence=1; kind=Page"), "页面阶段必须进入总窗但不能污染前一个订单的独立样本。");
Check(report.Contains("forcedFinalWindow: True") && report.Contains("nested stages overlap"), "末窗与嵌套统计边界必须明示。");
orders.Clear(); for (var i = 3; i <= 32; i++) orders.Add(Order(i));
window.BeginCalculation(12, snapshot); window.EndCalculation(); window.Complete(false, true, false, 0, 1);
Check(window.TryDrain(Stopwatch.GetTimestamp(), Stopwatch.Frequency, out report, force: true)
    && report.Contains("arrivalSamples: 16; omitted=14"), "到单样本须严格有界并报告省略数量。");
window.Complete(true, false, false, 0, 0); window.Configure(false); window.Configure(true);
window.Complete(true, false, false, 0, 0);
Check(window.TryDrain(Stopwatch.GetTimestamp(), Stopwatch.Frequency, out report, force: true)
    && report.Contains("discardedIterationsOnDisable: 1"), "停用时丢弃的残窗必须在再次开启后说明。");
// 已解析的冻结输入、同一订单身份与数值sink的热路径不应为每次观测创建集合或闭包。
for (var i = 0; i < 100; i++) ObserveInput();
before = GC.GetAllocatedBytesForCurrentThread();
for (var i = 0; i < 10000; i++) ObserveInput();
var enabledBytes = GC.GetAllocatedBytesForCurrentThread() - before;
Check(enabledBytes == 0, "开启诊断的稳定输入数值热路径不得逐次分配。");
Console.WriteLine($"Recommendation diagnostics: PASS ({checks} checks); disabled hot path 10000 calls allocatedBytes=0");
Console.WriteLine($"BUSINESS-DIAGNOSTICS-HOT-PATH loops=10000; allocatedBytes={enabledBytes}; no-formatting; not-FPS");
void ObserveInput()
{
    window.BeginCalculation(13, snapshot);
    using (RecommendationDiagnostics.Attach(window))
    {
        using var scope = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateKey);
        RecommendationDiagnostics.Cache(RecommendationCacheKind.NormalFood, RecommendationCacheEvent.Hit, 0);
    }
    window.EndCalculation(); window.Complete(true, false, false, 1, 0);
}

static void Disabled()
{
    using var ignored = RecommendationDiagnostics.Measure(RecommendationDiagnosticStage.CandidateKey);
    RecommendationDiagnostics.Cache(RecommendationCacheKind.RareFood, RecommendationCacheEvent.Miss);
}
static JsonObject Order(int id) => new() { ["traceId"] = $"N-{id}", ["orderLifecycleSequence"] = id,
    ["deskCode"] = 0, ["guestId"] = 100, ["guestName"] = "同名不可作为身份", ["firstSeenAtUtc"] = "2026-11-07T10:00:00Z" };
sealed class Sink : IRecommendationDiagnosticSink
{
    internal int Records, Caches; internal long Bytes; internal bool Throw;
    public void Record(RecommendationDiagnosticStage stage, double ms, long bytes) { if (Throw) throw new Exception("probe"); Records++; }
    public void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes) { if (Throw) throw new Exception("probe"); Caches++; Bytes += bytes; }
}
