using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Worker;
using MystiaStewardCompanion.WorkerHost;

// 计算进程只能由准确父进程启动；stdout为私有二进制协议，绝不输出普通控制台日志。
try
{
    if (args.Length != 10) throw new WorkerProtocolException("worker-launch-arguments-invalid");
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index += 2)
        if (!options.TryAdd(args[index], args[index + 1])) throw new WorkerProtocolException("worker-launch-argument-duplicate");
    if (!options.Keys.OrderBy(key => key, StringComparer.Ordinal).SequenceEqual(new[]
        { "--business-sha256", "--parent-pid", "--parent-start", "--session", "--worker-sha256" }, StringComparer.Ordinal)
        || !int.TryParse(options["--parent-pid"], NumberStyles.None, CultureInfo.InvariantCulture, out var parentPid) || parentPid <= 0
        || !long.TryParse(options["--parent-start"], NumberStyles.None, CultureInfo.InvariantCulture, out var parentStart)
        || !Guid.TryParseExact(options["--session"], "N", out _))
        throw new WorkerProtocolException("worker-launch-identity-invalid");
    var session = options["--session"];
    using var parent = Process.GetProcessById(parentPid);
    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != parentStart)
        throw new WorkerProtocolException("worker-parent-identity-invalid");
    var businessHash = WorkerBuildIdentity.FileSha256(typeof(OrderRecommendationService).Assembly.Location);
    var workerHash = WorkerBuildIdentity.FileSha256(Assembly.GetExecutingAssembly().Location);
    if (!WorkerBuildIdentity.Same(businessHash, options["--business-sha256"])
        || !WorkerBuildIdentity.Same(workerHash, options["--worker-sha256"]))
        throw new WorkerProtocolException("worker-launch-build-mismatch");
    var epoch = Guid.NewGuid().ToString("N");
    using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
    using var lifetime = new CancellationTokenSource();
    // EOF通常先到；父PID与启动时间监测额外防止继承管道残留或PID复用留下孤儿计算进程。
    _ = Task.Run(async () =>
    {
        try
        {
            while (!lifetime.IsCancellationRequested)
            {
                await Task.Delay(500, lifetime.Token).ConfigureAwait(false);
                if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != parentStart) Environment.Exit(0);
            }
        }
        catch (OperationCanceledException) { }
        catch { Environment.Exit(0); }
    });
    await WorkerWireProtocol.WriteAsync(output, new(new WorkerWireHeader { Kind = "ready", Session = session,
        Epoch = epoch, ParentPid = parentPid, ParentStartTimeUtcTicks = parentStart,
        BusinessSha256 = businessHash, WorkerSha256 = workerHash }, Array.Empty<byte[]>()), lifetime.Token);
    var engine = new WorkerHostEngine();
    long previousRequestId = 0;
    while (await WorkerWireProtocol.ReadAsync(input, lifetime.Token) is { } request)
    {
        var header = request.Header;
        if (header.Session != session || header.Epoch != epoch || header.RequestId <= previousRequestId
            || header.Kind is not ("orders" or "page")) throw new WorkerProtocolException("worker-request-identity-invalid");
        previousRequestId = header.RequestId;
        // 纯业务段内不await，ThreadStatic诊断接收器与当前线程分配的口径因此稳定。
        var response = engine.Evaluate(request);
        await WorkerWireProtocol.WriteAsync(output, response, lifetime.Token);
    }
    lifetime.Cancel();
    return 0;
}
catch (Exception exception)
{
    // 不回显请求、目录、配置或令牌。父进程收到EOF后统一使结果失效并按需重建。
    await Console.Error.WriteLineAsync("worker-stopped:" + exception.GetType().Name);
    return 1;
}
