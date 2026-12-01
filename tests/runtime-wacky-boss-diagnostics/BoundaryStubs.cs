// 只模拟主线程反射/经营上下文和日志边界。每一次读取都记录调用线程及调用序号，
// 便于发现改变读取顺序、重复读取、异步逃逸或将诊断异常传回动作的问题。
internal static class Boundary
{
    public static readonly List<string> Reads = new();
    public static readonly List<string> Scopes = new();
    public static readonly Dictionary<string, int> Visits = new();
    public static int Owner;
    public static string Fault = "";
    public static Action<string>? OnScope;
    public static void Reset()
    {
        Reads.Clear(); Scopes.Clear(); Visits.Clear(); Fault = ""; OnScope = null;
        Owner = Environment.CurrentManagedThreadId;
        AggregateModLogService.Enabled = true;
        AggregateModLogService.Failures = 0;
        RuntimeSpecialBusinessContextService.Phase3 = true;
        RuntimeSpecialBusinessContextService.Broken = true;
        SpecialBusinessDiagnostics.Output.Clear();
    }
    public static void Visit(string name, bool scope = false)
    {
        if (Owner != Environment.CurrentManagedThreadId) throw new InvalidOperationException("Read escaped main test thread");
        Visits.TryGetValue(name, out var count);
        Visits[name] = ++count;
        var token = name + "#" + count;
        (scope ? Scopes : Reads).Add(token);
        if (scope) OnScope?.Invoke(name);
        if (Fault == token) throw new InvalidOperationException("Injected:" + token);
    }
}

internal sealed class RuntimeNode
{
    public string Name { get; }
    public Dictionary<string, object?> Members { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?> Methods { get; } = new(StringComparer.Ordinal);
    public RuntimeNode(string name) => Name = name;
}

internal sealed class OrderPreparationRequest
{
    public string SpecialBusinessRole { get; set; } = WackyCookingCompetitionRuntimePolicy.KoishiBossRole;
    public int DeskCode { get; set; } = 2;
    public string OrderKey { get; set; } = "order:exact";
    public string TraceId { get; set; } = "trace:exact";
    public int? GuestId { get; set; } = 42;
    public string GuestName { get; set; } = "恋恋";
    public string FoodTag { get; set; } = "不可思议";
    public string BeverageTag { get; set; } = "清酒";
    public int MatchFoodId { get; set; } = 101;
    public int MatchBeverageId { get; set; } = 201;
    public int FoodId { get; set; } = 102;
    public int BeverageId { get; set; } = 202;
    public string RecipeName { get; set; } = "料理";
    public string BeverageName { get; set; } = "酒水";
}
internal sealed record RuntimeOrderMatch(object? Controller, object? Order, string Diagnostic);

internal static class DiagnosticRuntime
{
    public static readonly object AutomationCookingJobLock = new();
    public static object? ReadMember(object? node, string member)
    {
        var value = (RuntimeNode)node!;
        Boundary.Visit("read:" + value.Name + ":" + member);
        return value.Members.GetValueOrDefault(member);
    }
    public static object? TryInvokeInstanceValue(object? node, string method)
    {
        var value = (RuntimeNode)node!;
        Boundary.Visit("invoke:" + value.Name + ":" + method);
        return value.Methods.GetValueOrDefault(method);
    }
    public static int ToInt(object? value, int fallback) => int.TryParse(value?.ToString(), out var number) ? number : fallback;
    public static object? ReadOrderServedFood(object order) => ReadMember(order, "ServFood");
    public static object? ReadOrderServedBeverage(object order) => ReadMember(order, "ServBeverage");
}

internal static class RuntimeSpecialBusinessContextService
{
    public static bool Phase3;
    public static bool Broken;
    public static bool IsActiveWackyPhase(string phase) { Boundary.Visit("context.phase:" + phase); return Phase3; }
    public static bool IsWackyKoishiShieldBroken { get { Boundary.Visit("context.shield"); return Broken; } }
    public static string Status { get { Boundary.Visit("context.status"); return "Phase3; exact-current-state"; } }
}

internal static class AggregateModLogService
{
    public static bool Enabled;
    public static int Failures;
    public static void RecordFactFreezeFailure() => Failures++;
}

internal static partial class SpecialBusinessDiagnostics
{
    public static readonly List<string[]> Output = new();
    private static string ObjectKey(object value)
    {
        var node = (RuntimeNode)value;
        Boundary.Visit("objectKey:" + node.Name);
        return node.Name;
    }
    public static void AppendWackySnapshot(string title, IEnumerable<string> lines)
    {
        Boundary.Visit("enqueue");
        Output.Add(new[] { title }.Concat(lines).ToArray());
    }
}

internal static class RuntimePerformanceDiagnostics
{
    // 计时器在本专项只观察作用域进入/退出及故障屏障；真实计时/JIT精度由独立专项验证。
    public static Scope MeasureStage(string key)
    {
        Boundary.Visit("begin:" + key, scope: true);
        return new Scope(key);
    }
    public readonly struct Scope : IDisposable
    {
        private readonly string _key;
        public Scope(string key) => _key = key;
        public void Dispose() => Boundary.Visit("end:" + _key, scope: true);
    }
}
