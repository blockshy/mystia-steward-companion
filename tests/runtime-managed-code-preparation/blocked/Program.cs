using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using MystiaStewardCompanion.Save;

// 缺失依赖与已加载但含初始化器两种负例必须分别在全新进程执行。
var mode = args.Length == 1 ? args[0] : "missing";
var sentinel = Path.Combine(Path.GetTempPath(), "mystia-preparation-rejection-" + Guid.NewGuid().ToString("N"));
Environment.SetEnvironmentVariable("PREPARATION_REJECTION_SENTINEL", sentinel);
if (mode == "initializer" || mode == "ambiguous") Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "InitializerFixture.dll"));
else if (mode != "missing" && mode != "foreign-context") throw new InvalidOperationException("未知专项模式");
if (mode == "ambiguous" || mode == "foreign-context") new AssemblyLoadContext("duplicate-fixture", isCollectible: false).LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "InitializerFixture.dll"));
if (File.Exists(sentinel)) throw new InvalidOperationException("反射加载阶段意外执行了模块初始化");
using var preparer = new RuntimeManagedCodePreparation(new[] { new RuntimeManagedCodePreparation.Target(typeof(ReferenceTarget).FullName!, "Read") });
for (var index = 0; !preparer.Completed && index < 512; index++) preparer.Tick(true);
var result = preparer.Snapshot;
if (!result.Completed || result.Prepared != 0 || result.Failed != 1 || result.Skipped != 1 || File.Exists(sentinel))
    throw new InvalidOperationException("模块初始化边界未安全关闭：" + JsonSerializer.Serialize(result));
// 收窄后所有外部非框架依赖在更早的纯域证明阶段即拒绝；不需要触碰其初始化器或绑定。
if (!result.LastFailure.Contains("非框架", StringComparison.Ordinal)) throw new InvalidOperationException(result.LastFailure);
Console.WriteLine(JsonSerializer.Serialize(new { Mode = mode, State = result, InitializerExecuted = false }));

internal static class ReferenceTarget
{
    // 该方法永不调用；保留真实外模块引用，使生产审核器检查依赖闭包而非仅检查声明模块。
    public static int Read() => InitializerFixture.Marker.Read();
}
