using System.Text.Json;

// 测试主体由 generate.mjs 从实际源码提取。替身只观察同步边界，不创建 Unity 对象或调用原生游戏。
var scenarios = new List<Scenario>
{
    new("normal"), new("yuuma") { Yuuma = true }, new("no-extra") { Extras = Array.Empty<int>() },
    new("no-ingredients") { Extras = Array.Empty<int>(), BaseIngredients = Array.Empty<int>() },
    new("unbound") { Bound = false }, new("existing-job") { ExistingJob = true },
    new("too-many") { Extras = new[] { 6, 7, 8, 9, 10 } },
    new("selection-wait") { Selection = "waiting" }, new("selection-fail") { Selection = "failed" },
    new("selection-null-controller") { Selection = "null-controller" },
    new("selection-null-state") { Selection = "null-state" },
    new("base-food-fallback") { Fault = "result#1", Extras = Array.Empty<int>() },
    new("ownership-wrong-mutation") { Ownership = "mutation" },
    new("ownership-incomplete") { Ownership = "incomplete" },
    new("ownership-replaced-after-callback") { Ownership = "replaced" },
    new("qte-skipped") { QteSkipped = true },
    new("manager-unavailable") { Fault = "manager#1" },
    new("callback-soft-failure") { Fault = "callback#1" },
};

// 每一个可恢复的原生读取/校验失败，以及两次校验和四次拓扑租约各自失败，都必须短路正确。
foreach (var fault in new[]
{
    "recipe#1", "baseFood#1", "topology.acquire#1", "reservation#1", "result#1", "mizuchi#1",
    "tracker.attach#1", "pointer.controller#1", "pointer.recipe#1", "cooker.validate#1", "darkCuisine#1",
    "inventory#1", "targetRevision#1", "topology.validate#1", "lifecycle:before-ingredient-deduction#1",
    "cooker.validate#2", "topology.validate#2", "lifecycle:immediately-before-set-cook#1", "ownership#1",
    "topology.validate#3", "topology.validate#4", "start.validate#1", "ownership#2",
}) scenarios.Add(new("reject:" + fault) { Fault = fault, Yuuma = true });

// 覆盖有捕获屏障的故障，也覆盖原实现选择向调用者抛出的异常；不能借拆分吞掉异常。
foreach (var fault in new[]
{
    "recipe#1", "baseFood#1", "findJob#1", "selection#1", "result#1", "mizuchi#1", "inventory#1",
    "deduct:1#1", "deduct:2#1", "deduct:3#1", "SetCook#1", "ownership#1", "qte#1",
    "StartCookCountDown#1", "callback#1", "start.validate#1", "ownership#2", "register#1",
}) scenarios.Add(new("throw:" + fault) { Fault = fault, Throw = true, Yuuma = true });
scenarios.Add(new("cooker-validation-hard-failure") { Fault = "cooker.validate#1", CookerWaiting = false });

var checks = 0;
Check(typeof(CookingStartProbe).GetNestedType("CookingStartFrame", System.Reflection.BindingFlags.NonPublic)?.IsByRefLike == true,
    "CookingStartFrame lost the CLR restriction that prevents heap/task capture.");
foreach (var scenario in scenarios)
{
    var current = Observe(scenario, CookingStartProbe.Run);
    var expectedOutcome = ExpectedOutcome(scenario);
    Check(current.Result?.Kind == expectedOutcome.Kind && current.Result?.Code == expectedOutcome.Code
        && current.Exception == expectedOutcome.Exception, scenario.Name + " changed the independent expected outcome.");
    if (ProbeVersions.Baseline is { } baseline)
    {
        var previous = Observe(scenario, baseline);
        Check(JsonSerializer.Serialize(current) == JsonSerializer.Serialize(previous),
            scenario.Name + " changed the complete boundary call/log/result sequence.");
    }

    Check(current.Events.Count(e => e == "SetCook") <= 1, scenario.Name + " duplicated SetCook.");
    Check(current.Events.Count(e => e == "register") <= 1, scenario.Name + " duplicated registration.");
    Check(current.Events.Where(e => e.StartsWith("deduct:")).Distinct().Count()
        == current.Events.Count(e => e.StartsWith("deduct:")), scenario.Name + " duplicated ingredient deduction.");
    var firstDeduction = current.Events.FindIndex(e => e.StartsWith("deduct:"));
    if (firstDeduction >= 0)
    {
        foreach (var gate in new[] { "mizuchi", "tracker.attach", "inventory", "targetRevision", "lifecycle:before-ingredient-deduction" })
            Check(current.Events.IndexOf(gate) is var at && at >= 0 && at < firstDeduction,
                scenario.Name + " deducted before " + gate);
    }
    if (current.Events.Contains("SetCook"))
    {
        Check(current.Events.Count(e => e == "cooker.validate") == 2, scenario.Name + " skipped the post-deduction reservation check.");
        Check(current.Events.IndexOf("lifecycle:immediately-before-set-cook") < current.Events.IndexOf("SetCook"),
            scenario.Name + " wrote the cooker before revalidating the order.");
    }
    if (current.Events.Contains("register"))
    {
        Check(current.Events.IndexOf("StartCookCountDown") < current.Events.IndexOf("register"), scenario.Name + " registered before countdown.");
        Check(current.Events.Count(e => e == "ownership") == 2, scenario.Name + " omitted post-callback ownership validation.");
        Check(current.Events.IndexOf("start.validate") < current.Events.IndexOf("register"), scenario.Name + " registered an unverified start.");
    }
    if (current.Result?.Code == "unowned")
        Check(current.Events.Count(e => e == "barrier") == 1 && !current.Events.Contains("log:start-ok"),
            scenario.Name + " did not preserve exactly one uncertainty barrier.");
}

// 独立列出原生成功事务的顺序。诊断日志、反射辅助读取被保留在上面的完整差分中。
var success = Observe(scenarios[0], CookingStartProbe.Run);
var sideEffects = success.Events.Where(e => e.StartsWith("deduct:")
    || new[] { "SetCook", "qte", "StartCookCountDown", "callback", "register" }.Contains(e));
Check(string.Join("|", sideEffects) == "deduct:1|deduct:2|deduct:3|SetCook|qte|StartCookCountDown|callback|register",
    "The successful atomic side-effect sequence changed.");
Check(success.Result is { Kind: "success", Code: "", Job: "job-1" }, "Success did not retain its exact job receipt.");
foreach (var name in new[] { "unbound", "existing-job", "too-many", "selection-wait", "selection-fail", "reject:inventory#1" })
{
    var observation = Observe(scenarios.Single(s => s.Name == name), CookingStartProbe.Run);
    Check(!observation.Events.Any(e => e.StartsWith("deduct:") || e is "SetCook" or "register"),
        name + " performed an irreversible operation.");
}
foreach (var name in new[] { "throw:deduct:2#1", "reject:cooker.validate#2", "reject:topology.validate#2", "reject:lifecycle:immediately-before-set-cook#1" })
{
    var observation = Observe(scenarios.Single(s => s.Name == name), CookingStartProbe.Run);
    Check(observation.Result?.Code == "unowned" && !observation.Events.Contains("SetCook"), name + " did not stop at the post-deduction boundary.");
}
foreach (var name in new[] { "ownership-replaced-after-callback", "reject:topology.validate#4", "reject:start.validate#1", "reject:ownership#2" })
{
    var observation = Observe(scenarios.Single(s => s.Name == name), CookingStartProbe.Run);
    Check(observation.Result?.Code == "unowned" && !observation.Events.Contains("register"), name + " registered an unowned cooker.");
}
// 三种模式任意组合、日志开/关共 16 组，确保短路顺序和不适用 Core 的零访问。
for (var flags = 0; flags < 16; flags++)
{
    var enabled = (flags & 1) != 0;
    var request = new OrderPreparationRequest((flags & 2) != 0, (flags & 4) != 0, (flags & 8) != 0);
    CookingTestRuntime.Reset(new("diagnostic-guards"));
    AggregateModLogService.ConfiguredEnabled = enabled;
    DiagnosticGuardProbe.Run(request);
    var expected = new List<string> { "log.enabled" };
    if (enabled) expected.Add("wacky.guard");
    if (enabled && request.Wacky) expected.Add("wacky.core");
    expected.Add("yuyuko.guard");
    if (request.Yuyuko) expected.Add("yuyuko.core");
    expected.Add("yuuma.guard");
    if (request.Yuuma) expected.Add("yuuma.core");
    Check(CookingTestRuntime.Events.SequenceEqual(expected), $"Diagnostic mode flags {flags} changed guard/core evaluation.");
}
Console.WriteLine($"PASS: cooking-start {scenarios.Count} scenarios + 16 diagnostic combinations, {checks} assertions; baseline differential={ProbeVersions.Baseline != null}; no native game execution.");

void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}

static Observation Observe(Scenario scenario, Func<CookingStartResult> action)
{
    CookingTestRuntime.Reset(scenario);
    CookingStartResult? result = null;
    string? exception = null;
    try { result = action(); }
    catch (Exception ex) { exception = ex.GetType().Name + ":" + ex.Message; }
    return new(CookingTestRuntime.Events.ToList(), CookingTestRuntime.Details.ToList(), result, exception);
}

// 这是对边界契约的独立期望表，不调用生产分支来推导 expected，也不依赖可选旧源码。
static (string? Kind, string? Code, string? Exception) ExpectedOutcome(Scenario scenario)
{
    if (scenario.Throw)
    {
        if (scenario.Fault == "result#1") return ("failed", "", null);
        if (scenario.Fault.StartsWith("deduct:") || scenario.Fault is "SetCook#1" or "StartCookCountDown#1" or "register#1")
            return ("failed", "unowned", null);
        return (null, null, "InvalidOperationException:injected:" + scenario.Fault[..scenario.Fault.LastIndexOf('#')]);
    }
    if (scenario.Name.StartsWith("reject:"))
    {
        return scenario.Fault switch
        {
            "recipe#1" or "baseFood#1" or "result#1" or "mizuchi#1" or "tracker.attach#1"
                or "pointer.controller#1" or "pointer.recipe#1" or "targetRevision#1"
                or "lifecycle:before-ingredient-deduction#1" => ("failed", "", null),
            "topology.acquire#1" or "reservation#1" or "cooker.validate#1" or "darkCuisine#1"
                or "topology.validate#1" => ("cooker", "", null),
            "inventory#1" => ("ingredients", "", null),
            "cooker.validate#2" or "topology.validate#2" or "lifecycle:immediately-before-set-cook#1"
                or "ownership#1" or "topology.validate#3" or "topology.validate#4"
                or "start.validate#1" or "ownership#2" => ("failed", "unowned", null),
            _ => throw new InvalidOperationException("Missing independent expectation: " + scenario.Name),
        };
    }
    return scenario.Name switch
    {
        "normal" or "yuuma" or "no-extra" or "no-ingredients" or "existing-job"
            or "base-food-fallback" or "qte-skipped" or "manager-unavailable" or "callback-soft-failure" => ("success", "", null),
        "unbound" or "too-many" or "selection-fail" or "selection-null-controller"
            or "selection-null-state" or "cooker-validation-hard-failure" => ("failed", "", null),
        "selection-wait" => ("cooker", "", null),
        "ownership-wrong-mutation" or "ownership-incomplete" or "ownership-replaced-after-callback" => ("failed", "unowned", null),
        _ => throw new InvalidOperationException("Missing independent expectation: " + scenario.Name),
    };
}

internal sealed record Observation(List<string> Events, List<string> Details, CookingStartResult? Result, string? Exception);
internal sealed record Scenario(string Name)
{
    public string Fault { get; init; } = "";
    public bool Throw { get; init; }
    public bool Yuuma { get; init; }
    public bool Bound { get; init; } = true;
    public bool ExistingJob { get; init; }
    public bool CookerWaiting { get; init; } = true;
    public string Selection { get; init; } = "ok";
    public string Ownership { get; init; } = "same";
    public bool QteSkipped { get; init; }
    public int[] Extras { get; init; } = new[] { 3 };
    public int[] BaseIngredients { get; init; } = new[] { 1, 2 };
}

internal static class CookingTestRuntime
{
    public const string DataBaseCoreTypeName = "database";
    public const int MaxFoodIngredientCount = 5;
    public static Scenario Configuration { get; private set; } = new("unset");
    public static List<string> Events { get; } = new();
    public static List<string> Details { get; } = new();
    private static readonly Dictionary<string, int> Counts = new();
    public static void Reset(Scenario scenario) { Configuration = scenario; Events.Clear(); Details.Clear(); Counts.Clear(); }
    public static bool Visit(string operation)
    {
        Events.Add(operation);
        Counts.TryGetValue(operation, out var count);
        Counts[operation] = ++count;
        if (Configuration.Fault != operation + "#" + count) return true;
        if (Configuration.Throw) throw new InvalidOperationException("injected:" + operation);
        return false;
    }
    public static int Count(string operation) => Counts.GetValueOrDefault(operation);
    public static object? InvokeStatic(string type, string name, object?[] args) => Visit("recipe") ? "recipe" : null;
    public static object? CreateFoodFromRecipe(object recipe) => Visit("baseFood") ? "baseFood" : null;
    public static object? ReadMember(object value, string name) { Visit("read:" + name); return name == "foodID" ? 99 : 2; }
    public static int ToInt(object? value, int fallback = 0) => value is int number ? number : fallback;
    public static bool TryFindAutomationCookingJob(CookingCollectionTarget target, out AutomationCookingJob? job, out string message)
    { Visit("findJob"); job = Configuration.ExistingJob ? new("existing") : null; message = "existing-receipt"; return job != null; }
    public static bool IsYuumaBossTarget(CookingCollectionTarget target) { Visit("isYuuma"); return Configuration.Yuuma; }
    public static CookerSelection TryGetCookerFromCookSystem(int type, RuntimeCookerReservation reservation)
    {
        Visit("selection");
        return new(Configuration.Selection is not ("failed" or "waiting"), Configuration.Selection == "waiting", "selection-result",
            Configuration.Selection == "null-controller" ? null : "controller",
            Configuration.Selection == "null-state" ? null : new("cooker"));
    }
    public static int[] ReadRecipeIngredientIds(object recipe) { Visit("baseIngredients"); return Configuration.BaseIngredients; }
    public static object? CreateCookResult(object recipe, IReadOnlyList<int> extras, object cooker) => Visit("result") ? "finalFood" : null;
    public static bool TryValidateMizuchiFoodModifier(CookingCollectionTarget target, object food, string stage, out string diagnostic)
    { diagnostic = "mizuchi-diagnostic"; return Visit("mizuchi"); }
    public static bool TryReadNativeObjectPointer(object value, out nint pointer)
    { pointer = value.Equals("controller") ? 202 : 303; return Visit("pointer." + value); }
    public static bool TryRevalidateCookerBeforeStart(RuntimeCookerReservation reservation, object controller, object cooker, int type, out bool waiting, out string message)
    { waiting = Configuration.CookerWaiting; message = "cooker-diagnostic"; return Visit("cooker.validate"); }
    public static bool TryValidateDarkCuisineProduction(CookingCollectionTarget target, object recipe, object food, out string diagnostic)
    { diagnostic = "dark-diagnostic"; return Visit("darkCuisine"); }
    public static bool HasEnoughIngredients(IReadOnlyList<int> ingredients, out int missing)
    { missing = 7; Details.Add("inventory:" + string.Join(",", ingredients)); return Visit("inventory"); }
    public static bool TryCaptureYuumaFoodTargetRevision(CookingCollectionTarget target, out long revision, out string error)
    { revision = 15; error = "revision-diagnostic"; return Visit("targetRevision"); }
    public static bool TryValidateCookingTargetOrderLifecycle(CookingCollectionTarget target, string checkpoint, out string diagnostic)
    { diagnostic = "lifecycle-diagnostic"; return Visit("lifecycle:" + checkpoint); }
    public static void InvokeRuntimeStorageOut(string name, int ingredient) { Visit("deduct:" + ingredient); }
    public static void InvokeInstance(object value, string name, object?[] args)
    { Details.Add(name + ":" + string.Join(",", args)); Visit(name); }
    public static bool TryInvokeInstance(object value, string name, object?[] args)
    { Details.Add(name + ":" + string.Join(",", args)); return Visit("callback"); }
    public static CookingQteResult TryHandleCookingQte() { Visit("qte"); return new("qte-message", Configuration.QteSkipped); }
    public static bool TryValidateCookerStart(object controller, object recipe, int targetFoodId, out string diagnostic)
    { diagnostic = "start-diagnostic"; return Visit("start.validate"); }
    public static AutomationCookingJob RegisterAutomationCookingJob(object controller, RuntimeCookerReservation reservation,
        nint controllerPointer, RuntimeCookingOwnershipSnapshot ownership, nint recipePointer, object finalFood,
        string recipeName, CookingCollectionTarget target, long targetRevision)
    { Details.Add($"register:{controllerPointer}:{recipePointer}:{ownership}:{finalFood}:{targetRevision}"); Visit("register"); return new("job-1"); }
    public static string DescribeCookController(object controller) { Visit("describe"); return "controller-description"; }
    public static void AppendAutomationLog(string name, CookingCollectionTarget target, string message)
    { Visit("log:" + name); Details.Add(name + ":" + message); }
    public static void RecordAutomationRuntimeEvent(string code, CookingCollectionTarget target, string message, string outcome, string reasonCode, bool terminal)
    { Visit("barrier"); Details.Add($"barrier:{code}:{message}:{outcome}:{reasonCode}:{terminal}"); }
}

internal static class RuntimePerformanceDiagnostics
{
    // 计时是旁路观察，故差分只比较业务调用；作用域顺序由独立的生产契约检查覆盖。
    public static Scope MeasureStage(string stage) => default;
    internal readonly struct Scope : IDisposable { public void Dispose() { } }
}
internal sealed record CookingCollectionTarget(int? OrderBinding)
{
    public CookingCollectionTarget(bool bound) : this(bound ? 1 : null) { }
}
internal sealed record CookingStartResult(string Kind, string Message, string Code, string Qte, bool Skipped, bool Existing, string Job)
{
    public static CookingStartResult Failed(string message, string code = "") => new("failed", message, code, "", false, false, "");
    public static CookingStartResult WaitForCooker(string message) => new("cooker", message, "", "", false, false, "");
    public static CookingStartResult WaitForIngredients(string message) => new("ingredients", message, "", "", false, false, "");
    public static CookingStartResult Succeeded(string message, string qte, bool skipped, bool existingJob = false, string jobId = "")
        => new("success", message, "", qte, skipped, existingJob, jobId);
}
internal sealed record CookingQteResult(string Message, bool Skipped);
internal sealed record AutomationCookingJob(string JobId);
internal sealed record CookerSelection(bool Ok, bool Waiting, string Message, object? CookController, ControllerState? ControllerState);
internal sealed record ControllerState(object Cooker);
internal sealed record YuumaCookerTopologyLease;
internal static class YuumaCookerTopologyObserver
{
    public static bool TryAcquireFreshLease(out YuumaCookerTopologyLease? lease, out string diagnostic)
    { lease = new(); diagnostic = "lease-diagnostic"; return CookingTestRuntime.Visit("topology.acquire"); }
    public static bool TryValidateFreshLease(YuumaCookerTopologyLease lease, out string diagnostic)
    { diagnostic = "topology-diagnostic"; return CookingTestRuntime.Visit("topology.validate"); }
}
internal readonly record struct RuntimeCookerReservation
{
    public static bool TryCreate(int index, string identity, int? x, int? y, int? z, out RuntimeCookerReservation value, out string error)
    { value = default; error = "reservation-error"; return CookingTestRuntime.Visit("reservation"); }
}
internal enum RuntimeCookingContentMutation { None, SetCook }
internal readonly record struct RuntimeCookingOwnershipSnapshot(long Generation, long ContentRevision, RuntimeCookingContentMutation LastMutation, bool MutationCompleted);
internal static class RuntimeCookingGenerationTracker
{
    public static string Status => "tracker-status";
    public static bool EnsureAttached() => CookingTestRuntime.Visit("tracker.attach");
    public static bool TryGetOwnershipSnapshot(object controller, out RuntimeCookingOwnershipSnapshot snapshot, out string diagnostic)
    {
        var valid = CookingTestRuntime.Visit("ownership");
        var mode = CookingTestRuntime.Configuration.Ownership;
        snapshot = new(5, mode == "replaced" && CookingTestRuntime.Count("ownership") == 2 ? 8 : 7,
            mode == "mutation" ? RuntimeCookingContentMutation.None : RuntimeCookingContentMutation.SetCook, mode != "incomplete");
        diagnostic = "ownership-diagnostic";
        return valid;
    }
}
internal static class RuntimeCookerReflection
{
    public static object? GetCookSystemManager() => CookingTestRuntime.Visit("manager") ? "manager" : null;
}
internal static class OrderPreparationStepCodes { public const string CookingStartUnowned = "unowned"; }
internal sealed record OrderPreparationRequest(bool Wacky, bool Yuyuko, bool Yuuma);
internal static class AggregateModLogService
{
    public static bool ConfiguredEnabled { get; set; }
    public static bool Enabled => CookingTestRuntime.Visit("log.enabled") && ConfiguredEnabled;
}
