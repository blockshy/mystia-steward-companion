using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.LocalApi;
using MystiaStewardCompanion.Save;
using MystiaStewardCompanion.Ui;

var checks = 0;
void Check(bool ok, string reason) { checks++; if (!ok) throw new Exception(reason); }
var c = new StewardOverlayController();
c.Tick(0, 1);
Check(c.Attempts == 1 && c.FullReads == 1 && c.Fresh && !c.Pending, "首次必须建立完整基线");
for (var i = 1; i <= 58; i++)
{
    RuntimeInventoryChangeObserver.Change();
    c.Tick(i * .05f, i + 1);
}
Check(c.Attempts < 20 && c.FullReads == 1, "突发事件应合并且不能提前重置完整期限");
UnityEngine.Time.realtimeSinceStartup = 3f;
Check(c.Due(), "连续增量事件不得推迟三秒完整期限");
c.Tick(3.3f, 70);
Check(c.FullReads == 2 && !c.Pending && !c.Due(), "到期后的下一批必须完整核对");
RuntimeInventoryChangeObserver.Change(); c.Tick(3.31f, 71);
Check(c.Pending && !c.Fresh, "合并等待期间必须立即撤销旧库存新鲜度");
var attempts = c.Attempts; c.Tick(3.32f, 71);
Check(c.Attempts == attempts, "重复帧不得重复读取");
c.Succeed = false; c.Tick(3.6f, 72); attempts = c.Attempts;
for (var i = 1; i < 10; i++) { RuntimeInventoryChangeObserver.Change(); c.Tick(3.6f + i * .09f, 72 + i); }
Check(c.Attempts == attempts && c.Pending && !c.Fresh, "失败的一秒退避不能被新事件取消");
c.Succeed = true; c.Tick(4.7f, 90);
Check(c.Attempts == attempts + 1 && c.Fresh && !c.Pending, "失败后应能恢复新事实");
var ticket = RuntimeInventoryChangeObserver.Capture(1);
RuntimeInventoryChangeObserver.Change(); Check(!c.TicketCurrent(ticket), "旧修订读取票据必须拒绝");
c.AutoRefresh(false); attempts = c.Attempts; c.Tick(5.1f, 91);
Check(c.Attempts == attempts && c.Pending, "关闭自动刷新不能隐式重新启用或放行陈旧事实");
c.AutoRefresh(true);
RuntimeNightBusinessLifecycle.Snapshot = new(2, true); c.Tick(5.2f, 92);
Check(c.FullReads == 3 && !c.TicketCurrent(ticket), "跨经营必须立即建立独立完整基线");
RuntimeCookingGenerationTracker.ChangeVersion++;
c.DuringRead = () => RuntimeCookingGenerationTracker.ChangeVersion++;
c.Tick(5.5f, 93); attempts = c.Attempts; c.DuringRead = null; c.Tick(5.8f, 94);
Check(c.Attempts == attempts + 1, "读取中新增锅次不能被旧成功覆盖");
c.Gated = true; RuntimeInventoryChangeObserver.Change(); attempts = c.Attempts; c.Tick(6.2f, 95);
Check(c.Attempts == attempts, "现场门禁关闭时不能读取原生边界"); c.Gated = false;
Check(c.Due(manual: true) && c.Due(requested: true), "手动或周期完整读取必须优先");
c.Reset(); Check(c.Due() && c.Pending, "切场同时撤销镜像和完整期限");
var state = new RecommendationState { Value = 7 }; c.SetState(state, "one");
var first = c.Project(state, true); var copies = RecommendationStateSnapshot.Copies;
for (var i = 0; i < 10000; i++) Check(ReferenceEquals(first, c.Project(state, true)), "稳定状态不应重新投影");
Check(RecommendationStateSnapshot.Copies == copies, "稳定状态发生复制");
var waiting = c.Project(state, false);
Check(waiting != first && !waiting!.Ready && first!.Ready, "事实门禁变化必须产生独立投影");
state.Value = 8; c.SetState(state, "two"); var changed = c.Project(state, false);
Check(changed != waiting && changed!.Value == 8 && waiting!.Value == 7, "同引用厨具撤回必须以内容签名失效");
c.SetState(new() { Value = 9 }, "three"); Check(c.Project(null, false) == null, "无来源不能保留旧投影");
Check(c.Diagnostics().Contains("successfulNativeReads=") && c.Diagnostics().Contains("pending=True"), "诊断应明确待校准与计数边界");
// 两个订单域的完整期限与事件刷新时间无关；模拟连续到单，不得让旧身份永远不对账。
UnityEngine.Time.realtimeSinceStartup = 0;
c.OrderRead(normal: true, full: true, complete: true); c.OrderRead(normal: false, full: true, complete: true);
for (var i = 1; i < 10; i++)
{
    UnityEngine.Time.realtimeSinceStartup = i * .1f;
    c.OrderRead(normal: true, full: false, complete: true); c.OrderRead(normal: false, full: false, complete: true);
}
UnityEngine.Time.realtimeSinceStartup = 1;
Check(c.OrderDue(true) && !c.OrderDue(false), "连续事件推迟了普客完整期限或混用了稀客期限");
c.OrderRead(normal: true, full: true, complete: false);
Check(c.OrderDue(true), "部分订单读取不能被当成完整校准");
c.OrderRead(normal: true, full: true, complete: true);
Check(!c.OrderDue(true), "普客完整成功后没有推进自己的期限");
for (var i = 11; i < 50; i++)
{
    UnityEngine.Time.realtimeSinceStartup = i * .1f;
    c.OrderRead(normal: false, full: false, complete: true);
}
UnityEngine.Time.realtimeSinceStartup = 5;
Check(c.OrderDue(false), "连续事件推迟了稀客五秒完整期限");
c.OrderRead(normal: false, full: true, complete: false); Check(c.OrderDue(false), "稀客部分读取错误推进期限");
c.OrderRead(normal: false, full: true, complete: true); Check(!c.OrderDue(false), "稀客完整读取后仍判过期");
c.Reset(); Check(c.OrderDue(true) && c.OrderDue(false), "切场没有同时撤销订单完整期限");
// 配套接线检查只保证真实Load消费了上述测试覆盖的期限，不冒充完整Controller/Unity集成。
var controller = File.ReadAllText("mods/bepinex/src/Ui/StewardOverlayController.cs");
Check(controller.Contains("provider.LoadContext(fullOrderFacts)") && controller.Contains("service.Load(fullOrderFacts)")
    && controller.Contains("CompleteOrderFactReconciliation(normal: false, fullOrderFacts, _businessContext.OrdersReadComplete)")
    && controller.Contains("CompleteOrderFactReconciliation(normal: true, fullOrderFacts, _normalBusinessContext.OrdersReadComplete)"),
    "完整订单期限没有接入真实服务读取及完整性确认");
// 真实调度策略只把变化域交给窄读取；未变化的基域不得跟随200ms事件频率反复全读。
RuntimeNightBusinessLifecycle.Snapshot = new(3, true);
var d = new StewardOverlayController(); d.Tick(20, 1); var initialAttempts = d.Attempts;
d.Tick(20.3f, 2);
Check(d.Attempts == initialAttempts && d.BaseDomainReads == 1 && d.CookerReads == 1,
    "完整读取后下一帧不应因未确认的旧锅次再次读取");
RuntimeInventoryChangeObserver.Change(); d.Tick(20.4f, 3);
Check(d.BaseDomainReads == 1 && d.CookerReads == 1, "纯库存事件不应调度无关基域或厨具");
RuntimeCookingGenerationTracker.ChangeVersion++; d.Tick(20.7f, 4);
Check(d.BaseDomainReads == 1 && d.CookerReads == 2, "锅次事件应只额外读取厨具");
for (var i = 1; i <= 20; i++)
{
    RuntimeInventoryChangeObserver.Change(); d.Tick(20.7f + i * .1f, 4 + i);
}
Check(d.BaseDomainReads == 1, "完整基域仍被窄事件提前重复读取");
d.Tick(23.1f, 40);
Check(d.BaseDomainReads == 2, "连续窄事件推迟了完整基域三秒核对");
// 即便随后没有新事件、普通周期可能曾被同帧合并，独立期限也必须推进完整读取。
d.Tick(26.3f, 41); Check(d.BaseDomainReads == 3, "无新事件时丢失独立完整周期");
RuntimeCookingGenerationTracker.ChangeVersion++;
d.ReadComplete(); var afterComplete = d.Attempts; d.Tick(26.6f, 42);
Check(d.Attempts == afterComplete, "提交后/手动完整读取未消费锅次，造成跨帧重复");
Check(controller.Contains("runtimeProvider.LoadChangedState(_runtimeFactBaseline!")
    && controller.Contains("RememberRuntimeFacts(nextRuntimeState, completeRuntimeRead: !changedOnly)")
    && controller.Contains("CompleteCookerFactRead(cookerVersionBefore, readCookers, nextRuntimeState.PlacedCookerSnapshotComplete)"),
    "窄读取/原始基线/锅次确认没有接入真实Controller");
var previousBaseReads = d.BaseDomainReads;
d.DuringRead = () => RuntimeNightBusinessLifecycle.Snapshot = new(4, true);
d.ReadComplete(); d.DuringRead = null;
Check(!d.Fresh && d.BaseDomainReads == previousBaseReads, "数量后其它域读取中换代不得确认旧票据或保存旧基线");
Check(controller.Contains("|| !IsInventoryTicketCurrent(inventoryTicket)"), "完整provider之后缺少实际经营/修订复核");
d.Tick(27, 43); RuntimeInventoryChangeObserver.Change(); d.CommittedPending(true);
var beforeCommittedWait = d.Attempts;
d.Tick(27.3f, 44); d.Tick(27.6f, 45);
Check(d.Attempts == beforeCommittedWait && d.Pending, "事件入口绕过已提交事实读取的失败退避");
d.CommittedPending(false); d.Tick(28, 46);
Check(d.Attempts == beforeCommittedWait + 1 && !d.Pending, "提交后专用重采退出后事件未能恢复");
// 没有订单/库存事件时也应看到 BUFF 生效、消失或未知；重复采样期间不得再触发刷新。
var ruleCheck = new StewardOverlayController();
ruleCheck.Tick(50, 1);
var beforeRule = ruleCheck.Attempts;
RuntimeNightCookingRuleReader.Current = new("buff-24");
ruleCheck.Tick(50.6f, 2);
Check(ruleCheck.Attempts == beforeRule + 1 && ruleCheck.BaseDomainReads == 1 && ruleCheck.CookerReads == 1,
    "单独 BUFF 变化必须窄刷新，且不能重读厨具");
ruleCheck.Tick(51.2f, 3);
Check(ruleCheck.Attempts == beforeRule + 1, "相同规则的时钟采样不应触发刷新");
RuntimeNightCookingRuleReader.Current = new("unavailable");
ruleCheck.Tick(51.8f, 4);
Check(ruleCheck.Attempts == beforeRule + 2, "现场规则不可读必须立即撤回上一份规则");
Console.WriteLine($"PASS event facts: {checks} assertions; production scheduling, deadlines, invalidation, projection reuse; no native game execution.");
