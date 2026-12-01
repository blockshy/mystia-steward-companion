using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 完整同步 Hook 的主线程观测器。生命周期与 Controller 绑定，而非仅在 Update 调用栈内
/// 临时启用，因此也能看到游戏自己生成订单时触发的捕获回调。只记录有界纯托管数值，
/// 不访问游戏对象、不写文件；由现有五秒日志窗口统一排出。
/// </summary>
internal static class RuntimeHookPerformanceDiagnostics
{
    internal const int MaximumKeys = 64;
    internal const int MaximumDepth = 32;
    internal const int MaximumSlowSamples = 16;
    // 出生回调即使短于慢帧阈值也要能还原。订单样本独占固定容量，不挤走其它 Hook 的慢样本。
    internal const int MaximumOrderSamples = 32;
    [ThreadStatic] private static State? _state;

    internal static void Bind(object owner, Func<int>? readUnityFrame = null)
    {
        if (ReferenceEquals(_state?.Owner, owner)) return;
        _state = new State(owner, readUnityFrame);
    }

    internal static void Clear(object owner)
    {
        if (ReferenceEquals(_state?.Owner, owner)) _state = null;
    }

    internal static void Reset(object owner)
    {
        if (_state is { } state && ReferenceEquals(state.Owner, owner)) _state = new State(owner, state.ReadUnityFrame);
    }

    /// <summary>
    /// 绑定刚刚开始的 Mod Update 间隔。两个 Update 之间发生的原生回调归入前一个入口开始的
    /// 间隔；Unity 自己的 frameCount 另外记录，两种编号在执行顺序变化时不能相互替代。
    /// </summary>
    internal static void BeginInterval(object owner, long generation, long number)
    {
        if (_state is not { } state || !ReferenceEquals(owner, state.Owner)) return;
        state.Generation = generation;
        state.Interval = number;
    }

    /// <summary>只把已经核验的出生编号补到当前栈顶的同类回调。另一个订单、旧代次及未建立身份的回调均保持未知。</summary>
    internal static void RecordOrderBirth(string key, string source, long generation, long lifecycle)
    {
        var state = _state;
        if (state == null || state.Depth == 0 || lifecycle <= 0) return;
        ref var active = ref state.Frames[state.Depth - 1];
        if (active.Key == key && active.OrderSource == source && active.Generation == generation)
            active.Lifecycle = lifecycle;
    }

    /// <summary>固定键；关闭时不读时钟、分配计数、JIT计数或生成闭包。</summary>
    internal static Scope Measure(string key, long businessGeneration = 0, long lifecycleSequence = 0, string? orderSource = null)
    {
        var state = _state;
        if (state == null) return default;
        try
        {
            if (string.IsNullOrEmpty(key) || key.Length > 96 || state.Depth >= MaximumDepth)
            { state.Dropped++; return default; }
            if (!state.Metrics.TryGetValue(key, out var metric))
            {
                if (state.Metrics.Count >= MaximumKeys) { state.Dropped++; return default; }
                metric = new Metric(); state.Metrics.Add(key, metric);
            }
            var index = state.Depth++;
            var sequence = ++state.Sequence;
            // 先完成结构准备，再开始计时；首次被测回调体的编译包含在此时间戳之后。
            state.Frames[index] = new Frame
            {
                Sequence = sequence, Key = key, Metric = metric,
                Generation = businessGeneration, Lifecycle = lifecycleSequence,
                OrderSource = orderSource is { Length: > 96 } ? "source-name-too-long" : orderSource,
                Interval = state.Generation == businessGeneration && businessGeneration > 0 ? state.Interval : 0,
                UnityFrame = orderSource != null && state.OrderCount < MaximumOrderSamples ? state.GetUnityFrame() : -1,
                InsideModWork = state.ModWorkDepth > 0,
                Stamp = RuntimePerformanceDiagnostics.StageStamp.Start(),
                Allocated = GC.GetAllocatedBytesForCurrentThread(),
                ChildrenJitAvailable = true,
            };
            return new Scope(state, index, sequence);
        }
        catch { state.Failures++; state.Depth = 0; return default; }
    }

    /// <summary>
    /// Controller在Update/LateUpdate整个同步范围使用。只做线程本地深度记录，明确哪些Hook
    /// 已包含在主Mod帧时间内；这些范围不能再与Update计时相加。
    /// </summary>
    internal static ModWorkScope EnterModFrameWork()
    {
        var state = _state;
        if (state == null) return default;
        state.ModWorkDepth++;
        return new ModWorkScope(state);
    }

    internal readonly struct ModWorkScope : IDisposable
    {
        private readonly State? _owner;
        internal ModWorkScope(State state) => _owner = state;
        public void Dispose()
        {
            if (_owner != null && ReferenceEquals(_state, _owner) && _owner.ModWorkDepth > 0)
                _owner.ModWorkDepth--;
        }
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly State? _owner;
        private readonly int _index;
        private readonly long _sequence;
        internal Scope(State state, int index, long sequence)
        { _owner = state; _index = index; _sequence = sequence; }

        /// <summary>出生回调建立精确生命周期后补齐关联；不按桌号、内容或名称推测身份。</summary>
        internal void SetLifecycle(long lifecycleSequence)
        {
            if (lifecycleSequence > 0 && IsCurrent()) _owner!.Frames[_index].Lifecycle = lifecycleSequence;
        }

        private bool IsCurrent() => _owner != null && ReferenceEquals(_state, _owner)
            && _index < _owner.Depth && _owner.Frames[_index].Sequence == _sequence;

        public void Dispose()
        {
            if (!IsCurrent()) return;
            var state = _owner!;
            // 错序释放无法可靠扣除嵌套时间，废弃当前栈并显式计数；绝不让诊断异常影响原方法。
            if (_index != state.Depth - 1) { state.Failures++; state.Depth = 0; return; }
            try
            {
                var frame = state.Frames[_index];
                var jit = frame.Stamp.ReadJitDelta();
                var allocated = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - frame.Allocated);
                var endTick = Stopwatch.GetTimestamp();
                var elapsed = (endTick - frame.Stamp.Timestamp) * 1000d / Stopwatch.Frequency;
                state.Depth--;
                state.Frames[_index] = default;
                var exclusiveMs = Math.Max(0, elapsed - frame.ChildrenMs);
                var exclusiveBytes = Math.Max(0, allocated - frame.ChildrenBytes);
                var exclusiveJitAvailable = jit.Available && frame.ChildrenJitAvailable;
                var exclusiveJitMs = exclusiveJitAvailable ? Math.Max(0, jit.Milliseconds - frame.ChildrenJitMs) : 0;
                if (state.Depth > 0)
                {
                    ref var parent = ref state.Frames[state.Depth - 1];
                    parent.ChildrenMs += elapsed; parent.ChildrenBytes += allocated;
                    parent.ChildrenJitMs += jit.Milliseconds;
                    parent.ChildrenJitAvailable &= jit.Available;
                }
                else
                {
                    state.RootCalls++; state.RootMs += elapsed; state.RootBytes += allocated;
                    if (frame.InsideModWork) state.InsideModMs += elapsed;
                    else { state.OutsideModMs += elapsed; state.OutsideModCalls++; }
                }
                var metric = frame.Metric!;
                metric.Count++; metric.TotalMs += elapsed; metric.ExclusiveMs += exclusiveMs;
                metric.Allocated += allocated; metric.ExclusiveBytes += exclusiveBytes;
                metric.Generation = frame.Generation; metric.Lifecycle = frame.Lifecycle;
                if (elapsed >= metric.MaxMs)
                {
                    metric.MaxMs = elapsed; metric.JitAtMaxAvailable = jit.Available;
                    metric.JitAtMaxMs = jit.Milliseconds; metric.BytesAtMax = allocated;
                    metric.MaxGeneration = frame.Generation; metric.MaxLifecycle = frame.Lifecycle;
                }
                if (jit.Available)
                { metric.JitSamples++; metric.JitMs += jit.Milliseconds; metric.JitMethods += jit.Methods; }
                else metric.JitUnavailable++;
                if (exclusiveJitAvailable) { metric.ExclusiveJitSamples++; metric.ExclusiveJitMs += exclusiveJitMs; }
                if (frame.OrderSource != null)
                {
                    if (state.OrderCount < MaximumOrderSamples)
                    {
                        // 使用入栈时保存的代次和帧号；重入或跨代完成时不能把旧回调挂到新订单上。
                        var exitInterval = state.Generation == frame.Generation && frame.Generation > 0 ? state.Interval : 0;
                        state.Orders[state.OrderCount++] = new OrderSample(frame.Key!, frame.OrderSource, frame.Generation,
                            frame.Lifecycle, frame.Interval, exitInterval, frame.UnityFrame, state.GetUnityFrame(),
                            frame.Stamp.Timestamp, endTick, elapsed, jit.Available, jit.Milliseconds, allocated, frame.InsideModWork);
                    }
                    else state.OmittedOrders++;
                }
                if (elapsed >= 2)
                {
                    metric.Slow++;
                    var sample = new SlowSample(frame.Key!, frame.Generation, frame.Lifecycle, elapsed,
                        allocated, jit.Available, jit.Milliseconds, frame.InsideModWork, _index);
                    if (state.SlowCount < MaximumSlowSamples) state.Samples[state.SlowCount++] = sample;
                    else state.OmittedSlowSamples++;
                }
            }
            catch { state.Failures++; state.Depth = 0; }
        }
    }

    /// <summary>在生产线程复制本窗口的有界数值；队列消费者自行排序、生成文本，不持有 Controller 或 Unity 委托。</summary>
    internal static bool TryDrain(object owner, out FrozenWindow report)
    {
        report = null!;
        var state = _state;
        if (state == null || !ReferenceEquals(state.Owner, owner) || state.Depth != 0) return false;
        if (state.RootCalls == 0 && state.Dropped == 0 && state.Failures == 0) return false;
        report = new FrozenWindow(state);
        return true;
    }

    private readonly record struct Totals(long RootCalls, double RootMs, long RootBytes, double InsideModMs,
        double OutsideModMs, long OutsideModCalls, long Dropped, long Failures, long OmittedSlowSamples, int OmittedOrders);

    internal sealed class FrozenWindow : IFrozenPerformanceReport
    {
        private readonly Totals _summary;
        private readonly List<KeyValuePair<string, Metric>> _metrics;
        private readonly SlowSample[] _samples;
        private readonly OrderSample[] _orders;

        internal FrozenWindow(State state)
        {
            _summary = new(state.RootCalls, state.RootMs, state.RootBytes, state.InsideModMs, state.OutsideModMs,
                state.OutsideModCalls, state.Dropped, state.Failures, state.OmittedSlowSamples, state.OmittedOrders);
            _metrics = new(state.Metrics.Count);
            foreach (var (key, value) in state.Metrics)
            {
                if (value.Count == 0) continue;
                _metrics.Add(new(key, value.Copy()));
                value.Clear();
            }
            _samples = state.Samples[..state.SlowCount];
            _orders = state.Orders[..state.OrderCount];
            Array.Clear(state.Samples, 0, state.SlowCount);
            Array.Clear(state.Orders, 0, state.OrderCount);
            state.OrderCount = state.OmittedOrders = state.SlowCount = 0;
            state.RootCalls = state.RootBytes = state.OutsideModCalls = state.Dropped = state.Failures = state.OmittedSlowSamples = 0;
            state.RootMs = state.InsideModMs = state.OutsideModMs = 0;
        }

        // 钩子名和来源取自注册的游戏回调；保守覆盖数值、数组、引用及标签。
        public long RetainedBytes => 1024L + _metrics.Capacity * 512L + _samples.Length * 288L + _orders.Length * 640L;

        public string Format()
        {
            var builder = new StringBuilder("marker: MSC-HOOK-WINDOW v1\n");
            builder.Append("scope: synchronous main-thread callbacks; exclusive subtracts child hooks; outsideMod excludes Update/LateUpdate; not GPU/FPS\n")
                .Append("outermostCalls: ").Append(_summary.RootCalls).Append("; totalMs=").Append(Number(_summary.RootMs))
                .Append("; allocatedBytes=").Append(_summary.RootBytes).Append("; insideModMs=").Append(Number(_summary.InsideModMs))
                .Append("; outsideModMs=").Append(Number(_summary.OutsideModMs)).Append("; outsideModCalls=").Append(_summary.OutsideModCalls)
                .Append("; dropped=").Append(_summary.Dropped).Append("; scopeFailures=").Append(_summary.Failures)
                .Append("; omittedSlowSamples=").Append(_summary.OmittedSlowSamples);
            foreach (var pair in _metrics.OrderBy(item => item.Key, StringComparer.Ordinal))
            {
                var metric = pair.Value;
                if (metric.Count == 0) continue;
                builder.Append("\nhook: ").Append(pair.Key).Append("; count=").Append(metric.Count)
                    .Append("; meanMs=").Append(Number(metric.TotalMs / metric.Count)).Append("; maxMs=").Append(Number(metric.MaxMs))
                    .Append("; inclusiveMs=").Append(Number(metric.TotalMs)).Append("; exclusiveMs=").Append(Number(metric.ExclusiveMs))
                    .Append("; allocatedBytes=").Append(metric.Allocated).Append("; exclusiveBytes=").Append(metric.ExclusiveBytes)
                    .Append("; slow2Ms=").Append(metric.Slow).Append("; jitSamples=").Append(metric.JitSamples)
                    .Append("; jitUnavailable=").Append(metric.JitUnavailable).Append("; jitMs=").Append(Number(metric.JitMs))
                    .Append("; jitMethods=").Append(metric.JitMethods).Append("; exclusiveJitSamples=").Append(metric.ExclusiveJitSamples)
                    .Append("; exclusiveJitMs=").Append(Number(metric.ExclusiveJitMs)).Append("; jitAtMaxAvailable=").Append(metric.JitAtMaxAvailable)
                    .Append("; jitAtMaxMs=").Append(Number(metric.JitAtMaxMs)).Append("; bytesAtMax=").Append(metric.BytesAtMax)
                    .Append("; maxGeneration=").Append(metric.MaxGeneration).Append("; maxLifecycle=").Append(metric.MaxLifecycle)
                    .Append("; lastGeneration=").Append(metric.Generation).Append("; lastLifecycle=").Append(metric.Lifecycle);
            }
            for (var index = 0; index < _samples.Length; index++)
            {
                var sample = _samples[index];
                builder.Append("\nhookSample: ").Append(sample.Key).Append("; generation=").Append(sample.Generation)
                    .Append("; lifecycle=").Append(sample.Lifecycle).Append("; wallMs=").Append(Number(sample.Milliseconds))
                    .Append("; allocatedBytes=").Append(sample.Bytes).Append("; jitAvailable=").Append(sample.JitAvailable)
                    .Append("; jitMs=").Append(Number(sample.JitMs)).Append("; insideMod=").Append(sample.InsideMod)
                    .Append("; nestedDepth=").Append(sample.Depth);
            }
            if (_orders.Length > 0)
            {
                builder.Append("\norderHookClock: stopwatchHz=").Append(Stopwatch.Frequency)
                    .Append("; omitted=").Append(_summary.OmittedOrders);
                for (var index = 0; index < _orders.Length; index++)
                {
                    var order = _orders[index];
                    builder.Append("\norderHook: ").Append(order.Key).Append("; source=").Append(order.Source)
                        .Append("; generation=").Append(order.Generation).Append("; lifecycle=").Append(order.Lifecycle)
                        .Append("; intervalFrame=").Append(FrameNumber(order.Interval)).Append("; exitIntervalFrame=").Append(FrameNumber(order.ExitInterval))
                        .Append("; unityFrame=").Append(FrameNumber(order.UnityFrame, 0)).Append("; exitUnityFrame=").Append(FrameNumber(order.ExitUnityFrame, 0))
                        .Append("; enterTicks=").Append(order.StartTick).Append("; exitTicks=").Append(order.EndTick)
                        .Append("; wallMs=").Append(Number(order.WallMs)).Append("; jitMs=").Append(order.JitAvailable ? Number(order.JitMs) : "na")
                        .Append("; allocatedBytes=").Append(order.Bytes).Append("; insideMod=").Append(order.InsideMod);
                }
            }
            return builder.ToString();
        }
    }

    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string FrameNumber(long value, int minimum = 1) =>
        value >= minimum ? value.ToString(CultureInfo.InvariantCulture) : "na";
    internal sealed class State
    {
        internal State(object owner, Func<int>? readUnityFrame) { Owner = owner; ReadUnityFrame = readUnityFrame; }
        internal readonly object Owner;
        internal readonly Func<int>? ReadUnityFrame;
        // State 只在绑定它的 Unity 主线程可见；即使原生帧计数器不可读，也应继续执行订单回调。
        internal int GetUnityFrame()
        {
            try { return ReadUnityFrame?.Invoke() ?? -1; }
            catch { return -1; }
        }
        internal readonly Dictionary<string, Metric> Metrics = new(StringComparer.Ordinal);
        internal readonly Frame[] Frames = new Frame[MaximumDepth];
        internal readonly SlowSample[] Samples = new SlowSample[MaximumSlowSamples];
        internal readonly OrderSample[] Orders = new OrderSample[MaximumOrderSamples];
        internal int OrderCount, OmittedOrders;
        internal long Generation, Interval;
        internal int Depth, ModWorkDepth, SlowCount;
        internal long Sequence, RootCalls, RootBytes, OutsideModCalls, Dropped, Failures, OmittedSlowSamples;
        internal double RootMs, InsideModMs, OutsideModMs;
    }
    internal struct Frame
    {
        internal long Sequence, Generation, Lifecycle, Allocated, ChildrenBytes;
        internal string? Key;
        internal string? OrderSource;
        internal long Interval;
        internal int UnityFrame;
        internal Metric? Metric;
        internal RuntimePerformanceDiagnostics.StageStamp Stamp;
        internal double ChildrenMs, ChildrenJitMs;
        internal bool InsideModWork, ChildrenJitAvailable;
    }
    internal readonly record struct SlowSample(string Key, long Generation, long Lifecycle, double Milliseconds,
        long Bytes, bool JitAvailable, double JitMs, bool InsideMod, int Depth);
    internal readonly record struct OrderSample(string Key, string Source, long Generation, long Lifecycle,
        long Interval, long ExitInterval, int UnityFrame, int ExitUnityFrame, long StartTick, long EndTick,
        double WallMs, bool JitAvailable, double JitMs, long Bytes, bool InsideMod);
    internal sealed class Metric
    {
        internal long Count, Allocated, ExclusiveBytes, Slow, JitSamples, JitUnavailable, JitMethods,
            ExclusiveJitSamples, BytesAtMax, Generation, Lifecycle, MaxGeneration, MaxLifecycle;
        internal double TotalMs, ExclusiveMs, MaxMs, JitMs, ExclusiveJitMs, JitAtMaxMs;
        internal bool JitAtMaxAvailable;
        // Metric 仅含数值，复制后即可清零并复用主线程计数器。
        internal Metric Copy() => (Metric)MemberwiseClone();
        internal void Clear()
        {
            Count = Allocated = ExclusiveBytes = Slow = JitSamples = JitUnavailable = JitMethods = ExclusiveJitSamples =
                BytesAtMax = Generation = Lifecycle = MaxGeneration = MaxLifecycle = 0;
            TotalMs = ExclusiveMs = MaxMs = JitMs = ExclusiveJitMs = JitAtMaxMs = 0; JitAtMaxAvailable = false;
        }
    }
}
