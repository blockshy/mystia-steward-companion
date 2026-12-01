using System.Diagnostics;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;

namespace MystiaStewardCompanion.Save;

/// <summary>
/// 在调用方明确许可的菜单/准备阶段，逐帧准备有限的本 Mod 托管方法。
/// 不执行目标、构造对象、运行静态构造或加载缺失程序集；进入经营后许可撤销即暂停。
/// </summary>
/// <remarks>
/// PrepareMethod 会激活引用模块，不能仅凭目标声明在本 Mod 就视为无副作用。
/// 因此先审核限定纯类型的实际IL/签名依赖，只允许指定纯DTO与BCL；
/// 框架再用 CLR 的精确 TPA 路径分帧只读审核，不把本 Mod 的无关原生引用当作可准备范围。
/// 除当前正在执行的自身模块外，所有依赖必须无模块初始化器。未知/缺失/多模块依赖
/// 使本批安全关闭。审核结果仅供本实例使用，不跨进程或卸载上下文复用。
/// 方法体的 CLR 类型初始化仍留给真实调用；这里不提前读取游戏/Unity 单例或 IL2CPP 包装对象。
/// </remarks>
internal sealed partial class RuntimeManagedCodePreparation : IDisposable
{
    internal enum Step { Paused, WrongThread, AuditedModule, ResolvedType, Prepared, Skipped, Failed, Completed }
    internal sealed record Target(string TypeName, params string[] Methods);
    internal sealed record State(int OwnerThreadId, bool Completed, int Prepared, int Skipped, int Failed,
        int Pending, int AuditedModules, string LastItem, string LastFailure, double ElapsedMs, double JitMs);

    private const int MaximumModules = 256;
    private const int MaximumMethods = 128;
    private readonly int _ownerThreadId = Environment.CurrentManagedThreadId;
    private readonly Module _ownModule = typeof(RuntimeManagedCodePreparation).Module;
    private readonly Target[] _targets;
    private readonly HashSet<string> _pureTypeNames;
    private sealed record AuditUnit(string Path, Assembly? Loaded, AssemblyName Expected);
    private readonly Queue<AuditUnit> _modules = new();
    private readonly Dictionary<string, AssemblyName?> _seenModules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<AssemblyName>> _pendingIdentities = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileStream> _verifiedFiles = new();
    private readonly Dictionary<string, string> _verifiedHashes = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string>? _trustedPlatformPaths;
    private readonly Queue<MethodInfo> _methods = new();
    private readonly HashSet<int> _seenMethods = new();
    private int _targetIndex, _prepared, _skipped, _failed, _auditedModules;
    private bool _auditStarted, _auditFinished, _completed;
    private string _lastItem = "", _lastFailure = "";
    private double _elapsedMs, _jitMs;
    private State _snapshot;

    internal RuntimeManagedCodePreparation() : this(DefaultTargets(), new[]
    {
        "MystiaStewardCompanion.Save.RuntimeNormalOrderProjection",
        "MystiaStewardCompanion.Core.NormalBusinessOrder"
    }) { }

    /// <summary>仅测试传入同模块声明名；运行时模块始终固定为本类所在模块，不能注入外部句柄。</summary>
    internal RuntimeManagedCodePreparation(Target[] targets, string[]? pureTypeNames = null)
    {
        // 防止测试或未来调用者修改排队数组；配置数量有硬上限，不接受动态无限目录。
        if (targets.Length > MaximumMethods || targets.Sum(t => t.Methods.Length) > MaximumMethods)
            throw new ArgumentOutOfRangeException(nameof(targets));
        _targets = targets.Select(t => new Target(t.TypeName, (string[])t.Methods.Clone())).ToArray();
        _pureTypeNames = new HashSet<string>(pureTypeNames ?? targets.Select(t => t.TypeName), StringComparer.Ordinal);
        if (_pureTypeNames.Count > 16)
            throw new ArgumentOutOfRangeException(nameof(pureTypeNames));
        _snapshot = MakeSnapshot();
    }

    internal State Snapshot => Volatile.Read(ref _snapshot);
    internal bool Completed => Snapshot.Completed;

    /// <summary>
    /// 每次最多审核一个模块、解析一个显式类型，或准备一个方法；三个动作不会在同一 Tick 连做。
    /// 该上限不能中断一次 JIT，故调用方必须在 Main/loadedDay/Prep 许可阶段调用，Work 不调用准备。
    /// </summary>
    internal Step Tick(bool permitted)
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId) return Step.WrongThread;
        if (!permitted) return Step.Paused;
        if (_completed) return Step.Completed;
        var started = Stopwatch.GetTimestamp();
        var jitStarted = JitInfo.GetCompilationTime(currentThread: true);
        Step step;
        try
        {
            if (!_auditStarted)
            {
                _auditStarted = true;
                // 自定义 ALC 的 Load 可以优先于默认框架回退返回另一份 PE；只读 TPA
                // 不能证明那条绑定。当前 BepInEx 使用默认 LoadFrom，其他宿主保守拒绝。
                if (!ReferenceEquals(AssemblyLoadContext.GetLoadContext(_ownModule.Assembly), AssemblyLoadContext.Default))
                    throw new InvalidOperationException("准备器自身不在默认加载上下文");
                EnqueueModule(new AuditUnit(_ownModule.Assembly.Location, _ownModule.Assembly, _ownModule.Assembly.GetName()));
            }
            if (!_auditFinished)
            {
                AuditNextModule();
                _auditFinished = _modules.Count == 0;
                step = Step.AuditedModule;
            }
            else if (_methods.Count != 0)
            {
                var method = _methods.Dequeue();
                _lastItem = method.DeclaringType!.FullName + "." + method.Name;
                // 再次核验句柄来源与实现种类；不接收动态生成、原生、抽象或开放泛型方法。
                if (!IsEligible(method)) { _skipped++; step = Step.Skipped; }
                else { RuntimeHelpers.PrepareMethod(method.MethodHandle); _prepared++; step = Step.Prepared; }
            }
            else if (_targetIndex < _targets.Length)
            {
                ResolveNextType();
                step = Step.ResolvedType;
            }
            else { _completed = true; ReleaseVerifiedFiles(); step = Step.Completed; }
        }
        catch (Exception ex)
        {
            _failed++;
            // 只保留一条短原因和累计计数；不在 Tick 写盘，也不把 Exception/反射树无限驻留。
            _lastFailure = Limit(_lastItem + ": " + ex.GetType().Name + ": " + ex.Message);
            if (!_auditFinished)
            {
                // 依赖证明失败，任何方法都不应尝试 Prepare；明确记 skipped，不冒充准备成功。
                _skipped += _targets.Sum(t => t.Methods.Length);
                _modules.Clear();
                _completed = true;
                ReleaseVerifiedFiles();
            }
            step = Step.Failed;
        }
        _elapsedMs += (Stopwatch.GetTimestamp() - started) * 1000d / Stopwatch.Frequency;
        _jitMs += Math.Max(0, (JitInfo.GetCompilationTime(currentThread: true) - jitStarted).TotalMilliseconds);
        Volatile.Write(ref _snapshot, MakeSnapshot());
        return step;
    }

    private State MakeSnapshot() => new(_ownerThreadId, _completed, _prepared, _skipped, _failed,
        _completed ? 0 : _modules.Count + _methods.Count + _targets.Length - _targetIndex,
        _auditedModules, _lastItem, _lastFailure, _elapsedMs, _jitMs);

    private void AuditNextModule()
    {
        var unit = _modules.Dequeue();
        var assembly = unit.Loaded;
        _lastItem = unit.Expected.Name ?? "unknown-module";
        if (assembly != null && (assembly.IsDynamic || assembly.GetLoadedModules().Length != 1))
            throw new InvalidOperationException("拒绝动态或多模块程序集");
        var module = assembly?.ManifestModule;
        var path = unit.Path;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new InvalidOperationException("已加载模块缺少可审核文件");
        var before = new FileInfo(path);
        var length = before.Length;
        var modified = before.LastWriteTimeUtc;
        if (length <= 0 || length > 128L * 1024 * 1024)
            throw new InvalidOperationException("模块文件长度超出审核界限");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var retained = false;
        try
        {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata) throw new InvalidOperationException("模块没有托管元数据");
        var metadata = pe.GetMetadataReader();
        // GetModules可能加载尚未加载的netmodule；只读File表拒绝额外托管模块，
        // 同样覆盖尚未加载的TPA程序集，不能为审核主动激活模块。
        if (metadata.AssemblyFiles.Any(h => metadata.GetAssemblyFile(h).ContainsMetadata))
            throw new InvalidOperationException("拒绝附加托管模块");
        if (module != null && metadata.GetGuid(metadata.GetModuleDefinition().Mvid) != module.ModuleVersionId)
            throw new InvalidOperationException("磁盘与已加载模块 MVID 不一致");
        var definition = metadata.GetAssemblyDefinition();
        var actualName = new AssemblyName { Name = metadata.GetString(definition.Name), Version = definition.Version,
            CultureName = definition.Culture.IsNil ? "" : metadata.GetString(definition.Culture) };
        actualName.SetPublicKey(metadata.GetBlobBytes(definition.PublicKey));
        if (_pendingIdentities[unit.Path].Any(expected => !SameIdentity(actualName, expected)))
            throw new InvalidOperationException("模块名称/公钥标记/版本与引用不一致");
        // ECMA-335 的首个 TypeDef 是全局 <Module>；不扫描整张类型目录，更不 GetTypes。
        var global = metadata.GetTypeDefinition(metadata.TypeDefinitions.First());
        if (metadata.GetString(global.Name) != "<Module>") throw new InvalidOperationException("全局模块定义未知");
        if (module != _ownModule && global.GetMethods().Any(h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == ".cctor"))
            throw new InvalidOperationException("依赖带模块初始化器，拒绝提前激活");
        // 自身模块只读取固定纯类型实际使用的依赖，避免把未触达的BepInEx/interop版本
        // 不匹配当成安全依据。框架本身则审核其完整引用闭包，不调用Assembly.Load。
        var references = module == _ownModule
            ? ReadPureTypeReferences(pe, metadata).AsEnumerable() : metadata.AssemblyReferences;
        var loaded = AppDomain.CurrentDomain.GetAssemblies();
        EnsureTrustedPlatformPaths();
        foreach (var handle in references)
        {
            var definitionReference = metadata.GetAssemblyReference(handle);
            var reference = new AssemblyName { Name = metadata.GetString(definitionReference.Name), Version = definitionReference.Version,
                CultureName = definitionReference.Culture.IsNil ? "" : metadata.GetString(definitionReference.Culture) };
            if ((definitionReference.Flags & AssemblyFlags.PublicKey) != 0) reference.SetPublicKey(metadata.GetBlobBytes(definitionReference.PublicKeyOrToken));
            else reference.SetPublicKeyToken(metadata.GetBlobBytes(definitionReference.PublicKeyOrToken));
            if (reference.Name == null || !_trustedPlatformPaths!.TryGetValue(reference.Name, out var frameworkPath))
                throw new InvalidOperationException("纯托管准备范围拒绝非框架或未知依赖：" + reference.Name);
            var matches = loaded.Where(a => !a.IsDynamic && SameIdentity(a.GetName(), reference)).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException("依赖身份有歧义：" + reference.Name);
            if (matches.Length == 1)
            {
                var candidate = matches[0];
                if (!ReferenceEquals(AssemblyLoadContext.GetLoadContext(candidate), AssemblyLoadContext.Default)
                    || !string.Equals(candidate.Location, frameworkPath, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("框架依赖加载上下文或精确TPA路径不符：" + reference.Name);
                EnqueueModule(new AuditUnit(candidate.Location, candidate, reference));
            }
            else
            {
                // 上方已排除所有外部模块；未加载的框架也只审核精确TPA文件，不补加载。
                EnqueueModule(new AuditUnit(frameworkPath, null, reference));
            }
        }
        var after = new FileInfo(path);
        // 引用遍历可能遇到自引用，为当前待审路径追加更高版本要求，必须在提交前复核。
        if (_pendingIdentities[unit.Path].Any(expected => !SameIdentity(actualName, expected)))
            throw new InvalidOperationException("追加引用的模块身份不一致");
        if (length != after.Length || modified != after.LastWriteTimeUtc
            || (assembly != null && (assembly.ManifestModule != module || assembly.Location != path)))
            throw new InvalidOperationException("审核期间模块文件身份改变");
        stream.Position = 0;
        using var hasher = SHA256.Create();
        _verifiedHashes[path] = Convert.ToHexString(hasher.ComputeHash(stream));
        _seenModules[path] = actualName;
        _pendingIdentities.Remove(path);
        // 持有 FileShare.Read 句柄直到完成/关闭，Windows 不允许审核后写入或替换该文件。
        // SHA 仅固定本次输入，不声称验证发行商签名；缓存上限为256个纯文件句柄。
        _verifiedFiles.Add(stream);
        retained = true;
        _auditedModules++;
        }
        finally { if (!retained) stream.Dispose(); }
    }

    private void EnsureTrustedPlatformPaths() => _trustedPlatformPaths ??= BuildTrustedPlatformPaths(
        AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string,
        Path.GetDirectoryName(typeof(object).Assembly.Location)!);

    private void EnqueueModule(AuditUnit unit)
    {
        if (_seenModules.TryGetValue(unit.Path, out var audited))
        {
            if (audited != null && !SameIdentity(audited, unit.Expected)) throw new InvalidOperationException("重复引用身份不一致");
            if (audited == null)
            {
                var expected = _pendingIdentities[unit.Path];
                if (expected.Count >= 256) throw new InvalidOperationException("单模块引用身份数量超限");
                expected.Add(unit.Expected);
            }
            return;
        }
        if (_seenModules.Count >= MaximumModules) throw new InvalidOperationException("依赖闭包超过固定审核上限");
        _seenModules.Add(unit.Path, null);
        _pendingIdentities.Add(unit.Path, new List<AssemblyName> { unit.Expected });
        _modules.Enqueue(unit);
    }

    /// <summary>纯路径筛选，测试覆盖缺失/错误根/重名；真正身份与模块初始化器在独立审核 Tick 验证。</summary>
    internal static Dictionary<string, string> BuildTrustedPlatformPaths(string? raw, string frameworkDirectory)
    {
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return paths;
        var root = Path.GetFullPath(frameworkDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        foreach (var item in raw.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(item)) continue;
            var full = Path.GetFullPath(item);
            if (!string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) continue;
            var name = Path.GetFileNameWithoutExtension(full);
            if (paths.TryGetValue(name, out var existing) && !string.Equals(existing, full, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("可信平台路径重名");
            paths[name] = full;
        }
        return paths;
    }

    internal static bool SameIdentity(AssemblyName actual, AssemblyName requested) =>
        string.Equals(actual.Name, requested.Name, StringComparison.Ordinal)
        && string.Equals(actual.CultureName ?? "", requested.CultureName ?? "", StringComparison.Ordinal)
        && actual.Version >= requested.Version
        && (actual.GetPublicKeyToken() ?? Array.Empty<byte>()).SequenceEqual(requested.GetPublicKeyToken() ?? Array.Empty<byte>());

    private void ReleaseVerifiedFiles()
    {
        foreach (var stream in _verifiedFiles)
        {
            try { stream.Dispose(); }
            catch { /* 单个诊断证明句柄清理失败也继续释放其余句柄，不能阻断真实控制器销毁。 */ }
        }
        _verifiedFiles.Clear();
        _verifiedHashes.Clear();
    }

    /// <summary>由固定所有者在卸载/关闭时释放纯托管文件证明；不能与其他线程并发推进准备。</summary>
    public void Dispose()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId) return;
        _completed = true;
        _modules.Clear();
        _methods.Clear();
        ReleaseVerifiedFiles();
        Volatile.Write(ref _snapshot, MakeSnapshot());
    }

    private void ResolveNextType()
    {
        var target = _targets[_targetIndex++];
        _lastItem = target.TypeName;
        if (!_pureTypeNames.Contains(target.TypeName)) { _skipped += target.Methods.Length; return; }
        var type = _ownModule.GetType(target.TypeName, throwOnError: false, ignoreCase: false);
        if (type == null || type.Module != _ownModule) { _skipped += target.Methods.Length; return; }
        var declared = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        foreach (var name in target.Methods)
        {
            var matches = declared.Where(m => m.Name == name).OrderBy(m => m.MetadataToken).ToArray();
            if (matches.Length == 0) { _skipped++; continue; }
            foreach (var method in matches)
            {
                if (!IsEligible(method) || !_seenMethods.Add(method.MetadataToken)) { _skipped++; continue; }
                if (_seenMethods.Count > MaximumMethods) throw new InvalidOperationException("准备句柄超过固定上限");
                _methods.Enqueue(method);
            }
        }
    }

    private bool IsEligible(MethodInfo method) => method.Module == _ownModule
        && method.DeclaringType?.Module == _ownModule && !method.IsAbstract && !method.IsGenericMethod
        && !method.ContainsGenericParameters && !method.IsConstructor
        && (method.Attributes & MethodAttributes.PinvokeImpl) == 0
        && (method.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.CodeTypeMask | MethodImplAttributes.ManagedMask)) == 0
        && method.GetMethodBody() != null;

    private static string Limit(string value) => value.Length <= 512 ? value : value[..512];

    /// <summary>显式热入口目录。新增项须审核真实调用范围；禁止通配符、全程序集方法枚举及外部包装器。</summary>
    internal static Target[] DefaultTargets() => new[]
    {
        new Target("MystiaStewardCompanion.Save.RuntimeNormalOrderProjection", "Project", "Merge", "BuildOrderKey", "IsSpecificName")
    };
}
