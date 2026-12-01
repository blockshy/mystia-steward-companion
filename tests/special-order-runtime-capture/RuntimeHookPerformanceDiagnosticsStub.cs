namespace MystiaStewardCompanion.Save;

/// <summary>
/// 生命周期专项只验证真实Capture与原生边界替身；性能采样实现由独立Hook诊断专项覆盖。
/// 这里保留准确调用形状，不执行时间测量、Unity读取或Harmony注入。
/// </summary>
internal static class RuntimeHookPerformanceDiagnostics
{
    public static Scope Measure(string scope, long businessGeneration = 0, long lifecycleSequence = 0, string? orderSource = null) => default;
    public static void RecordOrderBirth(string key, string source, long generation, long lifecycle) { }
    internal readonly struct Scope : IDisposable { public void Dispose() { } }
}
