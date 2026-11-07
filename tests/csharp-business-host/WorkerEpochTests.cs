using System.Diagnostics;
using System.Text.Json;
using BepInEx.Logging;
using MystiaStewardCompanion.LocalApi;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 杀掉真实计算子进程，同时将真实宿主生成的请求停在模拟Unity队列中。必须由生产epoch
/// 门禁拒绝迟到命令；不通过手动改快照、撤销租约或测试内伪造false来绕过被测边界。
/// </summary>
internal static class WorkerEpochTests
{
    internal static async Task Run(JsonElement profile)
    {
        var root = Path.GetFullPath(Path.Combine("temp", "worker-epoch-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(root);
        var log = Logger.CreateLogSource("worker-epoch-offline");
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource<OrderPreparationRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var effects = 0;
        var host = new LocalApiServer(root, log, request =>
        {
            entered.TrySetResult(request);
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("未释放隔离队列。");
            var allowed = request.IsBusinessInputCurrent?.Invoke() == true;
            if (allowed) Interlocked.Increment(ref effects);
            var result = new OrderPreparationResult { Ok = allowed };
            result.Automation.Outcome = "cancelled";
            result.Automation.ReasonCode = "business-input-stale";
            returned.TrySetResult(allowed);
            return result;
        });
        var checks = 0;
        void Check(bool value, string message) { checks++; if (!value) throw new InvalidOperationException(message); }
        static async Task Until(Func<bool> condition, string message)
        {
            var until = Environment.TickCount64 + 10000;
            while (!condition()) { if (Environment.TickCount64 > until) throw new TimeoutException(message); await Task.Delay(10); }
        }
        try
        {
            const string client = "11111111-1111-1111-1111-111111111111";
            var authority = host.Authority.Register(client, "epoch", new CompanionDeviceRegisterRequest
            { ProtocolVersion = 1, ProfileSchemaVersion = CompanionDeviceAuthorityStore.ProfileSchemaVersion,
                Platform = "windows", AppVersion = "offline", Profile = profile }, DateTime.UtcNow);
            host.Publish(LeaseExpiryTests.Snapshot(), LeaseExpiryTests.Catalog());
            host.Start();
            await Until(() => J.Bool(host.Status()["isCurrent"]), "首次子进程没有发布当前结果。");
            var oldEpoch = host.WorkerEpochForTest;
            var oldVersion = host.InputVersion;
            host.GrantLease(client, authority.AuthorityRevision, TimeSpan.FromSeconds(30));
            var request = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Check(request.IsBusinessInputCurrent?.Invoke() == true, "排队时应具有真实许可。");
            host.KillWorkerForTest();
            await Until(() => host.WorkerEpochForTest.Length == 0, "自然退出未撤销epoch。");
            Check(host.InputVersion > oldVersion, "退出未唤醒并撤销业务输入版本。");
            Check(host.HasLease && request.IsBusinessInputCurrent?.Invoke() == false,
                "有效租约不能追认退出子进程对应的旧命令。");
            Check(!J.Bool(host.Status()["isCurrent"]), "退出后旧正文被标为可执行当前结果。");
            // 只在已验证原许可失效之后撤销租约，防止恢复的新帧干扰旧请求零副作用计数。
            host.ExpireLease(); release.Set();
            Check(!await returned.Task.WaitAsync(TimeSpan.FromSeconds(5)) && effects == 0,
                "旧请求恢复时不得执行任何模拟副作用。");
            await Until(() => J.Bool(host.Status()["isCurrent"]) && host.WorkerEpochForTest != oldEpoch,
                "重启后没有从完整同步恢复新epoch当前结果。");
            Check(request.IsBusinessInputCurrent?.Invoke() == false && effects == 0,
                "子进程恢复不能复活旧命令。");
            Console.WriteLine($"PASS worker epoch: {checks} assertions; real exit, queued permit rejection, resync and no replay.");
        }
        finally
        {
            release.Set(); await host.Stop(); Logger.Sources.Remove(log);
            if (root.StartsWith(Path.GetFullPath("temp") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(root, true);
        }
    }
}

namespace MystiaStewardCompanion.LocalApi
{
    internal sealed partial class LocalApiServer
    {
        internal string WorkerEpochForTest => _businessWorker?.Epoch ?? "";
        internal void KillWorkerForTest()
        {
            using var process = Process.GetProcessById(_businessWorker?.ProcessId
                ?? throw new InvalidOperationException("测试未启动真实子进程。"));
            process.Kill(entireProcessTree: true);
        }
    }
}
