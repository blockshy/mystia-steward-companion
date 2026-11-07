using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BepInEx.Logging;
using MystiaStewardCompanion.Business.Application;
using MystiaStewardCompanion.Business.Domain.Orders;
using MystiaStewardCompanion.LocalApi;
using J = MystiaStewardCompanion.Business.Domain.Recommendation.RecommendationJson;

/// <summary>
/// 怪诞料理第一阶段的普客积单回归。默认使用自包含目录，先以真实稀客计算占满缓存，
/// 再切换八笔普客；可选 --catalog-path 使用本机完整归一化目录，不能依赖该文件通过默认门禁。
/// 容量回归以重复计算次数为确定性断言，持续流只检查实际推进及安全边界，不以耗时成绩判定性能。
/// 游戏适配器是受控托管替身；本测试不加载 Unity、不连接真实游戏、不读取用户配置。
/// </summary>
internal static class WackyBacklogStreamTests
{
    private const string Client = "11111111-1111-1111-1111-111111111111";
    private static readonly string[] CookerNames = { "煮锅", "烧烤架", "油锅", "蒸锅", "料理台" };

    internal static async Task Run(JsonElement profile, string? catalogPath = null, bool splitBeverage = false)
    {
        var catalog = catalogPath == null ? SyntheticCatalog()
            : J.Obj(JsonNode.Parse(File.ReadAllText(Path.GetFullPath(catalogPath))));
        catalog["source"] = "runtime"; catalog["status"] = "complete"; catalog["isComplete"] = true;
        foreach (var interval in new[] { 250, 500 }) await RunStream(profile, catalog, interval, catalogPath != null, splitBeverage);
    }

    private static async Task RunStream(JsonElement profile, JsonObject catalog, int interval, bool fullCatalog, bool splitBeverage)
    {
        var directory = Path.GetFullPath(Path.Combine("temp", "mystia-wacky-backlog-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(directory);
        var log = Logger.CreateLogSource("business-wacky-backlog-offline");
        var checks = 0;
        void Check(bool value, string label) { checks++; if (!value) throw new InvalidOperationException(label); }
        var settings = J.Obj(JsonNode.Parse(profile.GetRawText()));
        foreach (var key in new[] { "automationEnabled", "autoNormalOrderEnabled", "autoNormalStartCooking",
            "autoNormalTakeBeverage", "autoNormalDeliverFood", "autoNormalCompleteOrder" }) settings[key] = true;
        settings["autoNormalConcurrency"] = 6; settings["autoRareOrderEnabled"] = false;
        settings["gameUiEnabled"] = false;
        var snapshot = Snapshot(catalog);
        var inputGate = new object();
        var effects = new HashSet<string>(StringComparer.Ordinal);
        var beverageEffects = new HashSet<string>(StringComparer.Ordinal);
        var beverageConsumption = new Dictionary<int, int>();
        var rejected = new List<string>();
        using var release = new ManualResetEventSlim();
        var entered = NewRequestSignal();
        var returned = NewBoolSignal();
        var blockNext = 1;
        LocalApiServer? host = null;

        // 闩锁模拟已排队但尚未执行的 Unity 动作。只有宿主提供的最终许可仍有效，且本轮
        // 精确 trace/key 仍存在时，替身才记录一次副作用；测试不会用缓存结果自行恢复许可。
        host = new LocalApiServer(directory, log, request =>
        {
            var blocked = Interlocked.Exchange(ref blockNext, 0) == 1;
            if (blocked)
            {
                entered.TrySetResult(request);
                if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException("怪诞回归的受控动作未释放。");
            }
            bool allowed;
            var yielded = false;
            lock (inputGate)
            {
                allowed = request.IsBusinessInputCurrent?.Invoke() == true;
                var order = J.Objects(snapshot["normalBusiness"]?["orders"]).SingleOrDefault(row =>
                    J.Str(row["traceId"]) == request.TraceId && J.Str(row["orderKey"]) == request.OrderKey);
                if (allowed)
                {
                    if (order == null || J.Bool(order["hasEvaluated"]))
                        throw new InvalidOperationException("当前许可对应的精确订单不存在，或同一订单被重复执行。");
                    yielded = splitBeverage && !J.Bool(order["hasServedBeverage"]);
                    if (!yielded && !effects.Add(request.TraceId)) throw new InvalidOperationException("同一订单重复执行完成动作。");
                    // 送酒是真实事故中的有效推荐输入变化，不能只更新 hasEvaluated 来测试一个
                    // 永远命中的理想流。使用宿主实际请求的替代酒水编号扣一份托管库存，让其他
                    // 未完成订单重新排序酒水并绑定新帧；这里不声称复现原生取酒或食材交易。
                    if (!splitBeverage || yielded)
                    {
                        if (!request.AutoTakeBeverage || !beverageEffects.Add(request.TraceId))
                            throw new InvalidOperationException("同一生命周期重复送酒或请求未授权送酒。");
                        var beverages = J.Obj(snapshot["recommendationState"]?["ownedBeverageQty"]);
                        var beverageKey = J.Key(request.BeverageId);
                        var quantity = J.Num(beverages[beverageKey], -1);
                        if (!double.IsFinite(quantity) || quantity < 1)
                            throw new InvalidOperationException("宿主请求的实际酒水没有足够夹具库存。");
                        beverages[beverageKey] = quantity - 1;
                        beverageConsumption.TryGetValue(request.BeverageId, out var consumed);
                        beverageConsumption[request.BeverageId] = consumed + 1;
                    }
                    else if (request.AutoTakeBeverage || !request.AutoStartCooking)
                        throw new InvalidOperationException("送酒后新请求没有正确保留开锅并取消重复送酒。");
                    // 成功回执同时发布新的现场事实。原批次剩余命令随版本变化失效，必须由宿主
                    // Abandon 后重新计划；这比整个批次都消费同一静态快照更接近真实游戏。
                    order["hasServedBeverage"] = true;
                    if (!yielded) { order["hasServedFood"] = true; order["hasEvaluated"] = true; }
                    snapshot["snapshotSignature"] = (yielded ? "beverage-" : "effect-") + request.TraceId;
                    host!.Publish(snapshot, catalog);
                }
                else rejected.Add(request.TraceId);
            }
            var result = new OrderPreparationResult
            { Ok = allowed, Prepared = allowed && !yielded, ServedFood = allowed && !yielded, ServedBeverage = allowed, CompletedOrder = allowed && !yielded };
            result.Automation.Outcome = allowed ? yielded ? "waiting" : "completed" : "cancelled";
            result.Automation.Stage = yielded ? "cooking-start" : "command";
            result.Automation.ReasonCode = allowed ? yielded ? "beverage-committed-yield" : "" : "business-input-stale";
            if (yielded) result.Steps.Add(new OrderPreparationStep { Code = "beverage-delivered", Ok = true, Skipped = false, Message = "受控酒水事务已确认，等待新快照后开锅。" });
            if (blocked) returned.TrySetResult(allowed);
            return result;
        });
        try
        {
            var authority = host.Authority.Register(Client, "wacky backlog", new CompanionDeviceRegisterRequest
            {
                ProtocolVersion = 1, ProfileSchemaVersion = CompanionDeviceAuthorityStore.ProfileSchemaVersion,
                Platform = "windows", AppVersion = "offline", Profile = JsonSerializer.SerializeToElement(settings),
            }, DateTime.UtcNow);

            // 三十二个预算形成三十二份不同最终投影，条目均由生产推荐代码生成。旧缓存会保护
            // 所有旧稀客最终投影，拒绝缓存后来的普客候选，导致每轮重新计算而不是普通冷启动。
            var seeded = host.SeedRareProjectionsForWackyTest(catalog, J.Obj(snapshot["recommendationState"]), settings);
            var seededCache = host.CacheStatistics;
            // 自包含目录精确触及三十二条上限；完整目录每份展示较大，可能先触及三十二 MiB
            // 字节上限并淘汰早期投影。两者均需真正计算三十二份不同预算，不能扩大容量迁就夹具。
            Check(seeded == 32 && (fullCatalog ? J.Num(seededCache["entries"]) > 0 : J.Num(seededCache["entries"]) == 32),
                $"容量回归必须生成三十二份真实稀客最终投影并保留历史缓存：generated={seeded}, cache={seededCache}。");
            host.Publish(snapshot, catalog);
            var first = host.ProbeRead(false, out _);
            Check(J.Objects(first["normalExecutionTargets"]).Count(row => row["target"] is JsonObject) == 8,
                "八种普客必须均产生真实、可绑定的怪诞第一阶段执行目标。");
            var misses = J.Num(host.CacheStatistics["misses"]);
            snapshot["snapshotSignature"] = "warm-observation";
            Observe(snapshot, 1);
            host.Publish(snapshot, catalog);
            var second = host.ProbeRead(false, out var reused);
            Check(!reused, "观察变化必须触发真实新帧求解，不能用整份旧 payload 命中掩盖容量饥饿。");
            Check(J.Num(host.CacheStatistics["misses"]) == misses,
                "旧稀客最终投影占满缓存后，第二轮怪诞普客仍新增冷计算：缓存容量导致普客持续饥饿。");
            Check(first["normalExecutionTargets"]!.ToJsonString() == second["normalExecutionTargets"]!.ToJsonString(),
                "只改变观察信息时，缓存复用不得改变八笔普客的执行目标。");
            Check(J.Num(host.CacheStatistics["entries"]) <= 32 && J.Num(host.CacheStatistics["bytes"]) <= 32 * 1024 * 1024,
                "恢复普客驻留不能扩大默认缓存条目或字节上限。");

            host.Start();
            await Until(() => J.Bool(host.Status()["isCurrent"]), "无租约预热没有取得当前帧。");
            Check(!entered.Task.IsCompleted && effects.Count == 0, "缓存命中不能在没有租约时调度。");
            host.GrantLease(Client, authority.AuthorityRevision, TimeSpan.FromSeconds(15));
            var oldRequest = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(oldRequest.IsBusinessInputCurrent?.Invoke() == true, "当前身份的初始排队许可应有效。");
            string replacementTrace; string replacedSelectionKey;
            lock (inputGate)
            {
                var oldOrder = J.Objects(snapshot["normalBusiness"]?["orders"]).Single(row => J.Str(row["traceId"]) == oldRequest.TraceId);
                replacedSelectionKey = OrderIdentityAndSorting.NormalKey(oldOrder);
                replacementTrace = "N-1001";
                // 同桌、同 ptr、同菜单与喜好，仅原生生命周期和 trace 改变。纯组合可复用，
                // 但旧命令必须拒绝，新身份必须重新绑定，不能继承旧订单的已完成状态。
                oldOrder["traceId"] = replacementTrace; oldOrder["orderLifecycleSequence"] = 1001;
                snapshot["snapshotSignature"] = "same-table-new-lifecycle";
                host.Publish(snapshot, catalog);
            }
            Check(oldRequest.IsBusinessInputCurrent?.Invoke() == false, "同桌换单没有撤销旧帧许可。");
            Check(J.Objects(BusinessQueries.BindNormalTargetRows(second["normalExecutionTargets"], snapshot))
                .Single(row => J.Str(row["orderKey"]) == replacedSelectionKey)["target"] == null,
                "旧生命周期的纯目标不能通过重新绑定直接授予同桌新订单执行资格。");
            host.ExpireLease(); release.Set();
            Check(!await returned.Task.WaitAsync(TimeSpan.FromSeconds(5)), "旧身份排队动作产生了副作用。");
            Check(!effects.Contains(oldRequest.TraceId), "已离场订单不应获得执行记录。");

            // 固定截止时间的自然到期与快照过期是不同边界。保持快照不变，等待旧租约真正到期，
            // 然后续约；后续租约不能追认已经排队的旧命令。只使用测试宿主已有的授权入口。
            release.Reset(); entered = NewRequestSignal(); returned = NewBoolSignal(); Interlocked.Exchange(ref blockNext, 1);
            host.GrantLease(Client, authority.AuthorityRevision, TimeSpan.FromSeconds(3));
            var leaseRequest = await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var expiry = host.ReadLeaseExpiryForTest(); var version = host.InputVersion;
            await Until(() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= expiry + 10, "短租约未自然到期。");
            Check(host.InputVersion == version && leaseRequest.IsBusinessInputCurrent?.Invoke() == false,
                "快照未变时，租约自然到期仍必须撤销排队许可。");
            host.GrantLease(Client, authority.AuthorityRevision, TimeSpan.FromSeconds(15));
            Check(leaseRequest.IsBusinessInputCurrent?.Invoke() == false, "续租错误追认了旧排队命令。");
            host.ExpireLease(); release.Set();
            Check(!await returned.Task.WaitAsync(TimeSpan.FromSeconds(5)), "租约到期的旧动作产生了副作用。");

            var advancedBefore = host.LastCoordinatorTimeForReuseTest();
            var currentVersions = new HashSet<string>(StringComparer.Ordinal);
            var watch = Stopwatch.StartNew(); var updates = 0; var lastPublish = -interval;
            var expected = J.Objects(snapshot["normalBusiness"]?["orders"]).Select(row => J.Str(row["traceId"])).ToHashSet(StringComparer.Ordinal);
            host.GrantLease(Client, authority.AuthorityRevision, TimeSpan.FromSeconds(15));
            // 截止时间只防止测试永远挂住，不把若干毫秒当作性能门槛。输入直到全部订单推进且
            // 至少两个当前版本发布后才停止；不能靠停止快照流获得唯一一次成功来通过此回归。
            while (true)
            {
                if (watch.ElapsedMilliseconds - lastPublish >= interval)
                {
                    lock (inputGate)
                    {
                        Observe(snapshot, ++updates); snapshot["snapshotSignature"] = "stream-" + updates;
                        host.Publish(snapshot, catalog);
                    }
                    host.GrantLease(Client, authority.AuthorityRevision, TimeSpan.FromSeconds(15));
                    lastPublish = (int)watch.ElapsedMilliseconds;
                }
                var status = host.Status();
                if (J.Bool(status["isCurrent"])) currentVersions.Add(J.Str(status["sourceSnapshotSignature"]));
                lock (inputGate) if (effects.SetEquals(expected) && updates >= 6 && currentVersions.Count >= 2) break;
                if (watch.Elapsed > TimeSpan.FromSeconds(fullCatalog ? 90 : 30))
                    throw new TimeoutException($"{interval}ms 连续输入没有推进全部普客：updates={updates}, current={currentVersions.Count}, "
                        + $"effects={string.Join(',', effects)}, beverages={string.Join(',', beverageEffects)}, cache={host.CacheStatistics}, status={status}。");
                await Task.Delay(10);
            }
            Check(host.LastCoordinatorTimeForReuseTest() > advancedBefore, "连续输入只更新展示，没有推进自动化协调器。");
            Check(effects.Contains(replacementTrace) && !effects.Contains(oldRequest.TraceId), "新生命周期未执行或旧生命周期被复活。");
            Check(rejected.Contains(oldRequest.TraceId) && rejected.Contains(leaseRequest.TraceId),
                "两个受控的失效排队命令都必须拒绝，不能通过直接丢弃测试请求伪造结果。");
            Check(beverageConsumption.Values.Sum() == expected.Count && beverageConsumption.All(item =>
                J.Num(snapshot["recommendationState"]?["ownedBeverageQty"]?[J.Key(item.Key)]) == 100 - item.Value),
                "每个成功订单必须按实际选定酒水扣一份库存；失效请求不能扣减，送酒后的连续流仍须完成全部订单。");
            Check(beverageEffects.SetEquals(expected), "送酒事务必须覆盖且只覆盖全部当前生命周期。");
            Console.WriteLine(J.Object(("suite", "wacky-backlog"), ("checks", checks), ("intervalMs", interval),
                ("fullCatalog", fullCatalog), ("splitBeverage", splitBeverage), ("updates", updates), ("currentVersions", currentVersions.Count),
                ("executedIdentities", effects.Count), ("rejectedQueuedCommands", rejected.Count),
                ("beverageConsumption", J.Array(beverageConsumption.OrderBy(item => item.Key).Select(item =>
                    J.Object(("beverageId", item.Key), ("quantity", item.Value))))),
                ("elapsedMs", watch.Elapsed.TotalMilliseconds), ("seededCache", seededCache), ("cache", host.CacheStatistics)).ToJsonString());
        }
        finally
        {
            release.Set(); await host.Stop(); Logger.Sources.Remove(log);
            // 仅清理由当前测试创建的独占目录；解析后的路径必须仍位于仓库 temp 范围内。
            var temporaryRoot = Path.GetFullPath("temp") + Path.DirectorySeparatorChar;
            if (directory.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase)) Directory.Delete(directory, recursive: true);
        }
    }

    private static TaskCompletionSource<OrderPreparationRequest> NewRequestSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static TaskCompletionSource<bool> NewBoolSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task Until(Func<bool> condition, string message)
    {
        var deadline = Environment.TickCount64 + 10000;
        while (!condition())
        { if (Environment.TickCount64 >= deadline) throw new TimeoutException(message); await Task.Delay(10); }
    }

    /// <summary>观察时间、比赛进度和物理厨具诊断都撤销旧输入，但不改变本轮可计算的料理组合。</summary>
    private static void Observe(JsonObject snapshot, int sequence)
    {
        foreach (var order in J.Objects(snapshot["normalBusiness"]?["orders"])) order["lastSeenAtUtc"] = "observed-" + sequence;
        var special = J.Obj(snapshot["specialBusiness"]);
        special["targetTimeProgress"] = sequence / 100d; special["lastTargetUpdatedUtc"] = "observed-" + sequence;
        foreach (var cooker in J.Objects(snapshot["recommendationState"]?["placedCookers"]))
            cooker["automationAvailabilityDiagnostic"] = "idle-observation-" + sequence;
    }

    /// <summary>原始点单和画像来自目录；全目录模式保留真实食品/顾客数据，仅库存与现场身份由夹具提供。</summary>
    private static JsonObject Snapshot(JsonObject data)
    {
        var snapshot = LeaseExpiryTests.Snapshot();
        // 此夹具明确提供完整的八笔活动订单；缺失字段不能作为让帧后重新执行的完整现场证据。
        J.Obj(snapshot["normalBusiness"])["ordersReadComplete"] = true;
        snapshot["automationSessionId"] = "wacky-backlog"; snapshot["snapshotSignature"] = "wacky-initial";
        snapshot["runtimeLoaded"] = true;
        snapshot["specialBusiness"] = J.Object(("active", true), ("challengeTypeAvailable", true),
            ("challengeType", "Story_WackyCookingCompetition"), ("phase", "Phase 1"),
            ("foodTargetTags", new JsonArray()), ("beverageTargetTags", new JsonArray()));
        var recipes = J.Objects(data["recipes"]).ToArray(); var beverages = J.Objects(data["beverages"]).ToArray();
        var customers = J.Objects(data["normalCustomers"]).Where(customer => J.Strings(customer["positiveTags"]).Length > 0
            && J.Strings(customer["beverageTags"]).Length > 0).Take(8).ToArray();
        if (customers.Length != 8 || recipes.Length == 0 || beverages.Length == 0) throw new InvalidOperationException("积单夹具至少需要八种普客与完整料理/酒水目录。");
        J.Obj(snapshot["normalBusiness"])["orders"] = J.Array(customers.Select((customer, index) => J.Object(
            ("traceId", "N-" + (index + 1)), ("orderKey", "ptr:" + (index + 256).ToString("x")),
            ("orderLifecycleSequence", index + 1), ("deskCode", index), ("guestId", customer["id"]), ("runtimeGuestId", customer["id"]),
            ("guestName", customer["name"]), ("foodId", recipes[index % recipes.Length]["id"]), ("beverageId", beverages[0]["id"]),
            ("foodName", recipes[index % recipes.Length]["name"]), ("beverageName", beverages[0]["name"]),
            ("firstSeenAtUtc", $"2026-11-07T08:06:{index:00}Z"), ("specialBusinessRole", "wacky-target-order"),
            ("hasServedFood", false), ("hasServedBeverage", false), ("hasEvaluated", false), ("readyToEvaluate", false), ("canAutomate", true))));
        var runtime = J.Obj(snapshot["recommendationState"]);
        runtime["availableRecipeIds"] = J.Array(recipes.Select(row => row["id"]));
        runtime["availableIngredientIds"] = J.Array(J.Objects(data["ingredients"]).Select(row => row["id"]));
        runtime["availableBeverageIds"] = J.Array(beverages.Select(row => row["id"]));
        runtime["ownedIngredientQty"] = Quantities(data["ingredients"]); runtime["ownedBeverageQty"] = Quantities(data["beverages"]);
        runtime["popularityTagsAvailable"] = true;
        foreach (var field in new[] { "popularFoodTags", "popularHateFoodTags", "popularBeverageTags", "popularHateBeverageTags" }) runtime[field] = new JsonArray();
        runtime["placedCookerControllerCount"] = 8; runtime["placedCookerTypeIds"] = new JsonArray(1, 2, 3, 4, 5);
        runtime["placedCookers"] = J.Array(Enumerable.Range(0, 8).Select(index =>
        {
            var type = Math.Min(index, 4);
            return J.Object(("controllerIndex", index), ("controllerIdentity", "0x" + (32 + index).ToString("x")),
                ("gridPosition", J.Object(("x", index), ("y", 0), ("z", 0))), ("name", CookerNames[type]),
                ("typeIds", new JsonArray(type + 1)), ("typeNames", new JsonArray(CookerNames[type])),
                ("automationAvailable", true), ("couldOpen", true), ("challengeLocked", false));
        }));
        return snapshot;
    }

    private static JsonObject Quantities(JsonNode? rows)
    {
        var quantities = new JsonObject(); foreach (var row in J.Objects(rows)) quantities[J.Key(J.Num(row["id"]))] = 100;
        return quantities;
    }

    /// <summary>八种画像分别有独立的第三项料理喜好，保证不是用八份相同需求伪装满桌情况。</summary>
    private static JsonObject SyntheticCatalog()
    {
        var data = LeaseExpiryTests.Catalog(); data["source"] = "runtime";
        data["recipes"] = J.Array(Enumerable.Range(0, 8).Select(index => J.Object(("id", 101 + index), ("recipeId", 201 + index),
            ("name", "积单测试料理" + index), ("ingredients", new JsonArray("豆腐")), ("ingredientIds", new JsonArray(1)),
            ("positiveTags", new JsonArray("素", "鲜", "测试偏好" + index)), ("negativeTags", new JsonArray()),
            ("cooker", CookerNames[Math.Min(index, 4)]), ("level", 1), ("price", 20))));
        J.Objects(data["beverages"]).Single()["tags"] = new JsonArray("水果", "直饮");
        data["normalCustomers"] = J.Array(Enumerable.Range(0, 8).Select(index => J.Object(("id", 10 + index),
            ("name", "积单测试普客" + index), ("positiveTags", new JsonArray("素", "鲜", "测试偏好" + index)),
            ("beverageTags", new JsonArray("水果", "直饮")), ("places", new JsonArray("妖怪兽道")))));
        return data;
    }
}

namespace MystiaStewardCompanion.LocalApi
{
    internal sealed partial class LocalApiServer
    {
        /// <summary>
        /// 仅测试宿主预置历史负载；与生产经营共用同一有界缓存且只调用真实公开推荐入口。
        /// 预算从一万起连续变化，使三十二份最终投影语义确实不同，不能直接注入缓存内部条目。
        /// </summary>
        internal int SeedRareProjectionsForWackyTest(JsonObject data, JsonObject runtime, JsonObject preferences)
        {
            var customer = J.Objects(data["rareCustomers"]).First(row => J.Strings(row["positiveTags"]).Length > 0
                && J.Strings(row["beverageTags"]).Length > 0);
            var orders = J.Array(Enumerable.Range(0, 32).Select(index => J.Object(("traceId", "R-" + index),
                ("orderLifecycleSequence", index + 1), ("deskCode", index), ("guestId", customer["id"]),
                ("guestName", customer["name"]), ("foodTag", J.Strings(customer["positiveTags"])[0]),
                ("beverageTag", J.Strings(customer["beverageTags"])[0]), ("fund", 10000 + index))));
            // 预置负载必须进入实际子进程的同一个缓存，否则无法发现隔离后重新出现的容量饥饿。
            // 此时后台循环尚未启动，也没有原生动作许可，仅计算三十二份不同订单的完整展示。
            var snapshot = J.Object(("nightBusiness", J.Object(("orders", orders))),
                ("normalBusiness", J.Object(("orders", new JsonArray()))), ("recommendationState", runtime));
            var completed = BusinessWorker.EvaluateOrdersAsync(new(data.ToJsonString(), preferences.ToJsonString(), "{}", "{}"),
                snapshot.ToJsonString(), "[]", 1).GetAwaiter().GetResult();
            ObserveWorkerDiagnostics(completed);
            return J.Arr(JsonNode.Parse(completed.SummaryJson.Span)?["recommendations"]).Count;
        }
    }
}
