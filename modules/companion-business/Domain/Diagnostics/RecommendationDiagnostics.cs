using System.Diagnostics;

namespace MystiaStewardCompanion.Business.Domain.Diagnostics;

/// <summary>固定阶段维度；不得将配方、订单或输入 JSON 扩展成动态诊断键。</summary>
public enum RecommendationDiagnosticStage
{
    CandidateKey, BeamSearch, FoodMaterialization, CacheEncode, CacheDecode, Pairing,
    PlanProjection, CandidateProjection, Selection,
}

/// <summary>同一有界缓存内不同语义层的类别，区分酒水、料理和最终投影复用。</summary>
public enum RecommendationCacheKind { RareResult, RareFood, NormalResult, NormalFood, Beverage, Page }

/// <summary>缓存事实而非失效猜测；Miss 不能直接解释为语义失效，淘汰必须由实际淘汰点报告。</summary>
public enum RecommendationCacheEvent { Hit, Miss, Stored, Evicted, RejectedCapacity, Invalidated }

/// <summary>
/// 可选的纯托管数值接收器。实现只能累加有界统计，不得读取 Unity、保存候选树或同步写盘。
/// 同步范围可能互相嵌套，耗时和线程分配不可跨阶段相加，也不代表进程 GC 的独占原因。
/// </summary>
public interface IRecommendationDiagnosticSink
{
    void Record(RecommendationDiagnosticStage stage, double milliseconds, long allocatedBytes);
    void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes);
}

/// <summary>
/// 纯业务诊断转发。不使用 AsyncLocal，避免执行上下文传播和逐次对象分配；宿主只能在同步
/// 计算段绑定，必须在 await 前释放。未绑定时不读时钟/分配计数，也不构造闭包或日志字符串。
/// </summary>
public static class RecommendationDiagnostics
{
    [ThreadStatic] private static IRecommendationDiagnosticSink? _sink;
    [ThreadStatic] private static long _binding;
    [ThreadStatic] private static long _nextBinding;
    /// <summary>仅用于跳过诊断专用辅助分配；不得据此改变候选、缓存或执行语义。</summary>
    public static bool IsEnabled => _sink != null;

    public static Binding Attach(IRecommendationDiagnosticSink? sink) => new(sink);

    public static Scope Measure(RecommendationDiagnosticStage stage) => _sink is { } sink
        ? new Scope(sink, _binding, stage) : default;

    public static void Cache(RecommendationCacheKind kind, RecommendationCacheEvent outcome, long bytes = 0)
    {
        var sink = _sink;
        if (sink == null) return;
        try { sink.Cache(kind, outcome, bytes); }
        catch { /* 诊断失败不能改变推荐内容、缓存行为或覆盖业务异常。 */ }
    }

    /// <summary>可嵌套绑定；错误线程或已被替换的作用域不能清除另一个宿主的接收器。</summary>
    public readonly struct Binding : IDisposable
    {
        private readonly IRecommendationDiagnosticSink? _previous;
        private readonly long _previousBinding, _currentBinding;
        private readonly int _thread;
        internal Binding(IRecommendationDiagnosticSink? sink)
        {
            _thread = Environment.CurrentManagedThreadId;
            _previous = _sink; _previousBinding = _binding;
            _currentBinding = ++_nextBinding;
            _binding = _currentBinding; _sink = sink;
        }
        public void Dispose()
        {
            if (_thread != Environment.CurrentManagedThreadId || _binding != _currentBinding) return;
            _sink = _previous; _binding = _previousBinding;
        }
    }

    /// <summary>栈上计时作用域；所有权变化或跨线程释放时丢弃，避免错误的线程分配差值。</summary>
    public readonly struct Scope : IDisposable
    {
        private readonly IRecommendationDiagnosticSink? _owner;
        private readonly RecommendationDiagnosticStage _stage;
        private readonly long _bindingId, _started, _allocated;
        private readonly int _thread;
        internal Scope(IRecommendationDiagnosticSink owner, long binding, RecommendationDiagnosticStage stage)
        {
            _owner = owner; _bindingId = binding; _stage = stage;
            _thread = Environment.CurrentManagedThreadId;
            _started = Stopwatch.GetTimestamp(); _allocated = GC.GetAllocatedBytesForCurrentThread();
        }
        public void Dispose()
        {
            if (_owner == null || _thread != Environment.CurrentManagedThreadId
                || !ReferenceEquals(_sink, _owner) || _binding != _bindingId) return;
            try { _owner.Record(_stage, (Stopwatch.GetTimestamp() - _started) * 1000d / Stopwatch.Frequency,
                Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - _allocated)); }
            catch { /* 计时不是执行许可，任何接收器异常均不进入业务控制流。 */ }
        }
    }
}
