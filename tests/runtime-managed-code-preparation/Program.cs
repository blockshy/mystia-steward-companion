using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using MystiaStewardCompanion.Save;

// 只包含纯托管哨兵，不引用游戏/Unity。准备绝不通过 Invoke 或假订单驱动业务。
var checks = 0;
void Check(bool condition, string message) { checks++; if (!condition) throw new InvalidOperationException(message); }
Counters.Reset();
// 诊断与测试自身依赖先通过正常功能使用；不主动 Load 依赖图来伪造生产可准备状态。
_ = JsonSerializer.Serialize(new { initialized = true });
_ = Task.Run(() => 1).GetAwaiter().GetResult();
var trustedPlatformPaths = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
// 仅本独立进程暂时隐藏宿主提供的路径，验证无法证明依赖时不会主动加载补救。
AppDomain.CurrentDomain.SetData("TRUSTED_PLATFORM_ASSEMBLIES", null);
var source = new[]
{
    new RuntimeManagedCodePreparation.Target(typeof(ExplicitTarget).FullName!, "First", "Second", "First", "Missing", "Generic", "Native"),
    new RuntimeManagedCodePreparation.Target(typeof(BeforeFieldTarget).FullName!, "Read"),
    new RuntimeManagedCodePreparation.Target(typeof(ReferencingTarget).FullName!, "Read"),
    new RuntimeManagedCodePreparation.Target(typeof(ThrowingTarget).FullName!, "Read"),
    new RuntimeManagedCodePreparation.Target(typeof(GenericTarget<>).FullName!, "Read"),
    new RuntimeManagedCodePreparation.Target(typeof(AbstractTarget).FullName!, "Read"),
    new RuntimeManagedCodePreparation.Target(typeof(string).FullName!, "IsNullOrEmpty")
};
var pureTypes = source.Select(t => t.TypeName).Where(n => n != typeof(string).FullName).Append(typeof(Counters).FullName!).ToArray();
var preparer = new RuntimeManagedCodePreparation(source, pureTypes);
// 构造后修改调用方目录不能修改准备名单。
source[0].Methods[0] = "Injected";
var original = preparer.Snapshot;
Check(preparer.Tick(false) == RuntimeManagedCodePreparation.Step.Paused, "未许可必须暂停");
Check(preparer.Snapshot == original, "暂停不得解析类型/推进状态");
Check(Task.Run(() => preparer.Tick(true)).GetAwaiter().GetResult() == RuntimeManagedCodePreparation.Step.WrongThread, "跨线程不得准备");
Check(preparer.Snapshot == original, "跨线程不得修改所有者状态");
// 先保留正常控制台未加载完整依赖图的反例：生产实现必须关闭预热，而非主动加载依赖。
for (var i = 0; !preparer.Completed && i < 512; i++) preparer.Tick(true);
var unknownClosure = preparer.Snapshot;
Check(unknownClosure.Completed && unknownClosure.Prepared == 0 && unknownClosure.Failed == 1,
    "缺失依赖必须整批安全关闭：" + JsonSerializer.Serialize(unknownClosure));
Check(unknownClosure.LastFailure.Contains("未知依赖", StringComparison.Ordinal), "明确报告未知依赖原因");
Check(Counters.Total == 0, "失败闭包不得执行目标");

// 正例恢复CLR真实 TPA；生产只审核同 CoreLib 目录的框架 PE，不主动 Load 引用。
AppDomain.CurrentDomain.SetData("TRUSTED_PLATFORM_ASSEMBLIES", trustedPlatformPaths);
var frameworkDirectory = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
Check(RuntimeManagedCodePreparation.BuildTrustedPlatformPaths(null, frameworkDirectory).Count == 0, "TPA未知不能猜目录");
Check(RuntimeManagedCodePreparation.BuildTrustedPlatformPaths("relative.dll", frameworkDirectory).Count == 0, "相对TPA路径必须拒绝");
Check(RuntimeManagedCodePreparation.BuildTrustedPlatformPaths(typeof(Program).Assembly.Location, frameworkDirectory).Count == 0, "TPA内应用路径不能冒充框架");
var currentIdentity = typeof(object).Assembly.GetName();
var wrongName = new AssemblyName(currentIdentity.FullName) { Name = "Wrong.Framework.Name" };
var wrongVersion = new AssemblyName(currentIdentity.FullName) { Version = new Version(99, 0, 0, 0) };
var wrongToken = new AssemblyName(currentIdentity.FullName);
wrongToken.SetPublicKeyToken(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
Check(RuntimeManagedCodePreparation.SameIdentity(currentIdentity, currentIdentity), "真实框架身份匹配");
Check(!RuntimeManagedCodePreparation.SameIdentity(currentIdentity, wrongName), "错误名称必须拒绝");
Check(!RuntimeManagedCodePreparation.SameIdentity(currentIdentity, wrongVersion), "不能将低版本框架冒充较高引用");
Check(!RuntimeManagedCodePreparation.SameIdentity(currentIdentity, wrongToken), "错误公钥标记必须拒绝");
source[0].Methods[0] = "First";
preparer = new RuntimeManagedCodePreparation(source, pureTypes);
source[0].Methods[0] = "InjectedAgain";
var steps = new List<string>();
for (var i = 0; !preparer.Completed && i < 512; i++)
{
    var before = preparer.Snapshot;
    var step = preparer.Tick(true);
    var after = preparer.Snapshot;
    if (step == RuntimeManagedCodePreparation.Step.AuditedModule && after.AuditedModules == 1)
    {
        var writeRejected = false;
        try { using var forbidden = new FileStream(typeof(Program).Assembly.Location, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); }
        catch (IOException) { writeRejected = true; }
        Check(writeRejected, "审核后持有只读共享句柄，不能在准备前覆盖已审核文件");
    }
    steps.Add(step.ToString());
    Check(after.Prepared - before.Prepared <= 1, "单 Tick 不得准备多个方法");
    Check(after.AuditedModules - before.AuditedModules <= 1, "单 Tick 不得审核多个模块");
    Check(!(after.Prepared > before.Prepared && after.AuditedModules > before.AuditedModules), "审核与准备不能同 Tick 执行");
    Check(Counters.Total == 0, "准备不得触发目标静态构造/方法体");
    Check(preparer.Tick(false) == RuntimeManagedCodePreparation.Step.Paused && preparer.Snapshot == after, "进入 Work 后立即暂停并保留进度");
}
Check(preparer.Completed, "有限目录必须收敛");
Check(preparer.Snapshot.Failed == 0, "纯测试闭包审核不得失败：" + preparer.Snapshot.LastFailure);
Check(preparer.Snapshot.Prepared == 5, "应只准备5个唯一非泛型托管方法：" + JsonSerializer.Serialize(preparer.Snapshot));
Check(preparer.Snapshot.Skipped == 7, "重复/缺失/泛型/原生/抽象/外模块应明确跳过");
var completed = preparer.Snapshot;
for (var i = 0; i < 10; i++) Check(preparer.Tick(true) == RuntimeManagedCodePreparation.Step.Completed && preparer.Snapshot == completed, "完成状态跨场幂等，不重新编译");
Check(Counters.Total == 0, "全部静态构造/方法体计数必须仍为0");
Check(RuntimeManagedCodePreparation.DefaultTargets().Sum(t => t.Methods.Length) <= 128, "生产名单必须有界");
Check(RuntimeManagedCodePreparation.DefaultTargets().All(t => t.TypeName.StartsWith("MystiaStewardCompanion.Save.", StringComparison.Ordinal)), "生产名单不得包含外部模块");
foreach (var bad in new[] { typeof(ForbiddenOwnCaller), typeof(ForbiddenSignature), typeof(ForbiddenField), typeof(ForbiddenGeneric), typeof(ForbiddenNativeCall), typeof(ForbiddenCatch) })
{
    using var denied = new RuntimeManagedCodePreparation(new[] { new RuntimeManagedCodePreparation.Target(bad.FullName!, "Read") },
        new[] { bad.FullName!, typeof(Counters).FullName!, typeof(ExplicitTarget).FullName! });
    for (var i = 0; !denied.Completed && i < 512; i++) denied.Tick(true);
    Check(denied.Completed && denied.Snapshot.Prepared == 0 && denied.Snapshot.Failed == 1, "IL/签名越过纯范围必须拒绝：" + bad.Name);
    Check(Counters.Total == 0, "拒绝越界前不得执行方法体");
}
// Unmanaged IL 是特意生成的异常元数据。CLR 可在 GetType 时直接拒绝整个类型，
// 因此只把固定名称交给纯 PE 审核，绝不使用 typeof/GetType/Invoke 观察该异常类型。
// 审核必须在类型解析之前拒绝其调用目标，不能把异常标志当作普通托管方法准备。
using (var denied = new RuntimeManagedCodePreparation(
    new[] { new RuntimeManagedCodePreparation.Target("ForbiddenUnmanagedCall", "Read") },
    new[] { "ForbiddenUnmanagedCall", "UnmanagedOnlyTarget", typeof(Counters).FullName! }))
{
    for (var i = 0; !denied.Completed && i < 512; i++) denied.Tick(true);
    Check(denied.Completed && denied.Snapshot.Prepared == 0 && denied.Snapshot.Failed == 1,
        "Unmanaged IL 调用必须在纯元数据审核阶段拒绝");
    Check(Counters.Total == 0, "Unmanaged IL 拒绝不得执行方法体");
}
// 准备器自身位于自定义ALC时，不能假设其Load会遵守默认TPA；即使当前没有重复依赖也拒绝。
var privateContext = new AssemblyLoadContext("preparation-owner-test", isCollectible: true);
var privateAssembly = privateContext.LoadFromAssemblyPath(typeof(Program).Assembly.Location);
var privateType = privateAssembly.GetType(typeof(RuntimeManagedCodePreparation).FullName!, true)!;
var privateEngine = Activator.CreateInstance(privateType, nonPublic: true)!;
var privateStep = privateType.GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(privateEngine, new object[] { true });
var privateState = privateType.GetProperty("Snapshot", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(privateEngine)!;
Check(privateStep!.ToString() == "Failed", "自身自定义ALC必须先拒绝");
Check((int)privateState.GetType().GetProperty("Prepared")!.GetValue(privateState)! == 0, "自身自定义ALC不得准备任何目标");
Check(((string)privateState.GetType().GetProperty("LastFailure")!.GetValue(privateState)!).Contains("自身不在默认加载上下文", StringComparison.Ordinal), "自身ALC拒绝原因明确");
((IDisposable)privateEngine).Dispose();
privateContext.Unload();
Console.WriteLine(JsonSerializer.Serialize(new { Runtime = RuntimeInformation.FrameworkDescription, Checks = checks, UnknownClosure = unknownClosure, State = preparer.Snapshot, Steps = steps, Counters = Counters.Total }));

internal static class Counters
{
    internal static int Total;
    internal static void Reset() => Total = 0;
    internal static int Mark() { Total++; return 7; }
}
internal static class ExplicitTarget
{
    static ExplicitTarget() { Counters.Total++; }
    [MethodImpl(MethodImplOptions.NoInlining)] public static int First() => Counters.Mark();
    [MethodImpl(MethodImplOptions.NoInlining)] public static int Second() => Counters.Mark();
    public static int Generic<T>() => Counters.Mark();
    [DllImport("never_load_this_preparation_fixture")]
    public static extern int Native();
}
internal static class BeforeFieldTarget
{
    internal static readonly int Value = Counters.Mark();
    [MethodImpl(MethodImplOptions.NoInlining)] public static int Read() => Value + Counters.Mark();
}
internal static class ReferencingTarget
{
    [MethodImpl(MethodImplOptions.NoInlining)] public static int Read() => BeforeFieldTarget.Value + Counters.Mark();
}
internal static class ThrowingTarget
{
    static ThrowingTarget() { Counters.Total++; throw new InvalidOperationException("此构造不得执行"); }
    [MethodImpl(MethodImplOptions.NoInlining)] public static int Read() => Counters.Mark();
}
internal static class GenericTarget<T> { public static int Read() => Counters.Mark(); }
internal abstract class AbstractTarget { public abstract int Read(); }
internal sealed class OutsidePureType { public static int Read() => Counters.Mark(); }
internal sealed class OutsidePureException : Exception { }
internal static class ForbiddenOwnCaller { public static int Read() => OutsidePureType.Read(); }
internal static class ForbiddenSignature { public static int Read(OutsidePureType value) => Counters.Mark(); }
internal static class ForbiddenField { private static OutsidePureType? _value = null; public static int Read() => _value == null ? 1 : 2; }
internal static class ForbiddenGeneric { public static int Read() => new List<OutsidePureType>().Count; }
internal static class ForbiddenNativeCall { public static int Read() => ExplicitTarget.Native(); }
internal static class UnmanagedOnlyTarget
{
    [MethodImpl(MethodImplOptions.Unmanaged)] public static int Unmanaged() => Counters.Mark();
}
internal static class ForbiddenUnmanagedCall { public static int Read() => UnmanagedOnlyTarget.Unmanaged(); }
internal static class ForbiddenCatch
{
    public static int Read() { try { return Counters.Mark(); } catch (OutsidePureException) { return 1; } }
}
