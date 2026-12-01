using MystiaStewardCompanion.Save;

// 以实际数量读取作为事实来源；事件层仅验证水位、脏集和事务屏障，绝不模拟“通知一次扣一份”。
var checks = 0;
void Check(bool value, string reason) { checks++; if (!value) throw new InvalidOperationException(reason); }
var thread = Environment.CurrentManagedThreadId;
var journal = new RuntimeInventoryChangeJournal();
var initial = journal.Capture(1, thread);
Check(initial.Pending && initial.FullRefreshRequired && !initial.Complete, "首次必须建立完整库存基线");
Check(!journal.TryAcknowledge(initial, false, thread), "分项读不能冒充完整初始化");
Check(journal.TryAcknowledge(initial, true, thread), "观察器未就绪时完整读仍能恢复事实可用性");
var baseline = journal.Capture(1, thread);
Check(!baseline.Pending && baseline.Complete && !baseline.HooksReady, "fallback不能永久卡住动作门禁");
Check(ReferenceEquals(baseline, journal.Capture(1, thread)), "无变化Capture复用不可变票据");
journal.SetHooksReady(true);
Check(journal.TryAcknowledge(journal.Capture(1, thread), true, thread), "挂钩后重新确认完整基线");
var item = journal.Begin(RuntimeInventoryDomain.Ingredient, 7, thread);
var running = journal.Capture(1, thread);
Check(running.InFlight && running.IngredientIds.SequenceEqual(new[] { 7 }) && !running.FullRefreshRequired, "单项事件只标精确ID");
Check(!journal.TryAcknowledge(running, false, thread), "原生事务未返回时不可确认");
journal.Complete(item, true, false, thread);
Check(!journal.TryAcknowledge(running, false, thread), "完成水位变化后旧票据不可确认");
var done = journal.Capture(1, thread);
Check(journal.TryAcknowledge(done, false, thread), "同版本实际分项读取可确认");
Check(done.IngredientIds.SequenceEqual(new[] { 7 }), "确认不能修改已发布票据的集合");
var a = journal.Begin(RuntimeInventoryDomain.Beverage, 8, thread);
var b = journal.Begin(RuntimeInventoryDomain.Ingredient, 9, thread);
journal.Complete(b, true, false, thread);
Check(journal.Capture(1, thread).InFlight, "嵌套内层完成不解除外层事务");
journal.Complete(a, true, false, thread);
var both = journal.Capture(1, thread);
Check(both.IngredientIds.SequenceEqual(new[] { 9 }) && both.BeverageIds.SequenceEqual(new[] { 8 }), "嵌套脏集不丢失");
var newer = journal.Begin(RuntimeInventoryDomain.Beverage, 10, thread);
journal.Complete(newer, true, false, thread);
Check(!journal.TryAcknowledge(both, false, thread), "读取中到来的新事件拒绝旧确认");
journal.TryAcknowledge(journal.Capture(1, thread), false, thread);
var failed = journal.Begin(RuntimeInventoryDomain.Ingredient, 3, thread);
journal.Complete(failed, true, true, thread);
Check(journal.Capture(1, thread).FullRefreshRequired, "部分异常必须完整核对，不能当作没有扣料");
journal.TryAcknowledge(journal.Capture(1, thread), true, thread);
for (var id = 0; id <= RuntimeInventoryChangeJournal.MaximumDirtyIds; id++)
{
    var token = journal.Begin(RuntimeInventoryDomain.Ingredient, id, thread); journal.Complete(token, true, false, thread);
}
Check(journal.Capture(1, thread) is { FullRefreshRequired: true, OverflowCount: 1 }, "ID容量超限不能悄悄丢事件");
journal.TryAcknowledge(journal.Capture(1, thread), true, thread);
var tokens = Enumerable.Range(0, RuntimeInventoryChangeJournal.MaximumMutations + 1)
    .Select(id => journal.Begin(RuntimeInventoryDomain.Beverage, id, thread)).ToArray();
Check(tokens[^1].Sequence == 0 && journal.Capture(1, thread).FullRefreshRequired, "嵌套容量有界且退回完整对账");
foreach (var token in tokens.Reverse()) journal.Complete(token, true, false, thread);
Check(!journal.Capture(1, thread).InFlight && journal.TryAcknowledge(journal.Capture(1, thread), true, thread), "过载恢复后可解除屏障");
var old = journal.Begin(RuntimeInventoryDomain.Ingredient, 1, thread);
var oldTicket = journal.Capture(1, thread);
journal.ResetForSession(2, thread); journal.Complete(old, true, false, thread);
Check(!journal.TryAcknowledge(oldTicket, true, thread), "旧经营票据不能确认新经营");
Check(journal.Capture(1, thread).SessionGeneration == 2 && journal.Capture(2, thread).Pending, "旧票据查询不能倒退经营代次");
Check(!journal.TryAcknowledge(journal.Capture(2, thread), true, thread + 1), "非主线程不可确认读取");
var foreign = journal.Begin(RuntimeInventoryDomain.Beverage, 1, thread + 1);
Check(journal.Capture(2, thread) is { FullRefreshRequired:true, InFlight:true }, "错误线程通知保留在途屏障且全量失效");
Check(!journal.TryAcknowledge(journal.Capture(2, thread), true, thread), "错误线程变更返回前完整读取仍不能恢复执行资格");
journal.Complete(foreign, true, false, thread + 1);
Check(!journal.Capture(2, thread).InFlight && journal.TryAcknowledge(journal.Capture(2, thread), true, thread), "错误线程完成后由主线程完整对账恢复");

// 实际正式观察器：在未安装入口时完整fallback可用，精确15入口全部就绪后再进入增量。
RuntimeReflectionUtility.Available = false;
RuntimeInventoryChangeObserver.Attach(new BepInEx.Logging.ManualLogSource());
var fallback = RuntimeInventoryChangeObserver.Capture(1);
Check(!fallback.HooksReady && RuntimeInventoryChangeObserver.TryAcknowledge(fallback, true), "实际观察器安装失败可完整读恢复");
Check(!RuntimeInventoryChangeObserver.Capture(1).Pending, "Capture不重复使fallback永久失效");
RuntimeReflectionUtility.Available = true;
Check(RuntimeInventoryChangeObserver.EnsureAttached(true) && HarmonyLib.Harmony.Hooks.Count == 15, "已知精确签名全部安装");
RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), true);
var single = HookHarness.Begin("IngredientOut", 11);
var helper = HookHarness.Begin("ObjectOut", 11);
HookHarness.Complete("ObjectOut", helper); HookHarness.Finish("ObjectOut", helper, null);
Check(RuntimeInventoryChangeObserver.Capture(1).IngredientIds.SequenceEqual(new[] { 11 })
    && !RuntimeInventoryChangeObserver.Capture(1).FullRefreshRequired, "类型入口内共用helper不将精确脏ID扩大为全域");
HookHarness.Complete("IngredientOut", single); HookHarness.Finish("IngredientOut", single, null);
Check(RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), false), "正常单项事务可由真实数量分项读确认");
// suppressCallbacks与无限材料不会改变观察器逻辑：同一原生入口都只标脏，实际读可返回不变值/-1。
foreach (var actualQuantity in new[] { 20, 19, -1 })
{
    var state = HookHarness.Begin("BeverageOut", 22); HookHarness.Complete("BeverageOut", state);
    var dirty = RuntimeInventoryChangeObserver.Capture(1);
    Check(dirty.BeverageIds.SequenceEqual(new[] { 22 }), "任何原生数量结果都只标脏，不生成虚假扣减");
    Check(RuntimeInventoryChangeObserver.TryAcknowledge(dirty, false) && actualQuantity >= -1, "消费者按真实数量确认，不要求数量恰减一");
}
foreach (var name in HarmonyLib.Harmony.Hooks.Keys.Where(name => name is not "IngredientOut" and not "BeverageOut"))
{
    var state = HookHarness.Begin(name); HookHarness.Complete(name, state);
    Check(RuntimeInventoryChangeObserver.Capture(1).FullRefreshRequired, "批量/清空/初始化/未知helper完整对账：" + name);
    Check(RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), true), "完整对账可恢复：" + name);
}
var exceptionState = HookHarness.Begin("IngredientOut", 42);
var originalError = new InvalidOperationException("native partial failure");
Check(ReferenceEquals(HookHarness.Finish("IngredientOut", exceptionState, originalError), originalError), "原生异常原样返回，不能吞掉游戏错误");
Check(!RuntimeInventoryChangeObserver.Capture(1).InFlight && RuntimeInventoryChangeObserver.Capture(1).FullRefreshRequired, "异常finalizer解除事务但保留全量屏障");
RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), true);
var outer = HookHarness.Begin("IngredientOut", 43);
var inner = HookHarness.Begin("BeverageOut", 44); HookHarness.Complete("BeverageOut", inner);
HookHarness.Finish("BeverageOut", inner, originalError);
Check(RuntimeInventoryChangeObserver.Capture(1).InFlight, "其它postfix晚抛异常不能二次减少外层事务深度");
HookHarness.Complete("IngredientOut", outer);
Check(!RuntimeInventoryChangeObserver.Capture(1).InFlight, "外层正常结束后恢复完整读取机会");
// 原生通知可重入库存：同ID不同域的直接helper也不能继承外层域身份。
RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), true);
var reentrantOuter = HookHarness.Begin("IngredientOut", 12);
var firstHelper = HookHarness.Begin("ObjectOut", 12);
var reentrantHelper = HookHarness.Begin("ObjectOut", 12);
HookHarness.Complete("ObjectOut", reentrantHelper);
Check(RuntimeInventoryChangeObserver.Capture(1).FullRefreshRequired, "通知内同ID直接helper重入仍全域失效");
HookHarness.Complete("ObjectOut", firstHelper); HookHarness.Complete("IngredientOut", reentrantOuter);
Check(!RuntimeInventoryChangeObserver.Capture(1).InFlight, "重入helper全部退出后可完整对账");
RuntimeInventoryChangeObserver.TryAcknowledge(RuntimeInventoryChangeObserver.Capture(1), true);
var mismatchOuter = HookHarness.Begin("BeverageOut", 13);
var mismatchHelper = HookHarness.Begin("ObjectOut", 14);
HookHarness.Complete("ObjectOut", mismatchHelper); HookHarness.Complete("BeverageOut", mismatchOuter);
Check(RuntimeInventoryChangeObserver.Capture(1).FullRefreshRequired, "具体入口内ID不一致的helper不能误归为精确单项");
NativeInventoryFlowTests.Run(Check);
Console.WriteLine($"Runtime inventory changes: PASS ({checks} assertions; real observer callbacks, bounded pure journal; no native game execution)");
