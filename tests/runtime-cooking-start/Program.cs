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
    new("native-admission") { Fault = "CheckThisOutputCanBeMade#1" },
    new("recipe-unavailable") { Fault = "recipe.allowed#1" },
    new("rules-changed") { ExpectedCookerId = 2, ExpectedRules = "old" },
    new("existing-job-after-rule-change") { ExistingJob = true, ExpectedCookerId = 2, ExpectedRules = "old" },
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
    // 扣料开始后的行为由新增的原生事务期望表验证；旧实现只用于对照沿用的首段身份与限制门禁。
    if (ProbeVersions.Baseline is { } baseline && !scenario.Name.StartsWith("existing-job-after"))
    {
        var previous = Observe(scenario, baseline);
        var samePrefix = current.Events.TakeWhile(e => e != "recipe.allowed").ToArray();
        var oldPrefix = previous.Events.TakeWhile(e => e != "inventory").ToArray();
        if (current.Events.Contains("recipe.allowed") && !previous.Events.Contains("inventory"))
            oldPrefix = previous.Events.Take(samePrefix.Length).ToArray();
        Check(samePrefix.SequenceEqual(oldPrefix), scenario.Name + " changed the pre-payment boundary sequence.");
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
// 独立列出原生交易的预期批次、剩余层数和返料许可。以下均执行同一套生产预检与提交方法。
var fees = new Scenario("实际费用") { BaseIngredients = new[] { 1, 2 }, Extras = new[] { 3, 3 }, Multiplier = 2 };
var paid = Observe(fees, CookingStartProbe.Run);
Check(paid.Result?.Kind == "success" && paid.Details.Where(e => e.StartsWith("IngredientOutRange:"))
    .SequenceEqual(new[] { "IngredientOutRange:1,2,1,2", "IngredientOutRange:3,3", "IngredientOutRange:3,3" }),
    "倍耗应先整份重复基础配方，再逐个加料分别支付。");
Check(paid.Details.Contains("stats:1,2,3,3") && paid.Events.Count(e => e == "stats") == 1, "经营消耗统计应记录原配方槽位一次。");
Check(paid.Details.Contains("PRD:0,7") && paid.Details.Contains("RecordPRDTryTime:FreeCookSetRate,7")
    && paid.Details.Contains("SetCook:finalFood,recipe,True"), "零费率也应登记原生 PRD，本锅保留厨具返还许可。");
var refunded = Observe(fees with { RefundRate = 0.125f, RefundDraw = true }, CookingStartProbe.Run);
Check(refunded.Result?.Kind == "success" && refunded.Details.Contains("PRD:12,7")
    && refunded.Details.Contains("RecordPRDTryTime:FreeCookSetRate,8")
    && refunded.Details.Contains("IngredientInRange:1,3,3,1,3,3")
    && refunded.Details.Contains("SetCook:finalFood,recipe,False"), "概率返料应使用原生舍入、写回 tries、排除任务材料并禁用第二次返还。");
var noDraw = Observe(fees with { RefundRate = 1f, RefundDraw = false }, CookingStartProbe.Run);
Check(noDraw.Result?.Kind == "success" && !noDraw.Events.Any(e => e.StartsWith("refund:"))
    && noDraw.Details.Contains("SetCook:finalFood,recipe,True"), "概率未命中不返还，也不取消厨具本身的返料机会。");
var shortage = Observe(fees with { Stock = new() { [3] = 3 }, RefundRate = 1f, RefundDraw = true }, CookingStartProbe.Run);
Check(shortage.Result?.Kind == "ingredients" && !shortage.Events.Any(e => e.StartsWith("deduct:") || e is "PRD" or "SetCook"),
    "缺少重复加料的倍数份额时不可预支概率返还。");
var infinite = Observe(fees with { Stock = new() { [1] = -1, [2] = -1, [3] = -1 } }, CookingStartProbe.Run);
Check(infinite.Result?.Kind == "success", "原生无限库存可按原费率正常提交。");
var gratis = fees with { Free = true, FreeCount = 1, QuickCount = 2, Stock = new() { [1] = 0, [2] = 0, [3] = 1 } };
var fast = Observe(gratis, CookingStartProbe.Run);
Check(fast.Result?.Kind == "success" && !fast.Events.Any(e => e.StartsWith("deduct:") || e is "stats" or "PRD")
    && fast.Details.Where(e => e.StartsWith("TryDeductCountedBuffValue:")).SequenceEqual(new[]
        { "TryDeductCountedBuffValue:FreeCook,True", "TryDeductCountedBuffValue:QuickCook,True" }),
    "当日菜单在免费状态可导入基础料并复用已有加料，免费和快煮各消耗一次。");
Check(fast.Details.Contains("SetCook:finalFood,,False") && fast.Events.Count(e => e == "quick.bind") == 1
    && fast.Events.IndexOf("quick.bind") < fast.Events.IndexOf("StartCookCountDown") && fast.Events.Count(e => e == "callback") == 1,
    "快煮只用空配方开一次锅并恢复本锅配方，实际倒计时只发一次开锅通知。");
var timed = Observe(gratis with { FreeCount = 0, QuickCount = 0 }, CookingStartProbe.Run);
Check(timed.Result?.Kind == "success" && !timed.Events.Contains("TryDeductCountedBuffValue"), "计时免费不能扣除不存在的计次。");

// 费用日志必须使用同一锅当帧真实读取的数量；返料中间态区分了原本免耗和已支付再返还。
var auditedPaid = Observe(fees with { Audit = true }, CookingStartProbe.Run);
var auditedRefund = Observe(fees with { Audit = true, RefundDraw = true, RefundRate = .15f }, CookingStartProbe.Run);
var auditedFree = Observe(gratis with { Audit = true }, CookingStartProbe.Run);
string PaymentLine(Observation observation) => observation.Details.Single(s => s.StartsWith("cooking-payment:"));
Check(PaymentLine(auditedPaid).Contains("stock=[1*1:50>48,2*1:50>48,3*2:50>46]")
    && PaymentLine(auditedPaid).Contains("prd=0%/7>7/False"), "普通倍耗必须输出去重食材的真实前后量和原有抽签回执。");
Check(PaymentLine(auditedRefund).Contains("mode=paid-refunded") && PaymentLine(auditedRefund).Contains("stock=[1*1:50>48>50,2*1:50>48>48,3*2:50>46>50]")
    && PaymentLine(auditedRefund).Contains("prd=15%/7>8/True"), "命中返料要区分返还前后数量，并保留任务料的实际消耗。");
Check(PaymentLine(auditedFree).Contains("mode=free") && PaymentLine(auditedFree).Contains("stock=[1*1:0>0,2*1:0>0,3*2:1>1]")
    && PaymentLine(auditedFree).Contains("freeCount=1>0; quickCount=2>1; prd=skipped-free"), "免耗和快煮应按两种真实次数分别读回。");
var auditedInfinite = Observe(fees with { Audit = true, Stock = new() { [1] = -1 } }, CookingStartProbe.Run);
Check(PaymentLine(auditedInfinite).Contains("1*1:-1>-1"), "无限库存不能写成零或预计扣除值。");
Check(!paid.Details.Any(s => s.StartsWith("cooking-payment:")) && paid.Events.Count(s => s == "inventory") == 3
    && auditedPaid.Events.Count(s => s == "inventory") == 9 && auditedRefund.Events.Count(s => s == "inventory") == 12,
    "关闭诊断不增加原生读取；开启只读取该锅不同的原料，仅在命中返还时采样已付库存。");
var unreadable = Observe(fees with { Audit = true, Throw = true, Fault = "inventory#4" }, CookingStartProbe.Run);
Check(unreadable.Result?.Kind == "success" && PaymentLine(unreadable).Contains("1*1:?>48"), "诊断读取失败显示未知，不能阻断制作。");
var brokenSink = Observe(fees with { Audit = true, Throw = true, Fault = "log:cooking-payment#1" }, CookingStartProbe.Run);
Check(brokenSink.Result?.Kind == "success" && !brokenSink.Events.Contains("barrier"), "日志出口故障不能改变已完成支付的开火结果。");
var partialPay = Observe(fees with { Audit = true, Throw = true, Fault = "deduct:2#1" }, CookingStartProbe.Run);
Check(partialPay.Result?.Code == "unowned" && !partialPay.Events.Contains("SetCook")
    && PaymentLine(partialPay).Contains("settlement=uncertain") && PaymentLine(partialPay).Contains("1*1:50>49"),
    "部分扣料只允许记录不确定回执，保留真实库存并沿用原屏障。");
foreach (var variant in new[] { gratis with { OnMenu = false }, gratis with { Stock = new() { [3] = 0 } } })
{
    var denied = Observe(variant, CookingStartProbe.Run);
    Check(denied.Result?.Kind == "ingredients" && !denied.Events.Contains("TryDeductCountedBuffValue"), "菜单外的手选基础料与所有手选加料都须已经持有。");
}
foreach (var fault in new[] { "TryDeductCountedBuffValue#1", "quick.bind#1" })
{
    var uncertain = Observe(gratis with { Fault = fault }, CookingStartProbe.Run);
    Check(uncertain.Result?.Code == "unowned" && uncertain.Events.Count(e => e == "barrier") == 1
        && !uncertain.Events.Contains("StartCookCountDown"), "有副作用后层数或快煮厨具无法确认，应停止且保留单次屏障。");
}
foreach (var name in new[] { "native-admission", "recipe-unavailable", "rules-changed" })
{
    var denied = Observe(scenarios.Single(s => s.Name == name), CookingStartProbe.Run);
    Check(!denied.Events.Any(e => e.StartsWith("deduct:") || e is "SetCook" or "PRD" or "TryDeductCountedBuffValue"),
        "原生禁止或规则过期应在所有费用、概率和厨具写操作之前返回。");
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
BeverageCostProbe.Verify(Check);
// 在真实开锅入口检查签发时的桌面事实。使用实际 ID 0 证明缺酒、不可读与合法编号不会混淆。
foreach (var (expected, actual, fault, existing, shouldProceed) in new (int?, int?, string, bool, bool)[]
{
    (-1, null, "", false, true), (0, 0, "", false, true), (-1, 0, "", false, false),
    (0, null, "", false, false), (1, 2, "", false, false), (0, 0, "served.binding#1", false, false),
    (0, 0, "served.field#1", false, false), (0, 0, "served.identity#1", false, false),
    (-2, null, "", false, false), (null, 3, "", false, true), (1, 2, "", true, true),
})
{
    var gate = Observe(new Scenario("开锅时桌上实物") { ExpectedBeverage = expected, ActualBeverage = actual,
        Fault = fault, ExistingJob = existing }, CookingStartProbe.Run);
    Check(gate.Result?.Kind == (shouldProceed ? "success" : "cooker"), "桌上实物变化或不可读必须可恢复等待。");
    if (!shouldProceed || existing)
        Check(!gate.Events.Any(e => e.StartsWith("deduct:") || e is "TryDeductCountedBuffValue" or "PRD" or "SetCook"),
            "酒水事实无效或已有锅次时不能再结算。");
    Check(gate.Events.Contains("served.binding") == (!existing && expected >= -1), "省略的旧字段及已有锅次不能重复查酒。");
}
Console.WriteLine($"PASS: cooking-start {scenarios.Count} boundary scenarios + payment, stock, PRD, quick-cook, beverage and 16 diagnostic combinations, {checks} assertions; baseline differential={ProbeVersions.Baseline != null}; no native game execution.");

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
        if (scenario.Fault.StartsWith("deduct:") || scenario.Fault is "SetCook#1" or "StartCookCountDown#1" or "callback#1" or "register#1")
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
            or "base-food-fallback" or "qte-skipped" or "existing-job-after-rule-change" => ("success", "", null),
        "unbound" or "too-many" or "selection-fail" or "selection-null-controller"
            or "selection-null-state" or "cooker-validation-hard-failure" => ("failed", "", null),
        "selection-wait" or "native-admission" or "recipe-unavailable" or "rules-changed" => ("cooker", "", null),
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
    public int? ExpectedCookerId { get; init; }
    public string ExpectedRules { get; init; } = "current";
    public int? ExpectedBeverage { get; init; }
    public int? ActualBeverage { get; init; }
    public bool OnMenu { get; init; } = true;
    public bool Free { get; init; }
    public int FreeCount { get; init; }
    public int QuickCount { get; init; }
    public int Multiplier { get; init; } = 1;
    public float RefundRate { get; init; }
    public bool RefundDraw { get; init; }
    public bool Audit { get; init; }
    public Dictionary<int, int> Stock { get; init; } = new();
}

internal static class CookingTestRuntime
{
    public const string DataBaseCoreTypeName = "database";
    public const string EventManagerTypeName = "events";
    public const int MaxFoodIngredientCount = 5;
    public static Scenario Configuration { get; private set; } = new("unset");
    public static List<string> Events { get; } = new();
    public static List<string> Details { get; } = new();
    private static readonly Dictionary<string, int> Counts = new();
    private static object? chosenRecipe;
    // 隔离每个尝试的库存，记录 Range 调用产生的实际逐项变动，不修改可重复使用的场景输入。
    private static Dictionary<int, int> stock = new();
    private static int freeCount, quickCount;
    public static void Reset(Scenario scenario)
    {
        Configuration = scenario; Events.Clear(); Details.Clear(); Counts.Clear(); chosenRecipe = null;
        freeCount = scenario.FreeCount; quickCount = scenario.QuickCount;
        stock = new Dictionary<int, int>(scenario.Stock);
        AggregateModLogService.ConfiguredEnabled = scenario.Audit;
    }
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
    public static object? ReadMember(object value, string name) { Visit("read:" + name); return name switch { "foodID" => 99, "Phase" => 1, _ => 2 }; }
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
    public static int GetIngredientQuantity(int id) => Visit("inventory") ? stock.GetValueOrDefault(id, 50) : 0;
    public static object GetExactSingletonInstance(string type) => type == "DEYU.Utils.PRD" ? new FixturePrd() : "events";
    public static Type FindType(string type) => typeof(ChargeType);
    public enum ChargeType { FreeCook = 5, QuickCook = 18 }
    public static bool IsSameObject(object a, object b) => Equals(a, b);
    public static bool TryReadExactMemberValue(object target, out object? value, out string error, params string[] names)
    { value = chosenRecipe; error = ""; return true; }
    public static object? ReadExactMember(object target, string name) => name switch
    { "cookTime" => 0.01f, "Result" => "finalFood", "ChosenRecipe" => chosenRecipe, _ => null };
    public static bool WriteMember(object target, string name, object? value)
    { if (!Visit("quick.bind")) return false; chosenRecipe = value; return true; }
    public static void InvokeNativeCookingIngredientRange(string name, int[] ids)
    {
        Details.Add(name + ":" + string.Join(",", ids));
        foreach (var id in ids)
        {
            Visit((name == "IngredientInRange" ? "refund:" : "deduct:") + id);
            var current = stock.GetValueOrDefault(id, 50);
            if (current >= 0) stock[id] = current + (name == "IngredientInRange" ? 1 : -1);
        }
    }
    public static void RecordPaidCookingIngredients(int[] slots)
    { Visit("stats"); Details.Add("stats:" + string.Join(",", slots)); }
    public static bool IsMissionCookingIngredient(int id) => id == 2;
    public static bool TryCaptureYuumaFoodTargetRevision(CookingCollectionTarget target, out long revision, out string error)
    { revision = 15; error = "revision-diagnostic"; return Visit("targetRevision"); }
    public static bool TryValidateCookingTargetOrderLifecycle(CookingCollectionTarget target, string checkpoint, out string diagnostic)
    { diagnostic = "lifecycle-diagnostic"; return Visit("lifecycle:" + checkpoint); }
    public static bool TryMatchRuntimeOrderBinding(int? binding, object order, object controller, out string diagnostic)
    { diagnostic = ""; return Visit("served.binding"); }
    public static bool TryReadOrderServedItem(object order, RuntimeDeliveryItemKind kind, out object? item, out string diagnostic)
    { item = Configuration.ActualBeverage; diagnostic = ""; return Visit("served.field"); }
    public static bool TryReadSellableIdentity(object item, out int type, out int id)
    { type = 1; id = (int)item; return Visit("served.identity"); }
    public static void InvokeRuntimeStorageOut(string name, int ingredient) { Visit("deduct:" + ingredient); }
    public static object? InvokeInstance(object value, string name, object?[] args)
    {
        Details.Add(name + ":" + string.Join(",", args));
        var ok = Visit(name);
        if (name == "StartCookCountDown") Visit("callback");
        if (name == "TryDeductCountedBuffValue" && ok)
        {
            if (Equals(args[0], ChargeType.FreeCook)) freeCount--;
            else quickCount--;
        }
        return name switch
        {
            "CheckThisOutputCanBeMade" => ok,
            "get_IsFreeCook" => Configuration.Free,
            "get_ExtraCostIngredients" => Configuration.Multiplier,
            "get_FreeCookRate" => Configuration.RefundRate,
            "GetPRDTryTime" => 7,
            "TryGetCountedBuffValue" => Equals(args[0], ChargeType.FreeCook) ? freeCount : quickCount,
            _ => null,
        };
    }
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
    public static void AppendAutomationLog(string name, CookingCollectionTarget? target, string message)
    { Visit("log:" + name); Details.Add(name + ":" + message); }
    public static void RecordAutomationRuntimeEvent(string code, CookingCollectionTarget target, string message, string outcome, string reasonCode, bool terminal)
    { Visit("barrier"); Details.Add($"barrier:{code}:{message}:{outcome}:{reasonCode}:{terminal}"); }
}
internal static class InvocationMetadata
{
    public static System.Reflection.MethodInfo? FindExactMethod(Type type, string name, System.Reflection.BindingFlags flags, Type[] args)
        => type.GetMethod(name, flags, null, args, null);
}
internal sealed class FixturePrd
{
    // 模拟原生 ref 参数写回。测试检查写回的是新 tries，非概率预检不会访问此方法。
    public bool Lookup(int percent, ref int tries)
    {
        CookingTestRuntime.Visit("PRD");
        CookingTestRuntime.Details.Add($"PRD:{percent},{tries}");
        if (percent < 1) return false;
        tries++;
        return CookingTestRuntime.Configuration.RefundDraw;
    }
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
internal sealed record RuntimeOrderMatch
{
    public object? Order => "special order";
    public object? Controller => "special guest";
}
internal enum RuntimeDeliveryItemKind { Beverage }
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
    public int? ExpectedCookerId { get; init; }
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
internal static class RuntimeNightCookingRuleReader
{
    public static bool IsRecipeAllowedNow(int id, IReadOnlyList<int> slots, out bool menu, out string diagnostic, string expectedSignature)
    {
        menu = CookingTestRuntime.Configuration.OnMenu; diagnostic = "recipe rules";
        return CookingTestRuntime.Visit("recipe.allowed") && expectedSignature is "" or "current";
    }
}
internal static class OrderPreparationStepCodes
{
    public const string CookingStartUnowned = "unowned";
    public const string NightBusinessLifecycleUnavailable = "business-ended";
    public const string MizuchiContractMismatch = "mizuchi";
    public const string BeverageDeliveryCommitUncertain = "wine-uncertain";
}
internal sealed record OrderPreparationRequest(bool Wacky, bool Yuyuko, bool Yuuma);
internal static class AggregateModLogService
{
    public static bool ConfiguredEnabled { get; set; }
    public static bool Enabled => CookingTestRuntime.Visit("log.enabled") && ConfiguredEnabled;
}
