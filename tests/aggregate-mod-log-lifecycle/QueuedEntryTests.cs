using System.Reflection;
using System.Text;
using BepInEx.Logging;
using MystiaStewardCompanion.Save;

/// <summary>
/// 统一日志队列回归：所有入口走生产实现，只有磁盘流、日志来源和外部数据对象由测试替代。
/// 以闩锁与会话边界验证并发合同，避免把偶然较快的写盘当作“不阻塞主线程”的证明。
/// </summary>
internal static class QueuedEntryTests
{
    private static FieldInfo Field(string name) => typeof(AggregateModLogService).GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!;
    private static object WriterLock => Field("SyncRoot").GetValue(null)!;
    private static void Require(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static string Open(string root, string name)
    {
        var path = Path.Combine(root, "queued-" + name, "aggregate-mod.log");
        AggregateModLogService.Configure(true, path, 3); return path;
    }

    internal static void Run(string root)
    {
        ProducerNonBlockingProbe.Run(root);
        VerifyFrozenValuesAndProducerIdentity(root);
        VerifyMixedOverflowBelongsToOldSession(root);
        VerifyAdmittedProducerFinishesBeforeReconfigure(root);
        VerifyFreezeFailureReleasesAdmission(root);
        VerifyReentrantLifecycleIsRejected(root);
        VerifyQueuedOrderAndRepeatTimestamp(root);
        VerifyConsumerWakeAfterBoundedBatch(root);
        Console.WriteLine("PASS: 8 unified-log scenarios; nonblocking ordinary entries, frozen producer data, mixed overflow, admitted-producer drain, exception/reentrancy release, FIFO/repeat timestamps and wake-up after bounded batch.");
    }

    private static void VerifyFrozenValuesAndProducerIdentity(string root)
    {
        var path = Open(root, "frozen-values");
        var data = new MutableData { Text = "event-before" };
        var context = new OrderLogContext { TraceId = "N-42", Kind = "normal", GuestName = "guest-before" };
        var threadId = 0; DateTimeOffset submittedBy;
        lock (WriterLock)
        {
            var producer = new Thread(() =>
            {
                threadId = Environment.CurrentManagedThreadId;
                Logger.Emit(data);
                AggregateModLogService.AppendAutomation("frozen", context, "value");
                AggregateModLogService.AppendSection("frozen", "section-before", "value-before");
            });
            producer.Start(); Require(producer.Join(TimeSpan.FromSeconds(3)), "冻结数据入口等待写入锁。");
            submittedBy = DateTimeOffset.Now;
            Require(data.Calls == 1 && data.Thread == threadId, "Data.ToString 未在生产线程执行一次。");
            data.Text = "event-after";
            // init 属性通过反射模拟不守约的后续调用方；后台仍不得保存这份对象引用。
            typeof(OrderLogContext).GetProperty(nameof(OrderLogContext.GuestName))!.SetValue(context, "guest-after");
            Thread.Sleep(30); // 仅制造可辨别的落盘延迟，不作性能通过门槛。
        }
        AggregateModLogService.Shutdown();
        var text = File.ReadAllText(path);
        Require(text.Contains($"thread={threadId} event-before", StringComparison.Ordinal), "后台线程号覆盖生产线程或延迟读取了可变事件。");
        Require(text.Contains("guest=guest-before", StringComparison.Ordinal) && !text.Contains("guest-after", StringComparison.Ordinal), "订单上下文未在入队前冻结。");
        Require(data.Calls == 1, "消费者重新执行了外部 Data.ToString。");
        var eventLine = text.Split('\n').Single(line => line.Contains("event-before", StringComparison.Ordinal));
        Require(DateTimeOffset.Parse(eventLine[..30]) <= submittedBy, "事件时间被后台落盘时刻替代。");
    }

    private static void VerifyMixedOverflowBelongsToOldSession(string root)
    {
        var before = Open(root, "mixed-capacity");
        var after = Path.Combine(root, "queued-after-capacity", "aggregate-mod.log");
        lock (WriterLock)
        {
            for (var index = 0; index < AggregateModLogService.MaximumDeferredSections; index++)
                AggregateModLogService.AppendSection("pressure", "entry-" + index, "value");
            AggregateModLogService.AppendAutomation("dropped", null, "one");
            AggregateModLogService.AppendAutomation("dropped", null, "two");
            Logger.Emit("lost-event-one"); Logger.Emit("lost-event-two"); Logger.Emit("lost-event-three");
            AggregateModLogService.AppendSection("pressure", "oversized-not-truncated-json", new string('x', (int)AggregateModLogService.MaximumDeferredBytes));
            // 重配在消费者前取得锁，必须把容量损失与剩余旧记录一并写到旧文件。
            AggregateModLogService.Configure(true, after, 3);
            AggregateModLogService.AppendSection("pressure", "new-session-sentinel", "kept");
        }
        AggregateModLogService.Shutdown();
        var oldText = File.ReadAllText(before); var newText = File.ReadAllText(after);
        Require(oldText.Contains("droppedSections=1; droppedAutomation=2; droppedEvents=3; oversizedRecords=1", StringComparison.Ordinal), "溢出没有按入口记录精确损失。");
        Require(oldText.Contains("recordsRejectedWhole=true", StringComparison.Ordinal)
            && oldText.Contains("largestRejectedUtf16Bytes=", StringComparison.Ordinal)
            && !oldText.Contains("oversized-not-truncated-json", StringComparison.Ordinal), "超大记录被伪装成完整段落或缺失原长度说明。");
        Require(newText.Contains("new-session-sentinel", StringComparison.Ordinal) && !newText.Contains("droppedEvents=3", StringComparison.Ordinal), "旧损失计数进入新会话。");
    }

    private static void VerifyAdmittedProducerFinishesBeforeReconfigure(string root)
    {
        var before = Open(root, "admitted-old");
        var after = Path.Combine(root, "queued-admitted-new", "aggregate-mod.log");
        using var data = new HeldData();
        var producer = new Thread(() => Logger.Emit(data)) { IsBackground = true };
        using var reconfigured = new ManualResetEventSlim();
        var configure = new Thread(() => { AggregateModLogService.Configure(true, after, 3); reconfigured.Set(); }) { IsBackground = true };
        var configureStarted = false;
        try
        {
            producer.Start(); Require(data.Entered.Wait(TimeSpan.FromSeconds(3)), "未进入已准入事件的内容冻结。");
            configure.Start(); configureStarted = true;
            Require(SpinWait.SpinUntil(() => !AggregateModLogService.Enabled, TimeSpan.FromSeconds(3)), "重配未关闭旧准入。");
            Require(!reconfigured.IsSet && !data.Release.IsSet, "重配没有等待已准入生产者，可能让旧消息进入新会话。");
            data.Release.Set();
            Require(producer.Join(TimeSpan.FromSeconds(3)) && configure.Join(TimeSpan.FromSeconds(3)), "已准入生产者或重配未正常结束。");
            Logger.Emit("belongs-to-new");
        }
        finally
        {
            data.Release.Set(); producer.Join(TimeSpan.FromSeconds(3));
            if (configureStarted) configure.Join(TimeSpan.FromSeconds(3));
            AggregateModLogService.Shutdown();
        }
        var oldText = File.ReadAllText(before); var newText = File.ReadAllText(after);
        Require(oldText.Contains("belongs-to-old", StringComparison.Ordinal) && !newText.Contains("belongs-to-old", StringComparison.Ordinal), "迟到的旧代次事件丢失或跨文件。");
        Require(newText.Contains("belongs-to-new", StringComparison.Ordinal), "新会话没有恢复接收事件。");
    }

    private static void VerifyFreezeFailureReleasesAdmission(string root)
    {
        var path = Open(root, "freeze-failure");
        Logger.Emit(new ThrowingData()); Logger.Emit("after-freeze-error");
        var closing = Task.Run(AggregateModLogService.Shutdown);
        Require(closing.Wait(TimeSpan.FromSeconds(3)), "内容冻结异常泄漏生产者计数，关闭永远等待。");
        var text = File.ReadAllText(path);
        Require(text.Contains("droppedEvents=1", StringComparison.Ordinal) && text.Contains("after-freeze-error", StringComparison.Ordinal), "冻结失败未说明损失或阻断后续日志。");
    }

    private static void VerifyQueuedOrderAndRepeatTimestamp(string root)
    {
        var path = Open(root, "order-repeat"); DateTimeOffset submittedBy;
        lock (WriterLock)
        {
            AggregateModLogService.AppendSection("fifo", "sequence-one", "one");
            AggregateModLogService.AppendAutomation("sequence-two", null, "two");
            Logger.Emit("sequence-three");
            for (var index = 0; index < 26; index++) AggregateModLogService.AppendAutomation("repeat-captured", null, "same");
            AggregateModLogService.AppendSection("fifo", "sequence-four", "four");
            submittedBy = DateTimeOffset.Now; Thread.Sleep(30);
        }
        AggregateModLogService.Shutdown(); var text = File.ReadAllText(path);
        var positions = new[] { "sequence-one", "sequence-two", "sequence-three", "sequence-four" }.Select(value => text.IndexOf(value, StringComparison.Ordinal)).ToArray();
        Require(positions.All(value => value >= 0) && positions.SequenceEqual(positions.OrderBy(value => value)), "同生产者跨入口的提交顺序改变。");
        var repeat = text.Split('\n').Single(line => line.Contains("累计\\ 25\\ 次", StringComparison.Ordinal));
        Require(DateTimeOffset.Parse(repeat[..30]) <= submittedBy, "自动化重复汇总使用了消费/关闭时间而不是最后一次生产时间。");
    }

    private static void VerifyReentrantLifecycleIsRejected(string root)
    {
        foreach (var action in new[] { "shutdown", "configure", "flush" })
        {
            var path = Open(root, "reentrant-" + action);
            var producer = new Thread(() => Logger.Emit(new ReentrantData(action, path))) { IsBackground = true };
            producer.Start();
            Require(producer.Join(TimeSpan.FromSeconds(3)), "ToString 重入 " + action + " 导致生产线程自等。");
            Require(AggregateModLogService.Enabled, "冻结回调错误改变了日志生命周期。");
            Logger.Emit("after-reentrant-call"); AggregateModLogService.Shutdown();
            var text = File.ReadAllText(path);
            Require(text.Contains("reentrantLifecycleRejected=1", StringComparison.Ordinal)
                && text.Contains("droppedEvents=1", StringComparison.Ordinal)
                && text.Contains("after-reentrant-call", StringComparison.Ordinal), "重入拒绝未明确记录或没有恢复后续日志。");
        }
    }

    private static void VerifyConsumerWakeAfterBoundedBatch(string root)
    {
        Open(root, "wake-after-batch");
        ((StreamWriter)Field("_writer").GetValue(null)!).Dispose();
        using var stream = new WakeStream();
        Field("_writer").SetValue(null, new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true });
        stream.Arm();
        try
        {
            AggregateModLogService.AppendSection("wake", "first-batch", "first");
            Require(stream.Entered.Wait(TimeSpan.FromSeconds(3)), "消费者未进入第一批受控写入。");
            // 第一批已取到固定Count快照且正在Flush；此时再入队只能依赖finally中的
            // 丢失唤醒复查启动第二批，不能用FlushPending或Shutdown替它补救。
            AggregateModLogService.AppendSection("wake", "wake-sentinel", "second");
            stream.Release.Set();
            Require(stream.Sentinel.Wait(TimeSpan.FromSeconds(3)), "第一批退出后新记录孤立在队列，发生丢失唤醒。");
        }
        finally { stream.Release.Set(); AggregateModLogService.Shutdown(); }
    }

    private sealed class MutableData
    {
        internal string Text = ""; internal int Calls, Thread;
        public override string ToString() { Calls++; Thread = Environment.CurrentManagedThreadId; return Text; }
    }
    private sealed class ThrowingData { public override string ToString() => throw new InvalidOperationException("synthetic freeze failure"); }
    private sealed record ReentrantData(string Action, string Path)
    {
        public override string ToString()
        {
            if (Action == "shutdown") AggregateModLogService.Shutdown();
            else if (Action == "configure") AggregateModLogService.Configure(false, Path, 3);
            else AggregateModLogService.FlushPending();
            return "must-not-complete";
        }
    }
    private sealed class HeldData : IDisposable
    {
        internal readonly ManualResetEventSlim Entered = new(), Release = new();
        public override string ToString()
        { Entered.Set(); if (!Release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("未释放旧事件冻结。"); return "belongs-to-old"; }
        public void Dispose() { Entered.Dispose(); Release.Dispose(); }
    }
    private sealed class WakeStream : MemoryStream
    {
        private int _armed;
        internal readonly ManualResetEventSlim Entered = new(), Release = new(), Sentinel = new();
        internal void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override void Flush()
        {
            if (Interlocked.Exchange(ref _armed, 0) != 0)
            { Entered.Set(); if (!Release.Wait(TimeSpan.FromSeconds(8))) throw new TimeoutException("未释放第一批写入。"); }
            base.Flush();
            if (Encoding.UTF8.GetString(ToArray()).Contains("wake-sentinel", StringComparison.Ordinal)) Sentinel.Set();
        }
        protected override void Dispose(bool disposing)
        { if (disposing) { Entered.Dispose(); Release.Dispose(); Sentinel.Dispose(); } base.Dispose(disposing); }
    }
}
