using System.Text;
using System.Collections.Concurrent;
using BepInEx;
using BepInEx.Logging;
using MystiaStewardCompanion.Core;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// Optional aggregate log sink used for troubleshooting sessions.
/// </summary>
/// <remarks>
/// The listener intentionally captures all BepInEx log sources while enabled, not only this plugin's
/// source, because many runtime issues surface as Unity or BepInEx messages. All failures are swallowed:
/// diagnostics must never affect gameplay, automation, or the local API.
/// </remarks>
internal static class AggregateModLogService
{
    public const long MaxFileBytes = 10L * 1024L * 1024L;
    public const int DefaultMaxFileCount = 30;
    public const int MinFileCount = 1;
    public const int MaxFileCountLimit = 30;

    private static readonly object SyncRoot = new();
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly TimeSpan AutomationRepeatSummaryInterval = TimeSpan.FromSeconds(30);
    private const int AutomationRepeatSummaryCount = 25;

    private static AggregateLogListener? _listener;
    private static StreamWriter? _writer;
    // 路径只在 Configure 中解析并在启用 writer 前赋值。读取“日志是否开启”不应触发
    // BepInEx 启动路径初始化；否则尚未配置的诊断功能会阻断隔离 API 宿主和早期读取。
    private static string _path = "";
    private static int _maxFileCount = DefaultMaxFileCount;
    private static long _currentBytes;
    private static bool _enabled;
    private static string _lastAutomationKey = "";
    private static string _lastAutomationContext = "";
    private static string _lastAutomationMessage = "";
    private static int _lastAutomationRepeatCount;
    private static int _lastAutomationReportedCount;
    private static DateTimeOffset _lastAutomationFirstAt = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastAutomationLastAt = DateTimeOffset.MinValue;
    private static string _pendingWriterRecoveryReason = "";

    // 所有高频入口共用有界队列。普通事件、自动化和性能窗口都不得在 Unity 调用
    // 线程等待磁盘、文件健康检查或轮换锁；关闭/重配/显式导出才允许等待排空。
    // 保留既有容量，单条超大记录整条拒绝并明确报告，不能截断成看似完整的 JSON。
    internal const int MaximumDeferredSections = 128;
    internal const long MaximumDeferredBytes = 2L * 1024L * 1024L;
    private static int _deferredWorkerScheduled;
    private static long _writerGeneration;
    private static LogSession? _session;
    [ThreadStatic] private static int _producerDepth;
    [ThreadStatic] private static LogSession? _producerSession;

    private enum RecordKind { Section, Automation, Event, Facts }

    /// <summary>队列中只有托管不可变值；绝不保存 LogEventArgs、Unity 对象或订单上下文引用。</summary>
    private sealed record LogRecord(RecordKind Kind, DateTimeOffset CapturedAt, int ProducerThread,
        string Name, string Context, string Content, long ReservedBytes, DiagnosticFact[]? Facts = null,
        IFrozenPerformanceReport? PerformanceReport = null);

    /// <summary>
    /// 可跨线程传递的封闭诊断值类型；构造时复制集合，只允许字符串、整数与布尔值。
    /// 不接受 object、游戏实例或延迟求值委托，因此后台格式化不会触碰 Unity/IL2CPP。
    /// </summary>
    internal readonly struct DiagnosticFact
    {
        private readonly string _key;
        private readonly string? _text;
        private readonly long _number;
        private readonly byte _kind;
        private readonly string[]? _tags;
        private readonly int[]? _ids;
        private DiagnosticFact(string key, string? text = null, long number = 0, byte kind = 0,
            string[]? tags = null, int[]? ids = null)
            => (_key, _text, _number, _kind, _tags, _ids) = (key, text, number, kind, tags, ids);
        internal static DiagnosticFact Text(string key, string? value) => new(key, value ?? "");
        internal static DiagnosticFact Number(string key, long value) => new(key, number: value, kind: 1);
        internal static DiagnosticFact Flag(string key, bool value) => new(key, number: value ? 1 : 0, kind: 2);
        // 诊断自身不能为异常集合无界分配；保留一个超限哨兵，入队时整条拒绝并记损失，
        // 不能把被截短的标签/加料伪装成完整执行事实。
        internal static DiagnosticFact Tags(string key, IEnumerable<string>? value)
            => new(key, kind: 3, tags: (value ?? Array.Empty<string>()).Take(257).ToArray());
        internal static DiagnosticFact Ids(string key, IEnumerable<int>? value)
            => new(key, kind: 4, ids: (value ?? Array.Empty<int>()).Take(257).ToArray());
        internal long Bytes => (_tags?.Length > 256 || _ids?.Length > 256) ? MaximumDeferredBytes + 1 : 64L + 2L * (_key?.Length ?? 0) + 2L * (_text?.Length ?? 0)
            + (_tags?.Sum(tag => 16L + 2L * (tag?.Length ?? 0)) ?? 0) + 4L * (_ids?.Length ?? 0);
        internal bool Same(in DiagnosticFact other) => _key == other._key && _kind == other._kind
            && _text == other._text && _number == other._number
            && (_tags == null ? other._tags == null : other._tags != null && _tags.SequenceEqual(other._tags))
            && (_ids == null ? other._ids == null : other._ids != null && _ids.SequenceEqual(other._ids));
        internal void AppendTo(StringBuilder builder)
        {
            builder.Append(_key).Append(": ");
            switch (_kind)
            {
                case 1: builder.Append(_number.ToString(System.Globalization.CultureInfo.InvariantCulture)); break;
                case 2: builder.Append(_number != 0 ? "True" : "False"); break;
                // 文本格式沿用既有请求日志，便于旧分析器继续读取；规范化只在消费者执行。
                case 3:
                    var tags = _tags!.Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).Distinct(StringComparer.Ordinal).ToArray();
                    builder.Append(tags.Length == 0 ? "(none)" : string.Join("、", tags)); break;
                case 4:
                    var ids = _ids!.Where(id => id >= 0).ToArray();
                    builder.Append(ids.Length == 0 ? "(none)" : string.Join(",", ids)); break;
                default: builder.Append(_text); break;
            }
            builder.AppendLine();
        }
    }

    // 合并表属于消费者，受条目数与保留字节双重上限约束；与排队的 2 MiB 预算独立核算。
    private const int MaximumFactKeys = 64;
    private const long MaximumFactRetentionBytes = 128 * 1024;
    private sealed class FactRepeat
    {
        internal LogRecord Record;
        internal long Repeats;
        internal DateTimeOffset LastAt;
        internal FactRepeat(LogRecord record) { Record = record; LastAt = record.CapturedAt; }
    }

    /// <summary>
    /// 每次日志启用拥有独立队列、预算与损失计数。生产者在发布内容之前登记，并在 finally
    /// 释放；重配先关闭准入，再等待这些已准入生产者，保证旧会话不会迟到写入新文件。
    /// 所有等待都在显式生命周期调用侧；普通生产者不取得 SyncRoot、不等待消费者。
    /// </summary>
    private sealed class LogSession
    {
        internal readonly long Generation;
        internal readonly ConcurrentQueue<LogRecord> Queue = new();
        internal int Accepting = 1, Producers, Count;
        internal long Bytes, DroppedSections, DroppedAutomation, DroppedEvents, OversizedRecords, OversizedLargestBytes, RejectedLifecycleCalls;
        internal readonly Dictionary<(string Channel, string Title, string Key), FactRepeat> FactRepeats = new();
        internal long FactBytes;
        internal LogSession(long generation) => Generation = generation;
        internal bool HasDrops => Interlocked.Read(ref DroppedSections) > 0 || Interlocked.Read(ref DroppedAutomation) > 0
            || Interlocked.Read(ref DroppedEvents) > 0 || Interlocked.Read(ref RejectedLifecycleCalls) > 0;
    }

    /// <summary>
    /// 高频诊断只读取已发布的开关快照，不等待后台日志持有的写盘/轮换锁。
    /// 此值不能代替准入：Append 会登记并再次核验当前会话；只有消费者及显式生命周期
    /// 边界在 SyncRoot 内操作 writer。读线程不接触 writer 或其它可变文件状态。
    /// </summary>
    public static bool Enabled => Volatile.Read(ref _enabled);

    public static string ResolvePath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath)) return configuredPath.Trim();
        return new ModDataPaths(Paths.ConfigPath).AggregateLogPath;
    }

    public static IReadOnlyList<string> EnumerateFiles(string? configuredPath)
    {
        var path = ResolvePath(configuredPath);
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return Array.Empty<string>();

        var activeName = Path.GetFileName(path);
        var prefix = Path.GetFileNameWithoutExtension(path) + ".";
        var extension = Path.GetExtension(path);
        return Directory.EnumerateFiles(directory, "*" + extension, SearchOption.TopDirectoryOnly)
            .Where(candidate =>
            {
                var name = Path.GetFileName(candidate);
                return string.Equals(name, activeName, StringComparison.OrdinalIgnoreCase)
                    || (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        && name.EndsWith(extension, StringComparison.OrdinalIgnoreCase));
            })
            .OrderBy(GetFileOrder)
            .ToArray();
    }

    public static int NormalizeMaxFileCount(int value)
    {
        return Math.Clamp(value, MinFileCount, MaxFileCountLimit);
    }

    public static long GetMaxTotalBytes(int maxFileCount)
    {
        return MaxFileBytes * NormalizeMaxFileCount(maxFileCount);
    }

    public static void Configure(bool enabled, string? configuredPath, int maxFileCount)
    {
        RejectReentrantLifecycleWait();
        var path = ResolvePath(configuredPath);
        var normalizedMaxFileCount = NormalizeMaxFileCount(maxFileCount);
        lock (SyncRoot)
        {
            if (_enabled == enabled
                && string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)
                && _maxFileCount == normalizedMaxFileCount)
            {
                if (_enabled)
                {
                    try
                    {
                        EnsureWriterLocked();
                    }
                    catch
                    {
                        // Keep the listener enabled so a later log event can retry the writer.
                    }
                }

                return;
            }

            DisableLocked("aggregate log reconfigured");
            _path = path;
            _maxFileCount = normalizedMaxFileCount;
            if (!enabled) return;

            try
            {
                EnsureWriterLocked();
                WriteServiceLineLocked("aggregate log enabled");
                _listener = new AggregateLogListener();
                Logger.Listeners.Add(_listener);
                Volatile.Write(ref _session, new LogSession(_writerGeneration));
                Volatile.Write(ref _enabled, true);
            }
            catch
            {
                DisableLocked("aggregate log enable failed");
            }
        }
    }

    public static void Shutdown()
    {
        RejectReentrantLifecycleWait();
        lock (SyncRoot)
        {
            DisableLocked("aggregate log shutdown");
        }
    }

    public static void AppendSection(string channel, string title, string content)
    {
        var session = EnterProducer();
        if (session == null) return;
        try
        {
            Enqueue(session, RecordKind.Section, DateTimeOffset.Now, Environment.CurrentManagedThreadId,
                channel ?? "", title ?? "", content ?? "");
        }
        catch { CountDrop(session, RecordKind.Section); }
        finally { ExitProducer(session); }
    }

    /// <summary>
    /// 兼容已有性能窗口入口；所有段落现在具有相同的异步提交合同。时间戳在调用
    /// 线程捕获，后台延迟不会把旧帧窗口伪装成稍后的游戏状态。
    /// </summary>
    public static void AppendDeferredSection(string channel, string title, string content) => AppendSection(channel, title, content);

    /// <summary>逐帧数值已经冻结。使用已有会话准入、保留字节额度及关闭排空，字符串只在日志消费者生成。</summary>
    internal static void AppendFirstOrderFrames(RuntimeFirstOrderFrameTrace.Batch batch)
        => AppendPerformanceReport("First order frame profile", batch);

    internal static void AppendPerformanceReport(string title, IFrozenPerformanceReport batch)
    {
        var session = EnterProducer();
        if (session == null) return;
        try
        {
            Enqueue(session, RecordKind.Section, DateTimeOffset.Now, Environment.CurrentManagedThreadId,
                "performance", title, "", frames: batch);
        }
        catch { CountDrop(session, RecordKind.Section); }
        finally { ExitProducer(session); }
    }

    /// <summary>
    /// 接纳已冻结的事实，并把文本渲染与重复合并留给日志消费者。repeatKey 仅用于请求/观察快照；
    /// 失败、终态和提交不确定事件必须传空键，以便逐条保留。时间戳仍为生产时刻。
    /// </summary>
    internal static void AppendFacts(string channel, string title, string repeatKey, DiagnosticFact[] facts)
    {
        var session = EnterProducer();
        if (session == null) return;
        try
        {
            if (facts.Length > 64) { CountDrop(session, RecordKind.Facts); return; }
            Enqueue(session, RecordKind.Facts, DateTimeOffset.Now, Environment.CurrentManagedThreadId,
                channel, title, repeatKey, (DiagnosticFact[])facts.Clone());
        }
        catch { CountDrop(session, RecordKind.Facts); }
        finally { ExitProducer(session); }
    }

    /// <summary>生产线程冻结事实失败也纳入损失摘要；诊断异常不能改变正在执行的订单。</summary>
    internal static void RecordFactFreezeFailure()
    {
        var session = EnterProducer();
        if (session == null) return;
        try { CountDrop(session, RecordKind.Facts); }
        finally { ExitProducer(session); }
    }

    /// <summary>
    /// 显式排空当前已提交队列，仅供 HTTP 诊断导出及离线测试使用。此调用可能等待
    /// 慢磁盘，禁止放入 Update、日志回调或游戏动作；不等待尚在冻结内容的生产者。
    /// </summary>
    public static void FlushPending()
    {
        RejectReentrantLifecycleWait();
        lock (SyncRoot)
        {
            var session = Volatile.Read(ref _session);
            if (session != null) { DrainSessionLocked(session); FlushFactRepeatsLocked(session); }
        }
    }

    private static LogSession? EnterProducer()
    {
        var session = Volatile.Read(ref _session);
        if (!Enabled || session == null || Volatile.Read(ref session.Accepting) == 0) return null;
        Interlocked.Increment(ref session.Producers);
        // 关闭可能恰好发生在第一次读取与登记之间。登记后重查，关闭方会等已经通过
        // 此检查的生产者释放，未通过者立即退出且不向新会话转投这份旧消息。
        if (Enabled && Volatile.Read(ref session.Accepting) != 0 && ReferenceEquals(session, Volatile.Read(ref _session)))
        { _producerDepth++; _producerSession = session; return session; }
        Interlocked.Decrement(ref session.Producers);
        return null;
    }

    private static void ExitProducer(LogSession session)
    {
        if (--_producerDepth == 0) _producerSession = null;
        Interlocked.Decrement(ref session.Producers);
    }

    /// <summary>
    /// 外部日志对象的 ToString/SourceName 不得重入等待型生命周期接口，否则会等待自己
    /// 释放的生产者计数，或与正在关闭的线程形成反锁。明确拒绝并记录该会话的次数；
    /// 事件入口会按冻结失败报告该消息损失，finally 仍释放准入，不静默挂住游戏线程。
    /// </summary>
    private static void RejectReentrantLifecycleWait()
    {
        if (_producerDepth == 0) return;
        var session = _producerSession;
        if (session != null) { Interlocked.Increment(ref session.RejectedLifecycleCalls); ScheduleDeferredWriter(); }
        throw new InvalidOperationException("日志内容冻结回调不能重入 Configure、Shutdown 或 FlushPending；已拒绝本次生命周期调用。");
    }

    private static void Enqueue(LogSession session, RecordKind kind, DateTimeOffset capturedAt,
        int producerThread, string name, string context, string content, DiagnosticFact[]? facts = null,
        IFrozenPerformanceReport? frames = null)
    {
        var bytes = 2L * name.Length + 2L * context.Length + 2L * content.Length + 128L;
        if (facts != null) foreach (var fact in facts) bytes += fact.Bytes;
        if (frames != null) bytes += frames.RetainedBytes;
        if (bytes > MaximumDeferredBytes)
        {
            Interlocked.Increment(ref session.OversizedRecords);
            RetainMaximum(ref session.OversizedLargestBytes, bytes);
            CountDrop(session, kind);
            return;
        }
        if (Interlocked.Increment(ref session.Count) > MaximumDeferredSections)
        { Interlocked.Decrement(ref session.Count); CountDrop(session, kind); return; }
        if (Interlocked.Add(ref session.Bytes, bytes) > MaximumDeferredBytes)
        {
            Interlocked.Add(ref session.Bytes, -bytes); Interlocked.Decrement(ref session.Count);
            CountDrop(session, kind); return;
        }
        try { session.Queue.Enqueue(new LogRecord(kind, capturedAt, producerThread, name, context, content, bytes, facts, frames)); }
        catch
        {
            Interlocked.Add(ref session.Bytes, -bytes); Interlocked.Decrement(ref session.Count);
            throw;
        }
        ScheduleDeferredWriter();
    }

    private static void CountDrop(LogSession session, RecordKind kind)
    {
        if (kind == RecordKind.Automation) Interlocked.Increment(ref session.DroppedAutomation);
        else if (kind == RecordKind.Event) Interlocked.Increment(ref session.DroppedEvents);
        else Interlocked.Increment(ref session.DroppedSections);
        ScheduleDeferredWriter();
    }

    /// <summary>摘要失败恢复与并发拒绝共用原子最大值，不能覆盖另一生产者刚记录的更大长度。</summary>
    private static void RetainMaximum(ref long destination, long value)
    {
        long previous;
        do { previous = Interlocked.Read(ref destination); }
        while (value > previous && Interlocked.CompareExchange(ref destination, value, previous) != previous);
    }

    private static void ScheduleDeferredWriter()
    {
        if (Interlocked.CompareExchange(ref _deferredWorkerScheduled, 1, 0) != 0) return;
        try { _ = Task.Run(WriteDeferredSectionsInBackground); }
        catch
        {
            // 运行时正在关闭而无法创建任务时释放调度标记；记录仍留在有界队列，
            // 下一次提交或显式Shutdown可以排空，不能卡成永久“已有消费者”。
            Volatile.Write(ref _deferredWorkerScheduled, 0);
        }
    }

    private static void WriteDeferredSectionsInBackground()
    {
        var summaryWriteFailed = false;
        try
        {
            // 一次最多处理取得锁时已经提交的有界批次，持续日志不会永久占住生命周期锁。
            // 关闭与重配也在同一锁内排空；不会出现两个消费者同时操作 writer。
            lock (SyncRoot)
            {
                var session = Volatile.Read(ref _session);
                if (session != null) summaryWriteFailed = DrainSessionLocked(session);
            }
        }
        catch { /* 写入故障留给下一条记录恢复，未知提交不自动重放。 */ }
        finally
        {
            Volatile.Write(ref _deferredWorkerScheduled, 0);
            // 处理“消费者看见空队列”和“生产者入队”之间的边界，不留孤立记录。
            var session = Volatile.Read(ref _session);
            // 写入失败后不因仍有损失统计而空转重试；后续真实记录/显式Flush再恢复。
            // 新生产者的入队发生在标志清零前或后都能被此复查或其自身Schedule观察到。
            if (session != null && (!session.Queue.IsEmpty || !summaryWriteFailed && session.HasDrops)) ScheduleDeferredWriter();
        }
    }

    /// <summary>关闭或重配允许显式等待落盘；它不在每帧性能诊断的调用路径上。</summary>
    private static bool DrainSessionLocked(LogSession session)
    {
        var remaining = Volatile.Read(ref session.Count);
        while (remaining-- > 0 && session.Queue.TryDequeue(out var record))
        {
            Interlocked.Decrement(ref session.Count);
            Interlocked.Add(ref session.Bytes, -record.ReservedBytes);
            try
            {
                if (record.Kind == RecordKind.Section) AppendSectionLocked(record.Name, record.Context, record.PerformanceReport?.Format() ?? record.Content, record.CapturedAt);
                else if (record.Kind == RecordKind.Facts) AppendFactsLocked(session, record);
                else if (record.Kind == RecordKind.Automation) AppendAutomationLocked(record);
                else WriteLineLocked($"{record.CapturedAt:yyyy-MM-dd HH:mm:ss.fff zzz} [bepinex] level={record.Name} source={EscapeToken(record.Context)} thread={record.ProducerThread} {NormalizeMessage(record.Content)}");
            }
            catch { /* 不重放结果未知的记录；下一条通过已有恢复边界继续写入。 */ }
        }
        if (session.HasDrops)
        {
            var sections = Interlocked.Exchange(ref session.DroppedSections, 0);
            var automation = Interlocked.Exchange(ref session.DroppedAutomation, 0);
            var events = Interlocked.Exchange(ref session.DroppedEvents, 0);
            var oversized = Interlocked.Exchange(ref session.OversizedRecords, 0);
            var largest = Interlocked.Exchange(ref session.OversizedLargestBytes, 0);
            var rejectedLifecycle = Interlocked.Exchange(ref session.RejectedLifecycleCalls, 0);
            try
            {
                WriteServiceLineLocked($"log queue capacity or freeze failure; generation={session.Generation}; droppedSections={sections}; "
                    + $"droppedAutomation={automation}; droppedEvents={events}; oversizedRecords={oversized}; largestRejectedUtf16Bytes={largest}; "
                    + $"reentrantLifecycleRejected={rejectedLifecycle}; maximumSections={MaximumDeferredSections}; maximumBytes={MaximumDeferredBytes}; recordsRejectedWhole=true");
            }
            catch
            {
                // 损失摘要本身写入失败时保留计数，下一条记录恢复后仍有可核查说明；不重放
                // 已失败的原始事件，也不在坏盘上凭损失计数创建无限后台重试循环。
                Interlocked.Add(ref session.DroppedSections, sections); Interlocked.Add(ref session.DroppedAutomation, automation);
                Interlocked.Add(ref session.DroppedEvents, events); Interlocked.Add(ref session.OversizedRecords, oversized);
                Interlocked.Add(ref session.RejectedLifecycleCalls, rejectedLifecycle);
                RetainMaximum(ref session.OversizedLargestBytes, largest);
                return true;
            }
        }
        return false;
    }

    private static void AppendSectionLocked(string channel, string title, string content, DateTimeOffset capturedAt)
    {
        // 同步与后台入口共用完整段落写入、轮换和恢复合同。常规段落只刷新一次，
        // 不能因为移出主线程而改变内容格式，或把一份多行帧证据拆成相互穿插的日志。
        var section = new StringBuilder();
        var header = $"==== {capturedAt:yyyy-MM-dd HH:mm:ss.fff zzz} [{NormalizeChannel(channel)}] {title} ====";
        section.AppendLine(header);
        foreach (var line in SplitLines(content)) section.AppendLine(line);
        section.AppendLine();
        var text = section.ToString();
        if (Utf8NoBom.GetByteCount(text) <= MaxFileBytes) WriteTextLocked(text);
        else
        {
            WriteLineLocked(header);
            foreach (var line in SplitLines(content)) WriteLineLocked(line);
            WriteLineLocked("");
        }
    }

    private static void AppendFactsLocked(LogSession session, LogRecord record)
    {
        // 文件外部删除后的恢复必须先于合并检查，否则全部重复的观察会掩盖丢失的首条记录。
        EnsureWriterLocked();
        var key = (record.Name, record.Context, record.Content);
        if (record.Content.Length > 0 && session.FactRepeats.TryGetValue(key, out var previous))
        {
            var same = previous.Record.Facts!.Length == record.Facts!.Length;
            for (var i = 0; same && i < record.Facts.Length; i++)
                same = previous.Record.Facts![i].Same(record.Facts[i]);
            if (same)
            {
                previous.Repeats++;
                previous.LastAt = record.CapturedAt;
                if (previous.Repeats >= AutomationRepeatSummaryCount
                    || previous.LastAt - previous.Record.CapturedAt >= AutomationRepeatSummaryInterval)
                    FlushFactRepeatLocked(previous);
                return;
            }
            FlushFactRepeatLocked(previous);
            session.FactBytes -= previous.Record.ReservedBytes;
            session.FactRepeats.Remove(key);
        }
        var text = new StringBuilder();
        foreach (var fact in record.Facts!) fact.AppendTo(text);
        AppendSectionLocked(record.Name, record.Context, text.ToString(), record.CapturedAt);
        if (record.Content.Length == 0 || record.ReservedBytes > MaximumFactRetentionBytes) return;
        while (session.FactRepeats.Count >= MaximumFactKeys
            || session.FactBytes + record.ReservedBytes > MaximumFactRetentionBytes)
        {
            var oldest = session.FactRepeats.First();
            FlushFactRepeatLocked(oldest.Value);
            session.FactBytes -= oldest.Value.Record.ReservedBytes;
            session.FactRepeats.Remove(oldest.Key);
        }
        session.FactRepeats.Add(key, new FactRepeat(record));
        session.FactBytes += record.ReservedBytes;
    }

    private static void FlushFactRepeatLocked(FactRepeat repeat)
    {
        if (repeat.Repeats == 0) return;
        AppendSectionLocked(repeat.Record.Name, repeat.Record.Context + " Repeat Summary",
            $"key: {repeat.Record.Content}\nrepeated: {repeat.Repeats}\nfirst: {repeat.Record.CapturedAt:O}\nlast: {repeat.LastAt:O}",
            repeat.LastAt);
        repeat.Repeats = 0;
        repeat.Record = repeat.Record with { CapturedAt = repeat.LastAt };
    }

    private static void FlushFactRepeatsLocked(LogSession session)
    {
        EnsureWriterLocked();
        foreach (var repeat in session.FactRepeats.Values.ToArray()) FlushFactRepeatLocked(repeat);
    }

    public static void AppendAutomation(string action, OrderLogContext? context, string message)
    {
        var session = EnterProducer();
        if (session == null) return;
        try
        {
            // 订单上下文在调用线程冻结为文本；消费者及重复汇总从不保留可变对象引用。
            var capturedAt = DateTimeOffset.Now;
            Enqueue(session, RecordKind.Automation, capturedAt, Environment.CurrentManagedThreadId,
                action ?? "", FormatContext(context), message ?? "");
        }
        catch { CountDrop(session, RecordKind.Automation); }
        finally { ExitProducer(session); }
    }

    private static void AppendAutomationLocked(LogRecord record)
    {
        // 即使后续只增加重复计数，也先检测活动路径；外部删除后必须重新写出完整原始事件。
        EnsureWriterLocked();
        var now = record.CapturedAt;
        var key = string.Join("|", record.Name, record.Context, record.Content);
        if (string.Equals(key, _lastAutomationKey, StringComparison.Ordinal))
        {
            _lastAutomationRepeatCount++;
            _lastAutomationLastAt = now;
            var unreportedCount = _lastAutomationRepeatCount - _lastAutomationReportedCount;
            if (unreportedCount < AutomationRepeatSummaryCount && now - _lastAutomationFirstAt < AutomationRepeatSummaryInterval) return;
            WriteAutomationLineLocked("repeat", record.Context,
                $"上一条重复 {unreportedCount} 次，累计 {_lastAutomationRepeatCount - 1} 次；{record.Content}", now);
            _lastAutomationReportedCount = _lastAutomationRepeatCount;
            _lastAutomationFirstAt = now;
            return;
        }

        FlushAutomationRepeatSummaryLocked();
        WriteAutomationLineLocked(record.Name, record.Context, record.Content, now);
        _lastAutomationKey = key;
        _lastAutomationContext = record.Context;
        _lastAutomationMessage = record.Content;
        _lastAutomationRepeatCount = 1;
        _lastAutomationReportedCount = 1;
        _lastAutomationFirstAt = now;
        _lastAutomationLastAt = now;
    }

    private static void WriteEvent(LogEventArgs eventArgs)
    {
        var session = EnterProducer();
        if (session == null) return;
        try
        {
            // Data.ToString 和 SourceName 可能访问原生包装对象，必须在生产线程完成。
            // 排队内容只剩字符串、时间和线程号，后台绝不重新调用外部对象。
            var capturedAt = DateTimeOffset.Now; var thread = Environment.CurrentManagedThreadId;
            var source = eventArgs.Source?.SourceName ?? "unknown";
            var level = eventArgs.Level.ToString(); var message = eventArgs.Data?.ToString() ?? "";
            Enqueue(session, RecordKind.Event, capturedAt, thread, level, source, message);
        }
        catch { CountDrop(session, RecordKind.Event); }
        finally { ExitProducer(session); }
    }

    private static void DisableLocked(string reason)
    {
        try
        {
            var session = Volatile.Read(ref _session);
            if (session != null) Volatile.Write(ref session.Accepting, 0);
            Volatile.Write(ref _enabled, false);
            if (session != null)
            {
                // 只有显式关闭/重配允许等待已准入的生产者，普通日志入口无任何等待。
                // 等待期间不读取 Unity；生产者的 finally 保证冻结或入队异常也会释放。
                var spin = new SpinWait();
                while (Volatile.Read(ref session.Producers) != 0) spin.SpinOnce();
                DrainSessionLocked(session);
                FlushFactRepeatsLocked(session);
            }
            if (_listener != null)
            {
                Logger.Listeners.Remove(_listener);
                _listener = null;
            }

            if (_writer != null)
            {
                FlushAutomationRepeatSummaryLocked();
                WriteServiceLineLocked(reason);
            }
        }
        catch
        {
            // Best effort only.
        }
        finally
        {
            Volatile.Write(ref _enabled, false);
            Volatile.Write(ref _session, null);
            // 在关闭旧writer后推进会话边界；关闭期间迟到的旧记录绝不写入新路径。
            Interlocked.Increment(ref _writerGeneration);
            CloseWriterLocked();
            _pendingWriterRecoveryReason = "";
            ResetDiagnosticStateLocked();
        }
    }

    private static void EnsureWriterLocked()
    {
        if (_writer != null)
        {
            if (File.Exists(_path)) return;

            CloseWriterLocked();
            _pendingWriterRecoveryReason = "active log path was removed externally";
        }

        var directory = Path.GetDirectoryName(_path);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        if (File.Exists(_path) && new FileInfo(_path).Length >= MaxFileBytes)
        {
            RotateFileLocked();
        }

        var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _currentBytes = stream.Length;
        _writer = new StreamWriter(stream, Utf8NoBom)
        {
            AutoFlush = true,
        };

        if (_pendingWriterRecoveryReason.Length > 0)
        {
            var recoveryReason = _pendingWriterRecoveryReason;
            ResetDiagnosticStateLocked();
            WriteRawLineLocked(
                $"==== {FormatTimestamp()} [service] aggregate log writer recovered; reason={recoveryReason}; path={_path} ====");
            _pendingWriterRecoveryReason = "";
        }

        PruneFileCountLocked();
    }

    private static void WriteServiceLineLocked(string message)
    {
        WriteLineLocked($"==== {FormatTimestamp()} [service] {message}; path={_path}; maxFileBytes={MaxFileBytes}; maxFileCount={_maxFileCount}; maxTotalBytes={GetMaxTotalBytes(_maxFileCount)} ====");
    }

    private static void WriteLineLocked(string line)
    {
        WriteTextLocked(line + Environment.NewLine);
    }

    /// <summary>
    /// 按一个完整日志记录执行健康检查、字节计数、轮换和写入。失败仍关闭写入器并由
    /// 下一次调用恢复，绝不重放可能已经部分写入的内容；每段最多触发一次 AutoFlush。
    /// </summary>
    private static void WriteTextLocked(string text)
    {
        EnsureWriterLocked();
        var bytes = Utf8NoBom.GetByteCount(text);
        if (_currentBytes > 0 && _currentBytes + bytes > MaxFileBytes)
        {
            RotateFileLocked();
            EnsureWriterLocked();
        }

        try
        {
            _writer!.Write(text);
            _currentBytes += bytes;
        }
        catch
        {
            CloseWriterLocked();
            _pendingWriterRecoveryReason = "previous writer failed during append";
            throw;
        }
    }

    private static void WriteRawLineLocked(string line)
    {
        var text = line + Environment.NewLine;
        try
        {
            _writer!.Write(text);
            _currentBytes += Utf8NoBom.GetByteCount(text);
        }
        catch
        {
            CloseWriterLocked();
            throw;
        }
    }

    private static void RotateFileLocked()
    {
        CloseWriterLocked();
        if (!File.Exists(_path)) return;

        var archivePath = GetNextArchivePath(_path);
        File.Move(_path, archivePath);
        _currentBytes = 0;
    }

    private static void PruneFileCountLocked()
    {
        var files = EnumerateFiles(_path);
        var overflow = files.Count - _maxFileCount;
        if (overflow <= 0) return;

        foreach (var file in files)
        {
            if (overflow <= 0) break;
            if (string.Equals(file, _path, StringComparison.OrdinalIgnoreCase)) continue;

            try
            {
                File.Delete(file);
                overflow--;
            }
            catch
            {
                // Best effort only; log retention must not affect diagnostics writing.
            }
        }
    }

    private static void CloseWriterLocked()
    {
        try
        {
            _writer?.Flush();
            _writer?.Dispose();
        }
        catch
        {
            // Best effort only.
        }
        finally
        {
            _writer = null;
            _currentBytes = 0;
        }
    }

    private static string GetNextArchivePath(string path)
    {
        var directory = Path.GetDirectoryName(path) ?? "";
        var fileName = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        var nextIndex = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, fileName + ".*" + extension, SearchOption.TopDirectoryOnly)
                .Select(GetArchiveIndex)
                .DefaultIfEmpty(0)
                .Max() + 1
            : 1;
        return Path.Combine(directory, $"{fileName}.{nextIndex}{extension}");
    }

    private static int GetFileOrder(string path)
    {
        var index = GetArchiveIndex(path);
        return index > 0 ? index : int.MaxValue;
    }

    private static int GetArchiveIndex(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        var dotIndex = name.LastIndexOf('.');
        if (dotIndex < 0) return 0;
        return int.TryParse(name[(dotIndex + 1)..], out var index) ? index : 0;
    }

    private static void FlushAutomationRepeatSummaryLocked()
    {
        if (_lastAutomationRepeatCount <= _lastAutomationReportedCount) return;

        var unreportedCount = _lastAutomationRepeatCount - _lastAutomationReportedCount;
        WriteAutomationLineLocked(
            "repeat",
            _lastAutomationContext,
            $"上一条重复 {unreportedCount} 次，累计 {_lastAutomationRepeatCount - 1} 次；{_lastAutomationMessage}", _lastAutomationLastAt);
        _lastAutomationReportedCount = _lastAutomationRepeatCount;
    }

    private static void ResetAutomationRepeatStateLocked()
    {
        _lastAutomationKey = "";
        _lastAutomationContext = "";
        _lastAutomationMessage = "";
        _lastAutomationRepeatCount = 0;
        _lastAutomationReportedCount = 0;
        _lastAutomationFirstAt = _lastAutomationLastAt = DateTimeOffset.MinValue;
    }

    private static void ResetDiagnosticStateLocked()
    {
        // 恢复后的首份事实须完整重写；其余待排队记录仍保有生产时刻。
        var session = Volatile.Read(ref _session);
        if (session != null) { session.FactRepeats.Clear(); session.FactBytes = 0; }
        ResetAutomationRepeatStateLocked();
        RuntimeStaticDataDiagnosticFormatter.Reset();
        SpecialBusinessDiagnostics.Reset();
    }

    private static void WriteAutomationLineLocked(string action, string frozenContext, string message, DateTimeOffset capturedAt)
    {
        WriteLineLocked($"{capturedAt:yyyy-MM-dd HH:mm:ss.fff zzz} [automation] action={EscapeToken(action)} {frozenContext} message={EscapeToken(NormalizeMessage(message))}");
    }

    private static string FormatContext(OrderLogContext? context)
    {
        if (context == null) return "trace=none kind=none";

        var builder = new StringBuilder(160);
        AppendToken(builder, "trace", context.TraceId);
        AppendToken(builder, "kind", context.Kind);
        if (context.DeskCode >= 0) AppendToken(builder, "desk", (context.DeskCode + 1).ToString());
        AppendToken(builder, "orderKey", context.OrderKey);
        if (context.GuestId.HasValue) AppendToken(builder, "guestId", context.GuestId.Value.ToString());
        AppendToken(builder, "guest", context.GuestName);
        if (context.MatchFoodId >= 0) AppendToken(builder, "matchFoodId", context.MatchFoodId.ToString());
        if (context.MatchBeverageId >= 0) AppendToken(builder, "matchBeverageId", context.MatchBeverageId.ToString());
        if (context.FoodId >= 0) AppendToken(builder, "foodId", context.FoodId.ToString());
        AppendToken(builder, "food", context.FoodName);
        if (context.BeverageId >= 0) AppendToken(builder, "beverageId", context.BeverageId.ToString());
        AppendToken(builder, "beverage", context.BeverageName);
        AppendToken(builder, "rule", context.RuleReason);
        return builder.Length == 0 ? "trace=none kind=none" : builder.ToString();
    }

    private static void AppendToken(StringBuilder builder, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        if (builder.Length > 0) builder.Append(' ');
        builder.Append(key);
        builder.Append('=');
        builder.Append(EscapeToken(value.Trim()));
    }

    private static string FormatTimestamp()
    {
        return DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz");
    }

    private static string NormalizeChannel(string channel)
    {
        var value = string.IsNullOrWhiteSpace(channel) ? "mod" : channel.Trim().ToLowerInvariant();
        return value.Replace(" ", "-", StringComparison.Ordinal);
    }

    private static string NormalizeMessage(string message)
    {
        return message
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace("\n", "\n    ", StringComparison.Ordinal);
    }

    private static IEnumerable<string> SplitLines(string content)
    {
        return (content ?? "")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
    }

    private static string EscapeToken(string value)
    {
        return value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace(" ", "\\ ", StringComparison.Ordinal);
    }

    private sealed class AggregateLogListener : ILogListener
    {
        public LogLevel LogLevelFilter => LogLevel.All;

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            WriteEvent(eventArgs);
        }

        public void Dispose()
        {
        }
    }
}

internal sealed class OrderLogContext
{
    public string TraceId { get; init; } = "";
    public string Kind { get; init; } = "";
    public string OrderKey { get; init; } = "";
    public int DeskCode { get; init; } = -1;
    public int? GuestId { get; init; }
    public string GuestName { get; init; } = "";
    public int MatchFoodId { get; init; } = -1;
    public int MatchBeverageId { get; init; } = -1;
    public int FoodId { get; init; } = -1;
    public string FoodName { get; init; } = "";
    public int BeverageId { get; init; } = -1;
    public string BeverageName { get; init; } = "";
    public string RuleReason { get; init; } = "";
}
