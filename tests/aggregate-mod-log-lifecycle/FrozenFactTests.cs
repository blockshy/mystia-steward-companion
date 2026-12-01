using System.Collections;
using System.Reflection;
using MystiaStewardCompanion.Save;
using Fact = MystiaStewardCompanion.Save.AggregateModLogService.DiagnosticFact;

/// <summary>真实异步日志入口的冻结、合并、容量和恢复验证；不依赖偶然磁盘速度。</summary>
internal static class FrozenFactTests
{
    internal static void Run(string root)
    {
        var type = typeof(AggregateModLogService);
        var gate = type.GetField("SyncRoot", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var path = Path.Combine(root, "facts", "aggregate-mod.log");
        AggregateModLogService.Configure(true, path, 3);
        var tags = new[] { "甜", "梦幻" };
        var ids = new[] { 1, 2 };
        var fields = new[] { Fact.Text("traceId", "N-1"), Fact.Tags("tags", tags), Fact.Ids("ids", ids), Fact.Flag("ok", true), Fact.Number("lifecycle", 123) };
        lock (gate)
        {
            // 持有写盘锁时生产者必须能完成；集合在进入队列前冻结，之后修改源不可穿透。
            var producer = new Thread(() => AggregateModLogService.AppendFacts("test", "frozen", "N-1", fields));
            producer.Start();
            Check(producer.Join(TimeSpan.FromSeconds(3)), "事实入口等待了消费者写盘锁。");
            tags[0] = "after"; ids[0] = 999; fields[0] = Fact.Text("traceId", "after");
            for (var i = 0; i < 3; i++)
                AggregateModLogService.AppendFacts("test", "repeat", "N-2", new[] { Fact.Number("value", 7) });
            // 同身份计划改变与错误事件逐条保留，不能被“同trace”粗略合并。
            AggregateModLogService.AppendFacts("test", "repeat", "N-2", new[] { Fact.Number("value", 8) });
            AggregateModLogService.AppendFacts("test", "failure", "", new[] { Fact.Text("error", "uncertain") });
            AggregateModLogService.AppendFacts("test", "failure", "", new[] { Fact.Text("error", "uncertain") });
        }
        AggregateModLogService.FlushPending();
        var log = Read(path);
        // 所有权约束只比较本条frozen记录的完整字段：日志时间戳可能含毫秒999，
        // 临时目录GUID和其它记录也可以合法包含999/after，不能据此推断源集合泄漏。
        // 要求唯一完整段且五个字段逐项一致，比跨整个文件查找几个子串更严格。
        if (!FrozenFactsUnchanged(log)) Console.Error.WriteLine("FROZEN-FACT-FAILURE original log:\n" + log);
        Check(FrozenFactsUnchanged(log), "frozen事实字段不完整或存在跨线程可变引用。");
        Check(log.Contains("repeated: 2") && log.Contains("first: ") && log.Contains("last: "), "重复计数或时间丢失。");
        Check(log.Contains("value: 7") && log.Contains("value: 8"), "同身份变化被吞掉。");
        Check(log.Split("error: uncertain").Length == 3, "失败事件被合并。");

        // 异常集合只冻结到上限哨兵，整条拒绝并计损失；不能落盘一份被截断的执行事实。
        AggregateModLogService.AppendFacts("test", "must-not-be-truncated", "",
            new[] { Fact.Ids("ids", Enumerable.Range(0, 10000)) });
        AggregateModLogService.FlushPending();
        log = Read(path);
        Check(log.Contains("oversizedRecords=1") && !log.Contains("must-not-be-truncated"), "异常集合没有完整拒绝或丢失损失说明。");

        for (var i = 0; i < 80; i++)
        {
            AggregateModLogService.AppendFacts("test", "capacity", "key-" + i, new[] { Fact.Number("value", i) });
            AggregateModLogService.FlushPending();
        }
        var session = type.GetField("_session", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var retained = (IDictionary)session.GetType().GetField("FactRepeats", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var bytes = (long)session.GetType().GetField("FactBytes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        Check(retained.Count <= 64 && bytes <= 128 * 1024, "合并保留没有严格容量上限。");
        // 删除日志后相同事实必须完整重写，不能依赖已不存在的旧首条。
        File.Delete(path);
        AggregateModLogService.AppendFacts("test", "capacity", "key-79", new[] { Fact.Number("value", 79) });
        AggregateModLogService.FlushPending();
        Check(Read(path).Contains("value: 79"), "恢复后只写重复摘要，丢失首条事实。");
        AggregateModLogService.AppendFacts("test", "capacity", "key-79", new[] { Fact.Number("value", 79) });
        AggregateModLogService.Shutdown();
        Check(Read(path).Contains("repeated: 1"), "关闭丢失残留合并窗口。");
        VerifyUnrelatedMetadataDoesNotChangeOwnership(root, gate);
        Console.WriteLine("PASS: frozen facts preserve producer ownership, exact changes, errors, bounded retention, recovery and shutdown summaries.");
    }

    private static readonly string[] ExpectedFrozenFields =
        { "traceId: N-1", "tags: 甜、梦幻", "ids: 1,2", "ok: True", "lifecycle: 123" };

    /// <summary>
    /// 精确定位原测试产生的唯一段落，不从另一个正常记录拼凑通过条件。字段新增、缺失、
    /// 重复和顺序异常均拒绝；被修改的源文本/标签/编号不能藏在时间戳过滤之后。
    /// </summary>
    private static bool FrozenFactsUnchanged(string log)
    {
        var lines = log.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var starts = Enumerable.Range(0, lines.Length)
            .Where(index => lines[index].StartsWith("==== ", StringComparison.Ordinal)
                && lines[index].EndsWith(" [test] frozen ====", StringComparison.Ordinal)).ToArray();
        if (starts.Length != 1) return false;
        var fields = lines.Skip(starts[0] + 1).TakeWhile(line => !line.StartsWith("==== ", StringComparison.Ordinal))
            .Where(line => line.Length != 0);
        return fields.SequenceEqual(ExpectedFrozenFields, StringComparer.Ordinal);
    }

    /// <summary>
    /// 固定999毫秒通过正式段落格式化方法写盘，不等待偶然时钟命中。另一个记录和目录
    /// 故意包含修改哨兵；再逐项破坏真正字段，证明修正既消除元数据误报也保留所有权检测。
    /// </summary>
    private static void VerifyUnrelatedMetadataDoesNotChangeOwnership(string root, object gate)
    {
        var path = Path.Combine(root, "facts-metadata-999-after", "aggregate-mod.log");
        AggregateModLogService.Configure(true, path, 3);
        try
        {
            var writer = typeof(AggregateModLogService).GetMethod("AppendSectionLocked", BindingFlags.Static | BindingFlags.NonPublic)!;
            var timestamp = new DateTimeOffset(2026, 11, 10, 0, 0, 0, 999, TimeSpan.FromHours(8));
            lock (gate) writer.Invoke(null, new object[] { "test", "frozen", string.Join("\n", ExpectedFrozenFields), timestamp });
            AggregateModLogService.AppendSection("test", "unrelated", "ids: 999\ntraceId: after");
            AggregateModLogService.FlushPending();
            var log = Read(path);
            Check(log.Contains("00:00:00.999 +08:00 [test] frozen", StringComparison.Ordinal)
                && log.Contains("999", StringComparison.Ordinal) && log.Contains("after", StringComparison.Ordinal),
                "固定时间戳和非目标记录夹具未包含旧断言的误报哨兵。");
            Check(FrozenFactsUnchanged(log), "999毫秒/目录/其它记录被错误计入冻结事实字段。");
            foreach (var change in new[] { ("traceId: N-1", "traceId: after"), ("tags: 甜、梦幻", "tags: after、梦幻"),
                ("ids: 1,2", "ids: 999,2"), ("ok: True", "ok: False"), ("lifecycle: 123", "lifecycle: 999") })
                Check(!FrozenFactsUnchanged(log.Replace(change.Item1, change.Item2, StringComparison.Ordinal)),
                    "精确字段断言未检出真实字段串改：" + change.Item1);
            Check(!FrozenFactsUnchanged(log.Replace("ids: 1,2\n", "", StringComparison.Ordinal)
                .Replace("ids: 1,2\r\n", "", StringComparison.Ordinal)), "缺失字段仍被其它记录补足。");
            Check(!FrozenFactsUnchanged(log.Replace("ids: 1,2", "ids: 1,2\nids: 999,2", StringComparison.Ordinal)),
                "重复字段掩盖了错误数据。");
            Check(!FrozenFactsUnchanged(log + "\n==== 2026-11-10 00:00:00.999 +08:00 [test] frozen ====\n"
                + string.Join("\n", ExpectedFrozenFields)), "重复frozen段落未被拒绝。");
            Console.WriteLine("FROZEN-FACT-METADATA timestamp=.999; unrelatedSentinels=999,after; exactFields=5; mutationNegatives=8; legacyWholeFilePredicateWouldFail=true");
        }
        finally { AggregateModLogService.Shutdown(); }
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
