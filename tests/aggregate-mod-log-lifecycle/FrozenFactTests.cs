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
        Check(log.Contains("traceId: N-1") && log.Contains("tags: 甜、梦幻") && log.Contains("ids: 1,2")
            && !log.Contains("after") && !log.Contains("999"), "事实存在跨线程可变引用。");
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
        Console.WriteLine("PASS: frozen facts preserve producer ownership, exact changes, errors, bounded retention, recovery and shutdown summaries.");
    }

    private static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
