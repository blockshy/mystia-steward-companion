using System.Diagnostics;
using System.Text;

namespace MystiaStewardCompanion.Worker;

/// <summary>
/// 单个受控计算子进程。此类只负责有界传输及进程生存期，不排队历史快照；调用方仍只应
/// 维持一个当前计算和最新待处理输入。任何超时、取消、EOF或协议错误都会杀掉旧进程、
/// 清空epoch和组件确认，不会让下一请求误用半同步组件，也不会回退同进程求解。
/// </summary>
public sealed class WorkerProcessClient : IDisposable
{
    private readonly WorkerProcessOptions _options;
    private readonly SemaphoreSlim _flight = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Process? _process;
    private string _session = "", _epoch = "";
    private long _requestId, _lastOrderResultRevision;
    private string?[] _components = new string?[WorkerWireProtocol.ComponentNames.Length];
    private long[] _versions = new long[WorkerWireProtocol.ComponentNames.Length];
    private int _disposed;

    public WorkerProcessClient(WorkerProcessOptions options)
    {
        if (!WorkerBuildIdentity.IsSha256(options.ExpectedBusinessSha256) || !WorkerBuildIdentity.IsSha256(options.ExpectedWorkerSha256)
            || options.RequestTimeout <= TimeSpan.Zero || options.RequestTimeout > TimeSpan.FromMinutes(10))
            throw new ArgumentException("worker-options-invalid", nameof(options));
        _options = options with { WorkerPath = Path.GetFullPath(options.WorkerPath) };
    }

    public string Epoch => Volatile.Read(ref _epoch);
    /// <summary>
    /// 已确认的进程epoch失效时触发，可能来自退出通知、取消线程或调用者线程。
    /// 订阅者只能撤销托管输入版本/唤醒业务循环，不得在此访问Unity或等待主线程。
    /// 先原子清空Epoch再通知；旧进程迟到的Exited不能撤销新进程。通知异常不改变清理结果。
    /// </summary>
    public event Action? Invalidated;
    /// <summary>每次请求捕获一次的诊断开关；不影响候选、结果或进程权限。</summary>
    public bool DiagnosticsEnabled { get; set; }
    public int? ProcessId { get { var process = _process; try { return process is { HasExited: false } ? process.Id : null; } catch (InvalidOperationException) { return null; } } }

    public Task<WorkerResult> EvaluateOrdersAsync(WorkerComponents components, string snapshotJson,
        string rejectedRecipeKeysJson, long inputVersion, CancellationToken cancellationToken = default)
        => EvaluateAsync("orders", components, snapshotJson, rejectedRecipeKeysJson, inputVersion, cancellationToken);

    public Task<WorkerResult> EvaluatePageAsync(WorkerComponents components, string snapshotJson,
        string intentJson, long inputVersion, CancellationToken cancellationToken = default)
        => EvaluateAsync("page", components, snapshotJson, intentJson, inputVersion, cancellationToken);

    private async Task<WorkerResult> EvaluateAsync(string kind, WorkerComponents components, string snapshot,
        string extra, long version, CancellationToken token)
    {
        if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(WorkerProcessClient));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        linked.CancelAfter(_options.RequestTimeout);
        await _flight.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            // 管道取消在不同运行时的完成时机不同；关闭进程使挂起的读写必然以EOF/错误结束。
            using var abort = linked.Token.Register(StopProcess);
            linked.Token.ThrowIfCancellationRequested();
            await EnsureStartedAsync(linked.Token).ConfigureAwait(false);
            var process = _process ?? throw new WorkerProtocolException("worker-process-unavailable");
            var values = new[] { components.CatalogJson, components.PreferencesJson, components.CustomRecipesJson };
            if (values.Any(value => value == null)) throw new ArgumentException("worker-component-null");
            var nextVersions = (long[])_versions.Clone();
            var names = new List<string>(); var sections = new List<byte[]>();
            for (var index = 0; index < values.Length; index++)
            {
                if (string.Equals(values[index], _components[index], StringComparison.Ordinal)) continue;
                nextVersions[index] = checked(nextVersions[index] + 1);
                names.Add(WorkerWireProtocol.ComponentNames[index]); sections.Add(Encoding.UTF8.GetBytes(values[index]));
            }
            var componentUpdates = names.Count;
            names.Add("snapshot"); sections.Add(Encoding.UTF8.GetBytes(snapshot));
            names.Add(kind == "orders" ? "rejected" : "intent"); sections.Add(Encoding.UTF8.GetBytes(extra));
            var id = checked(++_requestId);
            var header = new WorkerWireHeader { Kind = kind, Session = _session, Epoch = _epoch, RequestId = id,
                InputVersion = version, ComponentVersions = nextVersions, Sections = names.ToArray(), DiagnosticsEnabled = DiagnosticsEnabled };
            await WorkerWireProtocol.WriteAsync(process.StandardInput.BaseStream, new(header, sections.ToArray()), linked.Token).ConfigureAwait(false);
            var response = await WorkerWireProtocol.ReadAsync(process.StandardOutput.BaseStream, linked.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("worker-response-eof");
            var reply = response.Header;
            linked.Token.ThrowIfCancellationRequested();
            if (reply.Session != _session || reply.Epoch != _epoch || reply.RequestId != id || reply.InputVersion != version
                || reply.Kind != kind + "-result" || reply.ComponentVersions == null || !reply.ComponentVersions.SequenceEqual(nextVersions)
                || reply.ResultRevision <= 0 || !double.IsFinite(reply.CalculationMs) || reply.CalculationMs < 0
                || !reply.Sections.SequenceEqual(new[] { "display", "summary", "diagnostics" }, StringComparer.Ordinal))
                throw new WorkerProtocolException("worker-response-identity-invalid");
            if (reply.Error != null) throw new WorkerProtocolException("worker-calculation-failed: " + reply.Error);
            if (kind == "orders")
            {
                if (response.Sections[0].Length == 0 && reply.ResultRevision != _lastOrderResultRevision
                    || response.Sections[0].Length > 0 && reply.ResultRevision < _lastOrderResultRevision)
                    throw new WorkerProtocolException("worker-result-revision-invalid");
                _lastOrderResultRevision = reply.ResultRevision;
            }
            else if (response.Sections[0].Length == 0) throw new WorkerProtocolException("worker-page-body-missing");
            // 只有完整回复验证成功才确认已同步组件。异常路径统一清空，下一进程必须重发。
            _components = values; _versions = nextVersions;
            return new(reply.Epoch, id, version, reply.ResultRevision, reply.Reused, reply.CalculationMs,
                response.Sections[0], response.Sections[1], response.Sections[2])
            { ComponentUpdates = componentUpdates, SentBodyBytes = sections.Sum(section => (long)section.Length) };
        }
        catch
        {
            StopProcess();
            if (linked.IsCancellationRequested && !token.IsCancellationRequested && !_stop.IsCancellationRequested)
                throw new TimeoutException("worker-request-timeout");
            token.ThrowIfCancellationRequested();
            _stop.Token.ThrowIfCancellationRequested();
            throw;
        }
        finally { _flight.Release(); }
    }

    private async Task EnsureStartedAsync(CancellationToken token)
    {
        var current = _process;
        if (current != null && !current.HasExited && _epoch.Length != 0) return;
        StopProcess();
        token.ThrowIfCancellationRequested();
        var managedPath = Path.ChangeExtension(_options.WorkerPath, ".dll");
        if (!File.Exists(_options.WorkerPath) || !File.Exists(managedPath)
            || !WorkerBuildIdentity.Same(WorkerBuildIdentity.FileSha256(managedPath), _options.ExpectedWorkerSha256))
            throw new WorkerProtocolException("worker-build-mismatch");
        var businessPath = Path.Combine(Path.GetDirectoryName(managedPath)!, "MystiaStewardCompanion.Business.dll");
        if (!File.Exists(businessPath) || !WorkerBuildIdentity.Same(WorkerBuildIdentity.FileSha256(businessPath), _options.ExpectedBusinessSha256))
            throw new WorkerProtocolException("worker-business-build-mismatch");
        using var parent = Process.GetCurrentProcess();
        var parentStarted = parent.StartTime.ToUniversalTime().Ticks;
        _session = Guid.NewGuid().ToString("N");
        var dll = string.Equals(Path.GetExtension(_options.WorkerPath), ".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo
        {
            FileName = dll ? _options.DotnetPath ?? throw new ArgumentException("worker-dotnet-path-required") : _options.WorkerPath,
            WorkingDirectory = Path.GetDirectoryName(_options.WorkerPath)!, UseShellExecute = false,
            CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        if (dll) start.ArgumentList.Add(_options.WorkerPath);
        foreach (var argument in new[] { "--parent-pid", parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--parent-start", parentStarted.ToString(System.Globalization.CultureInfo.InvariantCulture), "--session", _session,
            "--business-sha256", _options.ExpectedBusinessSha256, "--worker-sha256", _options.ExpectedWorkerSha256 }) start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start };
        if (!process.Start()) { process.Dispose(); throw new WorkerProtocolException("worker-start-failed"); }
        _process = process;
        var processEpoch = "";
        process.Exited += (_, _) =>
        {
            // 引用比较之后线程仍可能被切走；必须以本进程握手值作CAS，不能在恢复时
            // 无条件清空一个后来启动的进程epoch。握手前退出由下方双重检查拒绝。
            RevokeEpoch(Volatile.Read(ref processEpoch));
        };
        process.EnableRaisingEvents = true;
        // 不让异常诊断填满stderr管道；只排空，不缓存输入或把未知文本同步写入游戏日志。
        _ = DrainErrorAsync(process);
        token.ThrowIfCancellationRequested();
        var hello = await WorkerWireProtocol.ReadAsync(process.StandardOutput.BaseStream, token).ConfigureAwait(false)
            ?? throw new EndOfStreamException("worker-handshake-eof");
        var header = hello.Header;
        if (header.Kind != "ready" || header.Session != _session || !Guid.TryParseExact(header.Epoch, "N", out _)
            || header.ParentPid != parent.Id || header.ParentStartTimeUtcTicks != parentStarted || header.Error != null
            || hello.Sections.Length != 0 || !WorkerBuildIdentity.Same(header.BusinessSha256, _options.ExpectedBusinessSha256)
            || !WorkerBuildIdentity.Same(header.WorkerSha256, _options.ExpectedWorkerSha256))
            throw new WorkerProtocolException("worker-handshake-invalid");
        if (process.HasExited || !ReferenceEquals(_process, process)) throw new WorkerProtocolException("worker-exited-during-handshake");
        Volatile.Write(ref processEpoch, header.Epoch);
        Volatile.Write(ref _epoch, header.Epoch);
        // Exited可能恰好发生在前一检查和epoch写入之间；再次观察可防止把死进程重新标为就绪。
        if (process.HasExited || !ReferenceEquals(_process, process))
        {
            RevokeEpoch(header.Epoch); throw new WorkerProtocolException("worker-exited-during-handshake");
        }
    }

    private static async Task DrainErrorAsync(Process process)
    {
        try
        {
            var buffer = new char[256];
            while (await process.StandardError.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false) > 0) { }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>调用方变更安装或结束服务时可显式撤销；不会等待Unity线程或获取业务锁。</summary>
    public void Invalidate() => StopProcess();

    private void StopProcess()
    {
        var expectedEpoch = Volatile.Read(ref _epoch);
        var process = Interlocked.Exchange(ref _process, null);
        RevokeEpoch(expectedEpoch);
        _components = new string?[WorkerWireProtocol.ComponentNames.Length]; _versions = new long[WorkerWireProtocol.ComponentNames.Length]; _lastOrderResultRevision = 0;
        if (process == null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        finally { process.Dispose(); }
    }

    private void RevokeEpoch(string expectedEpoch)
    {
        if (expectedEpoch.Length == 0 || Interlocked.CompareExchange(ref _epoch, "", expectedEpoch) != expectedEpoch) return;
        try { Invalidated?.Invoke(); }
        catch { /* 失效已经原子生效；观察者不能阻止关闭或让旧进程重新取得资格。 */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); StopProcess();
        // 在途异步调用可能仍持有Token/信号量；不提前Dispose它们导致取消被对象异常替换。
    }
}
