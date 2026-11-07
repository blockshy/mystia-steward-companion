using System.Reflection;
using System.Text;
using BepInEx.Logging;
using MystiaStewardCompanion.Save;

/// <summary>
/// 新旧服务均可直接链接的黑盒准入探针。真实 writer 已确定停在底层 Flush 后，三个
/// 独立生产线程必须全部返回；三秒仅是测试挂起保护，判断依据是磁盘闩锁尚未释放。
/// 本文件只调用改造前已有入口，便于用冻结旧源码构建独立红证据。
/// </summary>
internal static class ProducerNonBlockingProbe
{
    internal static void Run(string root)
    {
        var path = Path.Combine(root, "all-entry-probe", "aggregate-mod.log");
        AggregateModLogService.Configure(true, path, 3);
        var field = typeof(AggregateModLogService).GetField("_writer", BindingFlags.NonPublic | BindingFlags.Static)!;
        ((StreamWriter)field.GetValue(null)!).Dispose();
        using var stream = new HeldFlushStream();
        field.SetValue(null, new StreamWriter(stream, new UTF8Encoding(false), 1024, true) { AutoFlush = true });
        stream.Arm();
        var starter = new Thread(() => AggregateModLogService.AppendSection("probe", "hold-writer", "entered")) { IsBackground = true };
        using var completed = new CountdownEvent(3);
        var names = new[] { "AppendSection", "AppendAutomation", "BepInEx event" };
        var returned = new bool[3];
        Action[] calls = {
            () => AggregateModLogService.AppendSection("probe", "ordinary", "value"),
            () => AggregateModLogService.AppendAutomation("probe", null, "value"),
            () => Logger.Emit("probe event"),
        };
        var producers = calls.Select((call, index) => new Thread(() =>
        { call(); returned[index] = true; completed.Signal(); }) { IsBackground = true }).ToArray();
        var started = false;
        try
        {
            starter.Start();
            Require(stream.Entered.Wait(TimeSpan.FromSeconds(3)), "探针未进入真实阻塞 Flush。");
            foreach (var producer in producers) producer.Start();
            started = true;
            var allReturned = completed.Wait(TimeSpan.FromSeconds(3));
            Require(!stream.Release.IsSet, "验证前不应解除磁盘阻塞。");
            Require(allReturned, "普通日志入口等待 writer：" + string.Join(", ", names.Where((_, index) => !returned[index])));
            Console.WriteLine("PASS producer probe: ordinary section, automation and BepInEx event returned while real Flush remained held.");
        }
        finally
        {
            stream.Release.Set();
            Require(starter.Join(TimeSpan.FromSeconds(3)), "探针初始线程未释放。");
            if (started) foreach (var producer in producers) Require(producer.Join(TimeSpan.FromSeconds(3)), "探针生产线程未释放。");
            AggregateModLogService.Shutdown();
        }
    }

    private static void Require(bool value, string text) { if (!value) throw new InvalidOperationException(text); }

    private sealed class HeldFlushStream : MemoryStream
    {
        private int _armed;
        internal readonly ManualResetEventSlim Entered = new();
        internal readonly ManualResetEventSlim Release = new();
        internal void Arm() => Interlocked.Exchange(ref _armed, 1);
        public override void Flush()
        {
            if (Interlocked.Exchange(ref _armed, 0) != 0)
            {
                Entered.Set();
                if (!Release.Wait(TimeSpan.FromSeconds(12))) throw new TimeoutException("探针未释放模拟磁盘。");
            }
            base.Flush();
        }
        protected override void Dispose(bool disposing)
        { if (disposing) { Entered.Dispose(); Release.Dispose(); } base.Dispose(disposing); }
    }
}
