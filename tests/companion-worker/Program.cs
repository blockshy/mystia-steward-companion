using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.Business.Domain.Support;
using MystiaStewardCompanion.Worker;

// 本测试程序集兼任故障注入子进程。生产WorkerHost没有这些控制入口，也不接受测试故障字段。
if (args.Contains("--parent-pid")) return await FaultChild(args);
if (args.Length == 3 && args[0] == "--parent-helper")
{
    var helper = new WorkerProcessClient(Options(args[1], args[2]));
    await helper.EvaluateOrdersAsync(Fixture.Components(), Fixture.Snapshot().ToJsonString(), "[]", 1);
    Console.WriteLine(helper.ProcessId); Console.Out.Flush();
    Environment.Exit(0); // 故意跳过Dispose，验证真实计算子进程的父进程生存期监测。
}
if (args.Length == 3 && args[0] == "--jsonl") return await JsonLines(args[1], args[2]);
if (args.Length != 2) throw new ArgumentException("参数为 WorkerHost.dll 和锁定 dotnet.exe；可加 --jsonl 运行完整目录传输审计。");
var workerPath = Path.GetFullPath(args[0]); var dotnet = Path.GetFullPath(args[1]);
var checks = 0;
void Check(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); checks++; }
async Task Reject(Func<Task> action, string label)
{
    try { await action(); } catch (Exception exception) when (exception is IOException or OperationCanceledException or TimeoutException) { checks++; return; }
    throw new InvalidOperationException(label);
}

// 帧格式使用内存流验证负长度、超限、半帧、重复段及尾随字节，读取不得按恶意长度分配。
var wire = new WorkerWireFrame(new WorkerWireHeader { Kind = "test", Sections = new[] { "body" } }, new[] { Encoding.UTF8.GetBytes("中文\0尾") });
using (var memory = new MemoryStream())
{
    await WorkerWireProtocol.WriteAsync(memory, wire, default); var valid = memory.ToArray(); memory.Position = 0;
    var read = await WorkerWireProtocol.ReadAsync(memory, default);
    Check(read!.Sections[0].SequenceEqual(wire.Sections[0]), "完整二进制段必须往返");
    foreach (var length in new[] { -1, 0, 7, WorkerWireProtocol.MaximumFrameBytes + 1 })
    {
        var bad = (byte[])valid.Clone(); BinaryPrimitives.WriteInt32LittleEndian(bad, length);
        await Reject(async () => { await WorkerWireProtocol.ReadAsync(new MemoryStream(bad), default); }, "非法帧长度未拒绝");
    }
    foreach (var length in new[] { -1, 0, WorkerWireProtocol.MaximumHeaderBytes + 1 })
    {
        var bad = (byte[])valid.Clone(); BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(4), length);
        await Reject(async () => { await WorkerWireProtocol.ReadAsync(new MemoryStream(bad), default); }, "非法头长度未拒绝");
    }
    foreach (var size in new[] { 1, 3, 7, valid.Length - 1 })
        await Reject(async () => { await WorkerWireProtocol.ReadAsync(new MemoryStream(valid[..size]), default); }, "半帧未拒绝");
    var trailing = valid.Concat(new byte[] { 0 }).ToArray(); BinaryPrimitives.WriteInt32LittleEndian(trailing, valid.Length - 3);
    await Reject(async () => { await WorkerWireProtocol.ReadAsync(new MemoryStream(trailing), default); }, "帧内尾随字节未拒绝");
    var segmentWord = 8 + BinaryPrimitives.ReadInt32LittleEndian(valid.AsSpan(4)) + 4;
    foreach (var length in new[] { -1, WorkerWireProtocol.MaximumSectionBytes + 1, valid.Length })
    {
        var bad = (byte[])valid.Clone(); BinaryPrimitives.WriteInt32LittleEndian(bad.AsSpan(segmentWord), length);
        await Reject(async () => { await WorkerWireProtocol.ReadAsync(new MemoryStream(bad), default); }, "段长度未拒绝");
    }
}
Check(await WorkerWireProtocol.ReadAsync(new MemoryStream(), default) == null, "帧间EOF必须正常结束");
using (var memory = new MemoryStream())
{
    await WorkerWireProtocol.WriteAsync(memory, new(new WorkerWireHeader { Sections = new[] { "same", "same" } }, new[] { Array.Empty<byte>(), Array.Empty<byte>() }), default);
    memory.Position = 0;
    await Reject(async () => { await WorkerWireProtocol.ReadAsync(memory, default); }, "重复段未拒绝");
}

var components = Fixture.Components(); var snapshot = Fixture.Snapshot();
var inputBefore = snapshot.ToJsonString(); var oracle = Expected(components, snapshot);
Check(oracle["recommendations"]!.AsArray()[0]!["executionPlans"]!.AsArray().Count > 1, "基准必须有真实完整备选");
var expectedDisplay = Clone(oracle); expectedDisplay.Remove("normalExecutionTargets");
// 调度并发与游戏内置顶只改变下一次调度或辅助目标。整场推荐在相同经营现场与数据下
// 必须复用；同菜行数仍参与外层输出签名，逐单缓存另负责无需求解的兼容行裁剪。
{
    var preferences = JsonNode.Parse(components.PreferencesJson)!.AsObject();
    var catalog = RuntimeDataNormalizer.Build(JsonNode.Parse(components.CatalogJson)!.AsObject());
    string OrderKey(JsonObject? source = null) => BusinessQueries.BuildOrderInput(source ?? snapshot, catalog, preferences, new(), new()).ToOrderCacheKey();
    var original = OrderKey();
    preferences["autoNormalConcurrency"] = 6;
    preferences["normalGameUiPinningEnabled"] = false;
    Check(OrderKey() == original, "修改调度或游戏辅助不应使整场推荐失效");
    preferences["rareOrderColorBandEnabled"] = true;
    preferences["normalOrderColorBandEnabled"] = false;
    Check(OrderKey() == original, "分别切换订单色条必须命中原整场推荐缓存");
    preferences["recipeVariantLimitPerBase"] = 1;
    Check(OrderKey() != original, "扁平兼容行必须按当前显示上限重新发布");
    // 锅列表暂不可读时仍须比较完整的原始业务事实，但视觉偏好不成为整场缓存输入。
    var missingSnapshot = Clone(snapshot); missingSnapshot["recommendationState"] = null;
    var missingRuntime = OrderKey(missingSnapshot);
    preferences["rareOrderColorBandEnabled"] = false;
    Check(OrderKey(missingSnapshot) == missingRuntime && missingRuntime != original, "现场暂缺时色条不应改变推荐键或冒用完整现场的键");
}
using (var client = new WorkerProcessClient(Options(workerPath, dotnet)) { DiagnosticsEnabled = true })
{
    var invalidations = 0;
    client.Invalidated += () => Interlocked.Increment(ref invalidations);
    var first = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 101);
    Check(client.ProcessId != Environment.ProcessId && client.ProcessId > 0, "必须真实隔离进程");
    Check(first.InputVersion == 101 && first.Epoch.Length == 32 && !first.Reused && first.ComponentUpdates == 3, "冷请求身份与三组件");
    Check(Text(first.DisplayJson) == expectedDisplay.ToJsonString(), "独立进程完整展示与同引擎oracle严格一致");
    Check(Text(first.SummaryJson) == WorkerExecutionProjection.Build(oracle).ToJsonString(), "摘要与完整结果首项一致");
    var primary = JsonNode.Parse(first.SummaryJson.Span)!["recommendations"]![0]!["executionPlans"]!.AsArray();
    Check(primary.Count == 1, "摘要只恢复同次选择的首项");
    Check(snapshot.ToJsonString() == inputBefore, "公开输入不变");
    var statistics = JsonNode.Parse(first.DiagnosticsJson.Span)!;
    Check(statistics["stages"]!.AsArray().Count > 0 && statistics["cacheEntries"]!.GetValue<int>() <= 32
        && statistics["cacheRetainedBytes"]!.GetValue<long>() <= 32L * 1024 * 1024, "诊断与原缓存容量");
    client.DiagnosticsEnabled = false;
    var hot = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 102);
    Check(hot.DisplayUnchanged && hot.Reused && hot.ResultRevision == first.ResultRevision && hot.ComponentUpdates == 0, "热请求不重传目录/展示");
    Check(hot.SummaryJson.Span.SequenceEqual(first.SummaryJson.Span), "诊断开关不改变输出");
    Check(JsonNode.Parse(hot.DiagnosticsJson.Span)!["stages"]!.AsArray().Count == 0, "关闭诊断不收集细阶段");
    var visualProfile = JsonNode.Parse(components.PreferencesJson)!.AsObject();
    visualProfile["rareOrderColorBandEnabled"] = false; visualProfile["normalOrderColorBandEnabled"] = true;
    var restyled = await client.EvaluateOrdersAsync(components with { PreferencesJson = visualProfile.ToJsonString() },
        snapshot.ToJsonString(), "[]", 102);
    Check(restyled.Reused && restyled.DisplayUnchanged && restyled.ResultRevision == hot.ResultRevision
        && restyled.SummaryJson.Span.SequenceEqual(hot.SummaryJson.Span), "真 Worker 应对顶部色条变更零重算并复用相同的执行摘要");
    // 修改调用方解析出的摘要不能影响缓存；正文为空时调用方保留此前相同revision的展示字节。
    var mutable = JsonNode.Parse(hot.SummaryJson.Span)!.AsObject(); mutable.Clear();
    var third = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 103);
    Check(third.SummaryJson.Span.SequenceEqual(first.SummaryJson.Span), "外部摘要树不污染下次结果");
    snapshot["nightBusiness"]!["orders"]![0]!["patienceRemainingRatio"] = 0.123;
    var observation = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 104);
    Check(observation.DisplayUnchanged && observation.Reused, "等待条观察不重复计算");
    // 同时存在普客与稀客时切换同一实物锅的忙闲。整场正文、修订与执行摘要都应复用，
    // 回复仍绑定新输入版本；换成另一型号时必须重新求解。
    var operating = Clone(snapshot);
    client.DiagnosticsEnabled = true;
    var rules = new JsonObject {
        ["status"] = "ready", ["activeTimedBuffIds"] = new JsonArray(), ["lockedRecipeIds"] = new JsonArray(),
        ["menuRecipeIds"] = new JsonArray(101), ["sealedIngredientIds"] = new JsonArray(), ["sealedIngredientTagIds"] = new JsonArray(),
        ["extraCookTagIds"] = new JsonArray(), ["freeCook"] = false, ["ingredientCostMultiplier"] = 1,
        ["freeBeverage"] = false, ["beverageCostMultiplier"] = 1, ["signature"] = "fixture-clear",
    };
    operating["recommendationState"]!["nightCookingRules"] = rules;
    var currentRules = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 1040);
    Check(!currentRules.Reused && currentRules.ResultRevision > observation.ResultRevision, "本夜制作事实进入整场推荐键");
    var cooker = operating["recommendationState"]!["placedCookers"]![0]!.AsObject();
    cooker["automationAvailable"] = false;
    cooker["automationAvailability"] = "Unavailable";
    cooker["automationAvailabilityDiagnostic"] = "cooking";
    cooker["unavailableReason"] = "制作中";
    var busy = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 1041);
    Check(busy.Reused && busy.DisplayUnchanged && busy.ResultRevision == currentRules.ResultRevision && busy.InputVersion == 1041
        && busy.SummaryJson.Span.SequenceEqual(currentRules.SummaryJson.Span), "锅忙只更新调度帧，整场推荐零重算");
    cooker["automationAvailable"] = true;
    cooker["automationAvailability"] = "ExtractedResidual";
    var freed = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 1042);
    Check(freed.Reused && freed.DisplayUnchanged && freed.ResultRevision == busy.ResultRevision, "同一锅恢复可预约，沿用本夜整场结果");
    Check(JsonNode.Parse(busy.DiagnosticsJson.Span)!["sameLayoutAvailabilityChanged"]!.GetValue<bool>() &&
        JsonNode.Parse(freed.DiagnosticsJson.Span)!["sameLayoutAvailabilityChanged"]!.GetValue<bool>(),
        "相邻有效帧的两次忙闲变化都可与真实复用回执对账");
    cooker["cookerId"] = 5;
    var replacement = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 1043);
    Check(!replacement.Reused && replacement.ResultRevision > busy.ResultRevision, "原位更换同类厨具触发推荐更新");
    Check(!JsonNode.Parse(replacement.DiagnosticsJson.Span)!["sameLayoutAvailabilityChanged"]!.GetValue<bool>(),
        "原位换型号不能算作同一组厨具忙闲变化");
    // 模拟同帧既开锅又扣料。整批确实失配时，只应标出进入推荐键的库存；
    // 同一实物的预约状态仍可独立核对，不能误报成摆放或配方发生变化。
    cooker["automationAvailable"] = false;
    cooker["automationAvailability"] = "Unavailable";
    operating["recommendationState"]!["ownedIngredientQty"]!["1"] = 98;
    var simultaneous = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 10432);
    var inputChanges = JsonNode.Parse(simultaneous.DiagnosticsJson.Span)!;
    Check(!simultaneous.Reused && inputChanges["sameLayoutAvailabilityChanged"]!.GetValue<bool>() &&
        inputChanges["changedRecommendationInputs"]!.AsArray().Select(x => x!.GetValue<string>())
            .SequenceEqual(new[] { "ownedIngredientQty" }), "同帧开锅扣料由库存导致重新推荐");
    rules["activeTimedBuffIds"] = new JsonArray(24);
    rules["signature"] = "fixture-culture";
    var changedBuff = await client.EvaluateOrdersAsync(components, operating.ToJsonString(), "[]", 1044);
    Check(!changedBuff.Reused && changedBuff.ResultRevision > replacement.ResultRevision, "有效 BUFF 改变后重新推荐");
    await WorkerCookerPreferenceTests.Run(client, Check);
    snapshot["nightBusiness"]!["orders"]![0]!["traceId"] = "R-0002";
    var newIdentity = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 105);
    var identityExpected = Expected(components, snapshot); identityExpected.Remove("normalExecutionTargets");
    Check(!newIdentity.DisplayUnchanged && Text(newIdentity.DisplayJson) == identityExpected.ToJsonString(), "新订单完整重绑");
    var catalog = JsonNode.Parse(components.CatalogJson)!.AsObject(); catalog["recipes"]![0]!["name"] = "同数量更新";
    components = components with { CatalogJson = catalog.ToJsonString() };
    var changed = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 106);
    var changedExpected = Expected(components, snapshot); changedExpected.Remove("normalExecutionTargets");
    Check(changed.ComponentUpdates == 1 && Text(changed.DisplayJson) == changedExpected.ToJsonString(), "同数量目录变更只传一组件且失效");
    var pageIntent = new JsonObject { ["protocolVersion"] = MystiaStewardCompanion.Contracts.BusinessProtocol.Version,
        ["kind"] = "rare", ["customerId"] = 201, ["selectedPlace"] = "妖怪兽道", ["foodTag"] = "素", ["beverageTag"] = "水果" }.ToJsonString();
    var pageExpected = BusinessQueries.EvaluatePage(JsonNode.Parse(pageIntent)!.AsObject(), snapshot,
        RuntimeDataNormalizer.Build(catalog), JsonNode.Parse(components.PreferencesJson)!.AsObject(),
        JsonNode.Parse(components.CustomRecipesJson)!.AsObject());
    var page = await client.EvaluatePageAsync(components, snapshot.ToJsonString(), pageIntent, 107);
    Check(Text(page.DisplayJson) == pageExpected.ToJsonString() && page.ComponentUpdates == 0, "页面与订单共进程及完整规则");
    var epoch = client.Epoch; var pid = client.ProcessId!.Value;
    using (var process = Process.GetProcessById(pid)) { process.Kill(true); await process.WaitForExitAsync(); }
    for (var wait = 0; wait < 80 && (client.Epoch.Length != 0 || Volatile.Read(ref invalidations) != 1); wait++) await Task.Delay(25);
    Check(client.Epoch.Length == 0 && Volatile.Read(ref invalidations) == 1, "自然退出必须主动原子撤销epoch并通知一次");
    var restarted = await client.EvaluateOrdersAsync(components, snapshot.ToJsonString(), "[]", 108);
    Check(restarted.Epoch != epoch && restarted.ComponentUpdates == 3 && !restarted.DisplayUnchanged, "崩溃重启必须换epoch重传所有组件");
    await Task.Delay(40);
    Check(client.Epoch == restarted.Epoch && Volatile.Read(ref invalidations) == 1, "旧进程退出通知不能污染新epoch");
    // 强制模拟旧Exited已读到旧epoch后被抢占，再在新进程就绪后恢复执行；仅依赖自然
    // 调度很难稳定覆盖这个窗口。调用正式CAS方法，保证迟到通知不会撤销当前执行资格。
    typeof(WorkerProcessClient).GetMethod("RevokeEpoch", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(client, new object[] { epoch });
    Check(client.Epoch == restarted.Epoch && Volatile.Read(ref invalidations) == 1, "迟到旧epoch CAS必须无副作用");
    pid = client.ProcessId!.Value; client.Dispose();
    Check(await Gone(pid) && Volatile.Read(ref invalidations) == 2, "Dispose必须终止子进程且撤销新epoch");
}

var self = Assembly.GetExecutingAssembly().Location;
foreach (var fault in new[] { "wrong-epoch", "wrong-request", "wrong-version", "first-empty", "truncated", "timeout" })
{
    using var client = new WorkerProcessClient(Options(self, dotnet) with { RequestTimeout = TimeSpan.FromSeconds(2) });
    await Reject(() => client.EvaluateOrdersAsync(Fixture.Components(), "{\"testFault\":\"" + fault + "\"}", "[]", 1), fault);
    Check(client.Epoch.Length == 0 && client.ProcessId == null, "故障不得保留旧进程/epoch");
}
using (var client = new WorkerProcessClient(Options(self, dotnet)))
{
    await client.EvaluateOrdersAsync(Fixture.Components(), "{}", "[]", 1);
    var pid = client.ProcessId!.Value;
    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
    await Reject(() => client.EvaluateOrdersAsync(Fixture.Components(), "{\"testFault\":\"timeout\"}", "[]", 2, cancel.Token), "取消挂起请求");
    Check(client.Epoch.Length == 0 && await Gone(pid), "取消必须结束真实在途子进程");
}
using (var client = new WorkerProcessClient(Options(workerPath, dotnet) with { ExpectedWorkerSha256 = new string('0', 64) }))
    await Reject(() => client.EvaluateOrdersAsync(Fixture.Components(), "{}", "[]", 1), "错误构建身份");

// 父进程异常退出后，子进程必须自行结束；测试父不是游戏，所有进程都位于隔离测试目录。
var parentStart = new ProcessStartInfo(dotnet) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
    RedirectStandardOutput = true, RedirectStandardError = true };
foreach (var argument in new[] { self, "--parent-helper", workerPath, dotnet }) parentStart.ArgumentList.Add(argument);
using (var parent = Process.Start(parentStart)!)
{
    var child = int.Parse((await parent.StandardOutput.ReadLineAsync())!); await parent.WaitForExitAsync();
    Check(parent.ExitCode == 0 && await Gone(child), "父进程退出不留下孤儿worker");
}
Console.WriteLine(JsonSerializer.Serialize(new { ok = true, checks, scope = "real-child-process, framing, versions, ownership, crash/cancel/timeout/parent-exit" }));
return 0;

static WorkerProcessOptions Options(string assembly, string dotnet) => new(assembly,
    WorkerBuildIdentity.FileSha256(Path.Combine(Path.GetDirectoryName(assembly)!, "MystiaStewardCompanion.Business.dll")),
    // self-contained启动的是apphost.exe，握手校验仍是同目录受管入口DLL；开发DLL模式
    // 与正式EXE模式共用同一套真实进程断言，不能拿EXE文件哈希冒充受管入口身份。
    WorkerBuildIdentity.FileSha256(Path.ChangeExtension(assembly, ".dll"))) { DotnetPath = dotnet };
static string Text(ReadOnlyMemory<byte> value) => Encoding.UTF8.GetString(value.Span);
static JsonObject Clone(JsonObject value) => JsonNode.Parse(value.ToJsonString())!.AsObject();
static JsonObject Expected(WorkerComponents components, JsonObject snapshot) => OrderRecommendationService.Evaluate(BusinessQueries.BuildOrderInput(
    snapshot, RuntimeDataNormalizer.Build(JsonNode.Parse(components.CatalogJson)), JsonNode.Parse(components.PreferencesJson)!.AsObject(),
    JsonNode.Parse(components.CustomRecipesJson)!.AsObject(), new JsonArray()));
static async Task<bool> Gone(int pid)
{
    for (var index = 0; index < 160; index++)
    {
        try { using var process = Process.GetProcessById(pid); if (process.HasExited) return true; }
        catch (ArgumentException) { return true; }
        await Task.Delay(25);
    }
    return false;
}

static async Task<int> FaultChild(string[] arguments)
{
    var launch = Enumerable.Range(0, arguments.Length / 2).ToDictionary(index => arguments[index * 2], index => arguments[index * 2 + 1]);
    var epoch = Guid.NewGuid().ToString("N"); using var input = Console.OpenStandardInput(); using var output = Console.OpenStandardOutput();
    await WorkerWireProtocol.WriteAsync(output, new(new WorkerWireHeader { Kind = "ready", Session = launch["--session"], Epoch = epoch,
        ParentPid = int.Parse(launch["--parent-pid"]), ParentStartTimeUtcTicks = long.Parse(launch["--parent-start"]),
        BusinessSha256 = launch["--business-sha256"], WorkerSha256 = launch["--worker-sha256"] }, Array.Empty<byte[]>()), default);
    while (await WorkerWireProtocol.ReadAsync(input, default) is { } request)
    {
        var snapshot = request.Sections[Array.IndexOf(request.Header.Sections, "snapshot")];
        var mode = JsonNode.Parse(snapshot)?["testFault"]?.GetValue<string>() ?? "";
        if (mode == "timeout") { await Task.Delay(Timeout.Infinite); return 0; }
        if (mode == "truncated") { await output.WriteAsync(new byte[] { 10, 0 }); await output.FlushAsync(); return 0; }
        var header = request.Header;
        header.Kind = "orders-result"; header.ResultRevision = 1;
        if (mode == "wrong-epoch") header.Epoch = Guid.NewGuid().ToString("N");
        if (mode == "wrong-request") header.RequestId++;
        if (mode == "wrong-version") header.InputVersion++;
        header.Sections = new[] { "display", "summary", "diagnostics" };
        await WorkerWireProtocol.WriteAsync(output, new(header, new[] { mode == "first-empty" ? Array.Empty<byte>() : Encoding.UTF8.GetBytes("{}"),
            Encoding.UTF8.GetBytes("{}"), Encoding.UTF8.GetBytes("{}") }), default);
    }
    return 0;
}

static async Task<int> JsonLines(string workerPath, string dotnet)
{
    // Node审计器固定发送UTF8；Windows控制台默认代码页不能参与离线管道协议，否则中文
    // 目录可能被错误解码。生产Worker使用原始二进制流，不依赖Console文本编码。
    Console.InputEncoding = new UTF8Encoding(false);
    Console.OutputEncoding = new UTF8Encoding(false);
    WorkerProcessClient? client = null; byte[]? display = null; string epoch = ""; long version = 0;
    try
    {
        while (await Console.In.ReadLineAsync() is { } line)
        {
            try
            {
                var request = JsonNode.Parse(line)!.AsObject();
                if (request["reset"]?.GetValue<bool>() == true) { client?.Dispose(); client = null; display = null; epoch = ""; }
                client ??= new WorkerProcessClient(Options(workerPath, dotnet));
                client.DiagnosticsEnabled = request["diagnostics"]?.GetValue<bool>() == true;
                var components = new WorkerComponents(request["catalog"]!.ToJsonString(), request["preferences"]!.ToJsonString(),
                    request["customRecipes"]!.ToJsonString());
                var started = Stopwatch.StartNew(); var before = GC.GetTotalAllocatedBytes();
                var page = request["operation"]?.GetValue<string>() == "page";
                var response = page ? await client.EvaluatePageAsync(components, request["snapshot"]!.ToJsonString(), request["intent"]!.ToJsonString(), ++version)
                    : await client.EvaluateOrdersAsync(components, request["snapshot"]!.ToJsonString(), request["rejectedRecipeKeys"]?.ToJsonString() ?? "[]", ++version);
                var elapsed = started.Elapsed.TotalMilliseconds; var parentAllocated = GC.GetTotalAllocatedBytes() - before;
                if (!page)
                {
                    if (epoch != response.Epoch) display = null;
                    epoch = response.Epoch;
                    if (!response.DisplayUnchanged) display = response.DisplayJson.ToArray();
                }
                var result = JsonNode.Parse(page ? response.DisplayJson.Span : display!.AsSpan())!.AsObject();
                var summary = page ? null : JsonNode.Parse(response.SummaryJson.Span)!.AsObject();
                if (summary != null) result["normalExecutionTargets"] = JsonNode.Parse(summary["normalExecutionTargets"]!.ToJsonString());
                Console.WriteLine(new JsonObject { ["ok"] = true, ["result"] = result, ["summary"] = summary,
                    ["elapsedMs"] = elapsed, ["parentAllocatedBytes"] = parentAllocated, ["reused"] = response.Reused,
                    // 展示正文与执行摘要使用两条不同的通道。统计 Worker 实际返回的未压缩 UTF-8
                    // 字节数；命中原展示正文时为零，避免把测试桥重组的 JSON 误记为传输成本。
                    ["displayBodyBytes"] = response.DisplayJson.Length, ["summaryBodyBytes"] = response.SummaryJson.Length,
                    ["componentUpdates"] = response.ComponentUpdates, ["sentBodyBytes"] = response.SentBodyBytes,
                    ["worker"] = JsonNode.Parse(response.DiagnosticsJson.Span) }.ToJsonString());
            }
            catch (Exception exception) { client?.Dispose(); client = null; display = null; Console.WriteLine(JsonSerializer.Serialize(new { ok = false, error = exception.ToString() })); }
        }
    }
    finally { client?.Dispose(); }
    return 0;
}
