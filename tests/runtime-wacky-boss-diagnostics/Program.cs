using System.Text.Json;

var checks = 0;
void Check(bool condition, string detail)
{
    checks++;
    if (!condition) throw new InvalidOperationException(detail);
}
void Reset()
{
    Boundary.Reset();
    BossDiagnosticProbe.Reset();
}

// 独立固定答案覆盖全部字段与显示格式；旧正文差分额外覆盖每一次反射/状态读取的顺序。
Reset();
var request = new OrderPreparationRequest();
var runtime = Fixture();
BossDiagnosticProbe.Run(request, runtime);
var normalReads = Boundary.Reads.ToArray();
var normalScopes = Boundary.Scopes.ToArray();
var expected = new[]
{
    "Wacky Cooking Koishi Boss Runtime Diagnostic",
    "event: event", "decision: decision", "detail: detail", "desk: 3", "orderKey: order:exact", "traceId: trace:exact",
    "guestId: 42", "guestName: 恋恋", "foodTag: 不可思议", "beverageTag: 清酒", "matchFoodId: 101", "matchBeverageId: 201",
    "targetFood: 102/料理", "targetBeverage: 202/酒水", "controller: RuntimeNode@controller", "order: RuntimeNode@order",
    "runtimeDiagnostic: exact match", "orderGenerationCallback: RuntimeNode@generation", "evaluationCallback: RuntimeNode@evaluation",
    "controllerDeskCode: 2", "isControlled: True", "isHerself: True", "remainOrderCount: 3", "freeOrderCount: 2",
    "fund: 500", "baseFundCarry: 600", "maxFundCarry: 800", "extraFundByBuff: 100", "willPayMoney: True",
    "hasEvaluated: False", "servFood: RuntimeNode@food", "servBeverage: RuntimeNode@beverage",
    "servedFoodInAir: RuntimeNode@foodInAir", "servedBeverageInAir: RuntimeNode@beverageInAir", "orderFullfilled: False",
    "koishiExecutionMode: koishiExecutionMode=full-feed; capturePolicy=live-controller-only; shieldBroken=True",
    "koishiEvaluationMode: koishiEvaluationMode=native-evaluate-entry", "requiresLiveController: True", "shieldBroken: True",
    "specialBusinessStatus: Phase3; exact-current-state",
};
Check(SpecialBusinessDiagnostics.Output.Single().SequenceEqual(expected), "The complete 40-field output changed.");
Check(AggregateModLogService.Failures == 0, "Success counted a failure.");
var stageKeys = new[] { "total", "throttle", "format", "callbacks", "controllerState", "funds", "orderState", "contextStatus", "enqueue" };
foreach (var key in stageKeys)
{
    Check(normalScopes.Count(s => s == "begin:action.wacky.bossLog." + key + "#1") == 1, "Missing begin scope " + key);
    Check(normalScopes.Count(s => s == "end:action.wacky.bossLog." + key + "#1") == 1, "Missing end scope " + key);
}
Check(normalScopes.Length == 18, "Unexpected unbounded/dynamic scope.");
Check(normalReads.Count(s => s.StartsWith("context.status#")) == 1, "Status must be read once.");

// 每个读取点和每个计时进入/退出点独立失败；诊断必须返回调用者，允许后续动作继续。
foreach (var fault in normalReads.Concat(normalScopes))
{
    Reset();
    Boundary.Fault = fault;
    BossDiagnosticProbe.Run(request, runtime);
    Check(AggregateModLogService.Failures == 1, "Fault escaped or was counted incorrectly: " + fault);
    Check(SpecialBusinessDiagnostics.Output.Count <= 1, "Fault duplicated output: " + fault);
}

// 关闭日志、非本体均不接触原生/状态、锁、计时器或去重表，之后开启仍能输出首条。
foreach (var enabled in new[] { false, true })
{
    Reset();
    AggregateModLogService.Enabled = enabled;
    var ignored = new OrderPreparationRequest { SpecialBusinessRole = enabled ? "normal" : WackyCookingCompetitionRuntimePolicy.KoishiBossRole };
    Boundary.Fault = "context.phase:Phase3#1";
    BossDiagnosticProbe.Run(ignored, runtime);
    Check(Boundary.Reads.Count == 0 && Boundary.Scopes.Count == 0, "Disabled/nonboss path performed work.");
    Check(BossDiagnosticProbe.Entries.Count == 0 && AggregateModLogService.Failures == 0, "Disabled/nonboss path consumed throttle.");
    AggregateModLogService.Enabled = true;
    Boundary.Fault = "";
    BossDiagnosticProbe.Run(request, runtime);
    Check(SpecialBusinessDiagnostics.Output.Count == 1, "Disabled call suppressed the first enabled event.");
}

// 当前实现和冻结旧实现分别执行：所有正常分支的完整读取流及40字段输出必须相同。
// 正式日常门禁不依赖临时基线；仍持续覆盖空对象、回调四种形状、护盾和阶段组合。
var comparisonScenarios = 0;
foreach (var phase in new[] { false, true })
foreach (var broken in new[] { false, true })
foreach (var shape in new[] { "member", "getter", "backing", "underscore", "missing" })
foreach (var nullShape in new[] { "none", "controller", "order", "both" })
{
    Reset();
    RuntimeSpecialBusinessContextService.Phase3 = phase;
    RuntimeSpecialBusinessContextService.Broken = broken;
    var match = Fixture(shape, nullShape);
    BossDiagnosticProbe.Run(request, match);
    Check(SpecialBusinessDiagnostics.Output.Single().Length == 41, "Null/fallback shape lost a field.");
    Check(AggregateModLogService.Failures == 0, "Normal shape unexpectedly failed.");
    if (BaselineDiagnostic.Run is { } baseline)
    {
        var observed = JsonSerializer.Serialize(new { Boundary.Reads, SpecialBusinessDiagnostics.Output });
        Boundary.Reset();
        RuntimeSpecialBusinessContextService.Phase3 = phase;
        RuntimeSpecialBusinessContextService.Broken = broken;
        baseline(request, match);
        Check(observed == JsonSerializer.Serialize(new { Boundary.Reads, SpecialBusinessDiagnostics.Output }),
            $"Read/output ordering differs from baseline: {phase}/{broken}/{shape}/{nullShape}");
        comparisonScenarios++;
    }
}

// 限频仍由原来的八项键和三秒窗口决定；展示字段变化不能绕过去重，执行模式变化必须记录。
Reset();
BossDiagnosticProbe.Run(request, runtime);
var firstReadCount = Boundary.Reads.Count;
BossDiagnosticProbe.Run(request, runtime);
Check(SpecialBusinessDiagnostics.Output.Count == 1, "Duplicate event was not throttled.");
Check(Boundary.Reads.Skip(firstReadCount).All(s => s.StartsWith("context.phase:") || s.StartsWith("context.shield#")), "Throttled call read full diagnostics.");
Check(Boundary.Scopes.Count == 22, "Throttled call did more than total/throttle scopes.");
request.GuestName = "display-only change";
BossDiagnosticProbe.Run(request, runtime);
Check(SpecialBusinessDiagnostics.Output.Count == 1, "Non-key display field changed throttling.");
request.GuestName = "恋恋";
var mutations = new Action[]
{
    () => BossDiagnosticProbe.Run(request, runtime, e: "different-event"),
    () => BossDiagnosticProbe.Run(request, runtime, d: "different-decision"),
    () => BossDiagnosticProbe.Run(request, runtime, detail: "different-detail"),
    () => { request.TraceId = "different-trace"; BossDiagnosticProbe.Run(request, runtime); request.TraceId = "trace:exact"; },
    () => { request.OrderKey = "different-order"; BossDiagnosticProbe.Run(request, runtime); request.OrderKey = "order:exact"; },
    () => { request.DeskCode = 3; BossDiagnosticProbe.Run(request, runtime); request.DeskCode = 2; },
    () => { RuntimeSpecialBusinessContextService.Broken = false; BossDiagnosticProbe.Run(request, runtime); RuntimeSpecialBusinessContextService.Broken = true; },
    () => { RuntimeSpecialBusinessContextService.Phase3 = false; BossDiagnosticProbe.Run(request, runtime); RuntimeSpecialBusinessContextService.Phase3 = true; },
};
foreach (var mutate in mutations)
{
    var count = SpecialBusinessDiagnostics.Output.Count;
    mutate();
    Check(SpecialBusinessDiagnostics.Output.Count == count + 1, "A key/mode change was suppressed.");
}
var originalKey = BossDiagnosticProbe.Entries.Keys.First();
BossDiagnosticProbe.Entries[originalKey] = DateTime.UtcNow - TimeSpan.FromSeconds(4);
BossDiagnosticProbe.Run(request, runtime);
Check(SpecialBusinessDiagnostics.Output.Count == 10, "Expired event did not emit.");
Reset();
for (var i = 0; i < 256; i++) BossDiagnosticProbe.Entries.Add("recent-" + i, DateTime.UtcNow);
BossDiagnosticProbe.Entries.Add("stale", DateTime.UtcNow - TimeSpan.FromMinutes(3));
BossDiagnosticProbe.Run(request, runtime);
Check(!BossDiagnosticProbe.Entries.ContainsKey("stale") && BossDiagnosticProbe.Entries.Count == 257, "Original >256/2min cleanup semantics changed.");

// 原规则先记录限频再读取对象；失败后短时间重复请求仍限频，不通过恢复诊断重放动作。
Reset();
Boundary.Fault = "read:controller:OverrideEvaluationCallback#1";
BossDiagnosticProbe.Run(request, runtime);
Boundary.Fault = "";
BossDiagnosticProbe.Run(request, runtime);
Check(AggregateModLogService.Failures == 1 && SpecialBusinessDiagnostics.Output.Count == 0, "Failure changed throttle reservation semantics.");

// 一个后台线程持有业务锁，主测试线程执行诊断。守护等待最多三秒，回归旧锁时明确失败而非挂死。
Reset();
using (var held = new ManualResetEventSlim())
using (var release = new ManualResetEventSlim())
{
    var timedOut = false;
    var holder = new Thread(() =>
    {
        lock (BossDiagnosticProbe.BusinessLock)
        {
            held.Set();
            timedOut = !release.Wait(TimeSpan.FromSeconds(3));
        }
    }) { IsBackground = true };
    holder.Start();
    Check(held.Wait(TimeSpan.FromSeconds(3)), "Business lock holder did not start.");
    try { BossDiagnosticProbe.Run(request, runtime); }
    finally { release.Set(); holder.Join(); }
    Check(!timedOut && SpecialBusinessDiagnostics.Output.Count == 1, "Diagnostic waited on the business transaction lock.");
}

// 诊断锁仍可能竞争：必须在等待之前进入throttle scope，结束只能发生在获锁之后。
Reset();
using (var held = new ManualResetEventSlim())
using (var entered = new ManualResetEventSlim())
{
    var covered = false;
    Boundary.OnScope = name => { if (name == "begin:action.wacky.bossLog.throttle") entered.Set(); };
    var holder = new Thread(() =>
    {
        lock (BossDiagnosticProbe.DiagnosticLock)
        {
            held.Set();
            covered = entered.Wait(TimeSpan.FromSeconds(3));
        }
    }) { IsBackground = true };
    holder.Start();
    Check(held.Wait(TimeSpan.FromSeconds(3)), "Diagnostic lock holder did not start.");
    BossDiagnosticProbe.Run(request, runtime);
    holder.Join();
    Check(covered && SpecialBusinessDiagnostics.Output.Count == 1, "Diagnostic lock wait was outside its scope.");
}

// 日志关闭不改变真实本体门禁：回调缺失仍拒绝，生成回调缺失仍是可选，评价回调仍必需。
Reset();
AggregateModLogService.Enabled = false;
var exact = Fixture();
var controller = (RuntimeNode)exact.Controller!;
controller.Members.Remove("OverrideOrderGenerationCallback");
Check(BossDiagnosticProbe.Executable(controller, exact.Order, out var optional) && optional.Contains("missing(optional)"), "Optional generation callback became mandatory.");
controller.Members.Remove("OverrideEvaluationCallback");
Check(!BossDiagnosticProbe.Executable(controller, exact.Order, out _), "Missing evaluation callback was accepted.");
Check(!BossDiagnosticProbe.Executable(null, exact.Order, out _), "Missing controller was accepted.");
Check(!BossDiagnosticProbe.Executable(controller, null, out _), "Missing order was accepted.");
RuntimeSpecialBusinessContextService.Phase3 = false;
Check(!BossDiagnosticProbe.Executable(Fixture().Controller, exact.Order, out _), "Wrong phase was accepted.");

Console.WriteLine(JsonSerializer.Serialize(new { passed = true, checks, comparisonScenarios, faultPoints = normalReads.Length + normalScopes.Length,
    scopeCount = stageKeys.Length, fields = 40, boundary = "isolated synchronous managed boundaries; no Unity/native execution or FPS claim" }));

static RuntimeOrderMatch Fixture(string shape = "member", string nullShape = "none")
{
    var controller = new RuntimeNode("controller");
    var order = new RuntimeNode("order");
    foreach (var pair in new Dictionary<string, object?>
    {
        ["DeskCode"] = 2, ["IsControlled"] = true, ["IsHerself"] = " True ", ["RemainOrderCount"] = 3,
        ["FreeOrderCount"] = 2, ["BaseFundCarry"] = 600, ["MaxFundCarry"] = 800, ["ExtraFundByBuff"] = 100,
        ["WillPayMoney"] = true, ["HasEvaluated"] = false,
    }) controller.Members.Add(pair.Key, pair.Value);
    controller.Methods["GetFund"] = 500;
    foreach (var (name, node) in new[] { ("OverrideOrderGenerationCallback", "generation"), ("OverrideEvaluationCallback", "evaluation") })
    {
        var value = new RuntimeNode(node);
        switch (shape)
        {
            case "member": controller.Members[name] = value; break;
            case "getter": controller.Methods["get_" + name] = value; break;
            case "backing": controller.Members["<" + name + ">k__BackingField"] = value; break;
            case "underscore": controller.Members["_" + name + "_k__BackingField"] = value; break;
        }
    }
    order.Members["ServFood"] = new RuntimeNode("food");
    order.Members["ServBeverage"] = new RuntimeNode("beverage");
    order.Members["ServedFoodInAir"] = new RuntimeNode("foodInAir");
    order.Members["ServedBeverageInAir"] = new RuntimeNode("beverageInAir");
    order.Members["IsFullfilled"] = false;
    return new RuntimeOrderMatch(nullShape is "controller" or "both" ? null : controller, nullShape is "order" or "both" ? null : order, "exact match");
}
