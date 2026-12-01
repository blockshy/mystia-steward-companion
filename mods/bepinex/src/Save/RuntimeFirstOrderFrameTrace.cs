using System.Globalization;
using System.Text;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 首普客、首稀客和首个已登记的自动锅次共用一个主线程环。每帧只更新预分配的数值槽，
/// 事件本身仅标记帧号。窗口结束后复制已完成的纯托管数据，再由日志消费线程格式化。
/// </summary>
internal sealed class RuntimeFirstOrderFrameTrace
{
    private const int Capacity = 1024; // 165 Hz 时四秒约 660 帧；更高刷新率按明确帧数上限截取。
    private const int HalfCapacity = Capacity / 2;
    private const int PeakFrames = 8;
    private readonly Frame[] _frames = new Frame[Capacity];
    private readonly Cost[,] _costs = new Cost[Capacity, (int)Stage.Count];
    private readonly Trigger[] _triggers = new Trigger[3];
    // 环和三个不可变报告的储存均在日志启用时准备。封存只复制到本代预留槽，避免首次
    // 报告在玩家仍进行经营时申请大的帧数组；交给消费者的槽永不复用。
    private readonly BatchStorage?[] _reserved = { new(), new(), new() };
    private long _generation, _ordinal, _frequency;
    private bool _running;
    private int _completed;

    internal bool Collecting => _running && _completed < _triggers.Length;

    // 声明顺序也是日志列名顺序。总量、外层业务阶段、嵌套细项各有独立列；
    // 只有 FormatDetail 中显式列出的互斥项能从总量中扣减。
    internal enum Stage
    {
        Update, LateUpdate, Capture, OrderCommands, PublishFromUpdate, Focus, CookerHighlight,
        FirstSeen, NormalPatience, RarePatience, SnapshotSignature, Serialize,
        NormalCook, RareCook, Precheck, Validate, Commit, SetCook, Register,
        CookerGrid, CookerMask, NormalRefresh, RareRefresh, RuntimeFacts, NormalType, NormalIdentity,
        NormalGuest, NormalRequest, NormalState, SeatHighlight, OrderHighlight,
        NormalLoad, FirstSeenProject, FirstSeenTrace, NormalFinance, NormalService, NormalWait,
        FocusCompose, FocusApply, FocusTick,
        OrderSource, OrderClone, OrderGeometry, OrderActivate, NormalLookup, NormalBeverage, DeliveryCommit, CookResult, Count
    }

    internal struct Cost
    {
        public int Calls;
        public double Wall, Jit;
        public long Bytes;
        public void Add(double wall, double jit, long bytes)
        {
            Calls++;
            Wall += wall;
            Jit += jit; // 任一调用未观测 JIT，合计保持 NaN，禁止把未知编译写成零。
            Bytes = bytes < 0 || Bytes < 0 ? -1 : Bytes + bytes;
        }
    }

    internal struct Frame
    {
        public long Id, Timestamp;
        public double GapMs;
        public Cost Update, Late;
        public long SnapshotUtcTicks;
        public string? SnapshotSignature;
        public int Published;
    }

    internal struct Trigger
    {
        public bool Seen, Emitted, Normal;
        public long Ordinal, Timestamp, Lifecycle;
        public string? Trace;
    }

    private static int Slot(long ordinal) => (int)((ordinal - 1) % Capacity);

    /// <summary>在 Update 入口结束上一帧的间隔；暂停或换代只能封存已有数据，不连接两次营业。</summary>
    internal void Begin(long id, long timestamp, long frequency, long generation, bool active, Action<Batch> enqueue)
    {
        if (generation != _generation || !active || id <= 0 || frequency <= 0
            || (_running && (_frequency != frequency || timestamp < _frames[Slot(_ordinal)].Timestamp || id <= _frames[Slot(_ordinal)].Id)))
        {
            Finish(enqueue);
            if (_generation != generation)
            {
                Array.Clear(_triggers, 0, _triggers.Length);
                _completed = 0;
                _generation = generation;
                _ordinal = 0;
                for (var i = 0; i < _reserved.Length; i++) _reserved[i] ??= new BatchStorage();
            }
        }
        if (!active || id <= 0 || frequency <= 0 || generation <= 0 || _completed == _triggers.Length) return;
        _frequency = frequency;
        if (_running)
        {
            ref var prior = ref _frames[Slot(_ordinal)];
            prior.GapMs = (timestamp - prior.Timestamp) * 1000d / frequency;
            for (var index = 0; index < _triggers.Length; index++)
            {
                ref var target = ref _triggers[index];
                if (target.Seen && !target.Emitted &&
                    (timestamp - target.Timestamp >= 2d * frequency || _ordinal - target.Ordinal >= HalfCapacity - 1))
                    Emit(index, enqueue, interrupted: false);
            }
            if (_completed == _triggers.Length) { _running = false; return; }
        }
        _running = true;
        var slot = Slot(++_ordinal);
        _frames[slot] = new Frame { Id = id, Timestamp = timestamp, GapMs = double.NaN };
        Array.Clear(_costs, slot * (int)Stage.Count, (int)Stage.Count);
    }

    /// <summary>末帧间隔须等下一个有效 Update 才知道；提前封存时以 na 表示。</summary>
    internal void Finish(Action<Batch> enqueue)
    {
        if (!_running) return;
        for (var i = 0; i < _triggers.Length; i++)
            if (_triggers[i].Seen && !_triggers[i].Emitted) Emit(i, enqueue, interrupted: true);
        _running = false;
        _ordinal = 0;
    }

    /// <summary>事件与日志身份来自既有采集值或已登记锅次的准确绑定，不查询游戏。</summary>
    internal void Observe(long generation, long lifecycle, bool normal, string? trace, bool cooked = false)
    {
        if (!Collecting || generation != _generation || lifecycle <= 0) return;
        ref var trigger = ref _triggers[cooked ? 2 : normal ? 0 : 1];
        if (trigger.Seen) return;
        trigger = new Trigger { Seen = true, Normal = normal, Ordinal = _ordinal, Timestamp = _frames[Slot(_ordinal)].Timestamp,
            Lifecycle = lifecycle, Trace = trace?.Length <= 96 ? trace : null };
    }

    internal void Published(long utcTicks, string signature)
    {
        if (!Collecting) return;
        ref var frame = ref _frames[Slot(_ordinal)];
        frame.Published++;
        frame.SnapshotUtcTicks = utcTicks;
        frame.SnapshotSignature = signature.Length <= 128 ? signature : null;
    }

    internal void Record(Stage stage, double wall, double jit, long bytes)
    {
        if (!Collecting) return;
        var slot = Slot(_ordinal);
        if (stage == Stage.Update) _frames[slot].Update.Add(wall, jit, bytes);
        else if (stage == Stage.LateUpdate) _frames[slot].Late.Add(wall, jit, bytes);
        else _costs[slot, (int)stage].Add(wall, jit, bytes);
    }

    // 从连续两秒的前后帧复制帧概要。明细固定保留正中前后各两帧和 Mod 耗时最高的八帧，
    // 既能展开首帧与紧接的发布，也能看到稍后出现的高亮、开锅，避免高刷新率下刷爆日志。
    private void Emit(int kind, Action<Batch> enqueue, bool interrupted)
    {
        ref var trigger = ref _triggers[kind];
        trigger.Emitted = true;
        _completed++;
        var first = Math.Max(1L, Math.Max(_ordinal - Capacity + 1, trigger.Ordinal - HalfCapacity));
        while (first < trigger.Ordinal && trigger.Timestamp - _frames[Slot(first)].Timestamp > 2d * _frequency) first++;
        var count = checked((int)(_ordinal - first + 1));
        var storage = _reserved[kind]!;
        _reserved[kind] = null;
        var frames = storage.Frames;
        Span<int> peakIndices = stackalloc int[PeakFrames];
        peakIndices.Fill(-1);
        for (var i = 0; i < count; i++)
        {
            frames[i] = _frames[Slot(first + i)];
            var cost = frames[i].Update.Wall + frames[i].Late.Wall;
            for (var j = 0; j < peakIndices.Length; j++)
            {
                var old = peakIndices[j];
                if (old >= 0 && frames[old].Update.Wall + frames[old].Late.Wall >= cost) continue;
                for (var k = peakIndices.Length - 1; k > j; k--) peakIndices[k] = peakIndices[k - 1];
                peakIndices[j] = i;
                break;
            }
        }
        var details = storage.Details;
        var indices = storage.Indices;
        var selected = 0;
        for (var i = 0; i < count; i++)
        {
            if (Math.Abs(first + i - trigger.Ordinal) > 2)
            {
                var peak = false;
                foreach (var index in peakIndices)
                    if (index == i) { peak = true; break; }
                if (!peak) continue;
            }
            indices[selected] = i;
            var slot = Slot(first + i);
            for (var j = 0; j < (int)Stage.Count; j++) details[selected, j] = _costs[slot, j];
            selected++;
        }
        var center = (int)(trigger.Ordinal - first);
        storage.Report.Seal(kind, _generation, _frequency, trigger, interrupted, count, center, selected);
        enqueue(storage.Report);
    }

    /// <summary>仅生产者可写的未封存槽。移交时从预留表摘除，消费者拿到的 Batch 没有数组访问入口。</summary>
    private sealed class BatchStorage
    {
        internal readonly Frame[] Frames = new Frame[Capacity];
        internal readonly Cost[,] Details = new Cost[PeakFrames + 5, (int)Stage.Count];
        internal readonly int[] Indices = new int[PeakFrames + 5];
        internal readonly Batch Report;
        internal BatchStorage() => Report = new Batch(Frames, Details, Indices);
    }

    /// <summary>固定上界的不可变报告；私有数组由生产者独占移交，后台只渲染，不持有场景、委托或 Mod 实例。</summary>
    internal sealed class Batch : IFrozenPerformanceReport
    {
        private int _kind, _center, _selected, _count;
        private long _generation, _frequency;
        private Trigger _trigger;
        private bool _interrupted;
        private readonly Frame[] Frames;
        private readonly Cost[,] Details;
        private readonly int[] Indices;
        internal Batch(Frame[] frames, Cost[,] details, int[] indices) => (Frames, Details, Indices) = (frames, details, indices);
        public long RetainedBytes => 2048L + Frames.Length * 144L + _count * 304L + Details.Length * 40L;

        internal void Seal(int kind, long generation, long frequency, Trigger trigger, bool interrupted,
            int count, int center, int selected)
        {
            if (_count > 0) throw new InvalidOperationException("诊断报告已封存。");
            _kind = kind; _generation = generation; _frequency = frequency; _trigger = trigger;
            _interrupted = interrupted; _center = center; _selected = selected; _count = count;
        }

        public string Format()
        {
            var text = new StringBuilder();
            text.Append("marker: MSC-FIRST-ORDER-FRAMES v1\nevent: ").Append(_kind == 2 ? "first-cook" : _kind == 0 ? "first-normal" : "first-rare")
                .Append("; generation=").Append(_generation).Append("; kind=").Append(_trigger.Normal ? "normal" : "rare")
                .Append("; lifecycle=").Append(_trigger.Lifecycle).Append("; trace=").Append(_trigger.Trace ?? "unknown")
                .Append("; frame=").Append(Frames[_center].Id).Append("; interrupted=").Append(_interrupted)
                .Append("; frames=").Append(_count).Append("; before=").Append(_center).Append("; after=").Append(_count - _center - 1)
                .Append("\ncolumns: frame,offsetMs,gapMs,updateMs,jitMs,bytes,lateMs,jitMs,bytes; na=unobserved; target=+/-2s capped at 512 each side")
                .Append("\ndetails: center+/-2 and top8 Update+Late; detail=stage:calls/wallMs/jitMs/bytes; nested; otherUpdate subtracts only Capture,OrderCommands,PublishFromUpdate,Focus");
            // 只在消费者线程从已封存数据统计，主线程不为首秒另开窗口或累计一套计数。
            if (_kind == 0) AppendFirstSecond(text);
            var selected = 0;
            for (var i = 0; i < _count; i++)
            {
                ref var frame = ref Frames[i];
                text.Append("\nframe: ").Append(frame.Id).Append(',').Append(N((frame.Timestamp - _trigger.Timestamp) * 1000d / _frequency))
                    .Append(',').Append(N(frame.GapMs));
                AppendTotal(text, frame.Update);
                AppendTotal(text, frame.Late);
                if (frame.Published > 0)
                    text.Append("; published=").Append(frame.Published).Append("; lastSnapshotUtcTicks=").Append(frame.SnapshotUtcTicks)
                        .Append("; lastSignature=").Append(frame.SnapshotSignature);
                if (selected >= _selected || Indices[selected] != i) continue;
                var other = frame.Update;
                for (var j = 2; j < (int)Stage.Count; j++)
                {
                    var cost = Details[selected, j];
                    if (cost.Calls == 0) continue;
                    var stage = (Stage)j;
                    text.Append("; ").Append(stage).Append('=').Append(cost.Calls).Append('/').Append(N(cost.Wall))
                        .Append('/').Append(N(cost.Jit)).Append('/').Append(cost.Bytes < 0 ? "na" : cost.Bytes.ToString(CultureInfo.InvariantCulture));
                    if (stage is Stage.OrderCommands or Stage.Capture or Stage.PublishFromUpdate or Stage.Focus)
                    {
                        other.Wall -= cost.Wall;
                        other.Jit -= cost.Jit;
                        other.Bytes = other.Bytes < 0 || cost.Bytes < 0 ? -1 : other.Bytes - cost.Bytes;
                    }
                }
                text.Append("; otherUpdate");
                AppendTotal(text, other);
                selected++;
            }
            return text.ToString();
        }

        /// <summary>
        /// 按帧起点选取首普客观察后的第一秒，跨越一秒边界的最后一整帧计入一次。
        /// 复测时同时观察最长帧、长帧数和主线程总成本，避免把热点移到邻帧误判为优化。
        /// 高刷新率触及容量或提前收店时保留实际覆盖时间。缺少 Update、LateUpdate 或 JIT
        /// 的样本仍可用于帧间隔，但相应的不完整累计显示 na，不用零值填补。
        /// </summary>
        private void AppendFirstSecond(StringBuilder text)
        {
            int measured = 0, over12 = 0, over16 = 0;
            long worstFrame = 0;
            double covered = 0, worst = 0, mod = 0, jit = 0;
            bool complete = false;
            for (var i = _center; i < _count; i++)
            {
                ref var frame = ref Frames[i];
                var offset = frame.Timestamp - _trigger.Timestamp;
                if (offset >= _frequency) break;
                if (!double.IsFinite(frame.GapMs)) break;
                measured++;
                covered += frame.GapMs;
                if (frame.GapMs > 12) over12++;
                if (frame.GapMs > 16) over16++;
                if (measured == 1 || frame.GapMs > worst)
                {
                    worst = frame.GapMs;
                    worstFrame = frame.Id;
                }
                var observed = frame.Update.Calls != 0 && frame.Late.Calls != 0;
                mod += observed ? frame.Update.Wall + frame.Late.Wall : double.NaN;
                jit += observed ? frame.Update.Jit + frame.Late.Jit : double.NaN;
                // 只有采样跨度实际到达一秒才标为完整。最后一个槽的 Gap 也可能已被下次 Begin 关闭。
                complete = frame.GapMs >= (_frequency - offset) * 1000d / _frequency;
            }
            text.Append("\nfirstSecond: complete=").Append(complete).Append("; frames=").Append(measured)
                .Append("; coveredMs=").Append(N(covered)).Append("; over12Ms=").Append(over12)
                .Append("; over16Ms=").Append(over16).Append("; worstMs=").Append(N(measured == 0 ? double.NaN : worst))
                .Append("; worstFrame=").Append(measured == 0 ? "na" : worstFrame.ToString(CultureInfo.InvariantCulture))
                .Append("; modMs=").Append(N(measured == 0 ? double.NaN : mod))
                .Append("; jitMs=").Append(N(measured == 0 ? double.NaN : jit));
        }

        private static void AppendTotal(StringBuilder text, Cost value)
        {
            if (value.Calls == 0) { text.Append(",na,na,na"); return; }
            text.Append(',').Append(N(value.Wall)).Append(',').Append(N(value.Jit)).Append(',')
                .Append(value.Bytes < 0 ? "na" : value.Bytes.ToString(CultureInfo.InvariantCulture));
        }

        private static string N(double value) => double.IsFinite(value) ? value.ToString("0.###", CultureInfo.InvariantCulture) : "na";
    }
}
