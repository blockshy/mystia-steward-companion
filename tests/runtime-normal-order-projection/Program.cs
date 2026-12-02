using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

// 随机差分使用固定种子，比较完整 DTO；NaN 单独保留，验证 Distinct 与 Equals 的兼容性。
var options = new JsonSerializerOptions { NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals };
var random = new Random(20261107);
var checks = 0;
void Check(bool condition, string message)
{
    checks++;
    if (!condition) throw new InvalidOperationException(message);
}
string Json(object value) => JsonSerializer.Serialize(value, options);
NormalBusinessOrder Row(int sequence) => new()
{
    TraceId = sequence % 3 == 0 ? "" : "N-" + sequence,
    OrderKey = sequence % 5 == 0 ? "" : "ptr:" + sequence % 4,
    OrderLifecycleSequence = sequence % 4 - 1,
    DeskCode = sequence % 4,
    GuestId = sequence % 2 == 0 ? sequence % 9 : null,
    RuntimeGuestId = sequence % 3 == 0 ? 1000 + sequence : null,
    GuestImageKind = new[] { "", "normal-group", "rare-guest", "unknown" }[sequence % 4],
    GuestImageId = sequence % 3 == 0 ? null : sequence % 4 - 1,
    GuestName = new[] { "普客", "普通客", " Normal guest ", "NORMALGUEST", " 姑获鸟 ", "", "铃瑚" }[sequence % 7],
    SpecialBusinessRole = sequence % 3 == 0 ? "attendant" : sequence % 3 == 1 ? "" : "boss",
    SpecialBusinessRoleLabel = "角色" + sequence,
    FoodPreferenceTags = new() { "鲜", sequence % 2 == 0 ? "鲜" : "肉", "", "甜" },
    BeveragePreferenceTags = new() { "低酒精", sequence % 2 == 0 ? "低酒精" : "无酒精" },
    Fund = sequence % 2 == 0 ? null : sequence,
    BaseFundCarry = sequence % 3 == 0 ? null : sequence,
    MaxFundCarry = sequence % 4 == 0 ? null : sequence,
    ExtraFundByBuff = sequence % 5 == 0 ? null : sequence,
    WillPayMoney = sequence % 3 == 0 ? null : sequence % 3 == 1,
    RemainingOrderCount = sequence % 3 == 0 ? sequence : null,
    FreeOrderCount = sequence % 4 == 0 ? sequence % 3 : null,
    HasReorderOverride = sequence % 5 == 0 ? sequence % 2 == 0 : null,
    NextQueuedFreeOrder = sequence % 3 == 0 ? sequence % 2 == 1 : null,
    ServedFoodHasReorderPoison = sequence % 5 == 0 ? sequence % 2 == 1 : null,
    ServedBeverageId = sequence % 3 == 0 ? sequence % 30 : null,
    FoodId = sequence % 3,
    FoodName = "料理" + sequence,
    BeverageId = sequence % 2,
    BeverageName = "酒水" + sequence,
    HasServedFood = sequence % 2 == 0,
    HasServedBeverage = sequence % 3 == 0,
    ReadyToEvaluate = sequence % 4 == 0,
    HasEvaluated = sequence % 5 == 0,
    PatienceRemainingRatio = new double?[] { null, 0, .5, 1, double.NaN }[sequence % 5],
    ControllerAvailable = sequence % 2 == 0,
    CanAutomate = sequence % 3 == 0,
    ActionBlockReason = sequence % 3 == 0 ? "" : "拒绝" + sequence,
    FirstSeenAtUtc = sequence % 2 == 0 ? DateTime.UnixEpoch.AddSeconds(sequence) : null,
    Source = new[] { "HUD", "Capture", " ", "Other" }[sequence % 4],
};

// 独立进程测量模式只计纯归并，不将构造/JSON 序列化成本混入；不代表 Unity/IL2CPP 冷启动。
if (args.Length == 1 && args[0] is "--measure-old" or "--measure-new")
{
    var rows = Enumerable.Range(0, 8).Select(Row).ToArray();
    var old = args[0] == "--measure-old";
    var before = GC.GetAllocatedBytesForCurrentThread();
    var watch = Stopwatch.StartNew();
    var cold = old ? LegacyNormalOrderProjection.MergeOrderGroup(rows) : RuntimeNormalOrderProjection.Merge(rows);
    var coldMs = watch.Elapsed.TotalMilliseconds;
    var coldBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    for (var i = 0; i < 100; i++) _ = old ? LegacyNormalOrderProjection.MergeOrderGroup(rows) : RuntimeNormalOrderProjection.Merge(rows);
    before = GC.GetAllocatedBytesForCurrentThread(); watch.Restart();
    for (var i = 0; i < 10000; i++) _ = old ? LegacyNormalOrderProjection.MergeOrderGroup(rows) : RuntimeNormalOrderProjection.Merge(rows);
    var warmMs = watch.Elapsed.TotalMilliseconds;
    var warmBytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine(Json(new { implementation = old ? "old" : "new", coldMs, coldBytes, warmMs, warmBytes, iterations = 10000, output = cold }));
    return;
}

for (var scenario = 0; scenario < 6000; scenario++)
{
    var rows = Enumerable.Range(0, random.Next(1, 13)).Select(_ => Row(random.Next(0, 200))).ToArray();
    var before = Json(rows);
    var expected = LegacyNormalOrderProjection.MergeOrderGroup(rows);
    var actual = RuntimeNormalOrderProjection.Merge(rows);
    Check(Json(actual) == Json(expected), $"完整归并差分失败：{scenario}");
    Check(Json(rows) == before, "归并修改了输入");
    actual.FoodPreferenceTags.Add("仅修改输出");
    actual.BeveragePreferenceTags.Clear();
    Check(Json(rows) == before, "输出标签与输入共享可变集合");
}

// 小列表切换到哈希集合前后都应使用序数相等性，首次出现顺序、空标签和输出所有权必须一致。
foreach (var count in new[] { 0, 1, 7, 8, 9, 32 })
{
    var tags = Enumerable.Range(0, count).Select(i => "标签" + i).ToList();
    tags.AddRange(new[] { "", "Ab", "ab", "Ab" });
    tags.AddRange(tags.ToArray());
    var row = new NormalBusinessOrder { FoodPreferenceTags = tags, BeveragePreferenceTags = tags };
    var expected = LegacyNormalOrderProjection.MergeOrderGroup(new[] { row });
    var single = new RuntimeNormalOrderProjection().Project(new[] { row }, 1, DateTime.UnixEpoch)[0];
    Check(single.FoodPreferenceTags.SequenceEqual(expected.FoodPreferenceTags)
        && single.BeveragePreferenceTags.SequenceEqual(expected.BeveragePreferenceTags), "单来源标签阈值丢失顺序或大小写差异");
    single.FoodPreferenceTags.Clear();
    Check(row.FoodPreferenceTags.Count != 0 && single.BeveragePreferenceTags.Count != 0,
        "单来源的两个输出偏好列表互相共享或污染了输入。");
}

var projection = new RuntimeNormalOrderProjection();
var first = new NormalBusinessOrder { OrderKey = "ptr:1", OrderLifecycleSequence = 1, DeskCode = 2, GuestName = "姑获鸟" };
var nextLife = new NormalBusinessOrder { OrderKey = "ptr:1", OrderLifecycleSequence = 2, DeskCode = 2 };
var now = DateTime.UnixEpoch;
var projected = projection.Project(new[] { first, first, nextLife }, 1, now);
Check(projected.Count == 2 && projected[0].OrderLifecycleSequence == 1 && projected[1].OrderLifecycleSequence == 2,
    "同指针不同生命周期不得合并，组间保留首次出现顺序");
Check(projected.All(x => x.FirstSeenAtUtc == now), "同批首次观察时间不一致");
Check(projection.Project(new[] { first }, 1, now.AddSeconds(1))[0].FirstSeenAtUtc == now, "连续观察重置首次时间");
Check(projection.Project(new[] { nextLife }, 1, now.AddSeconds(2))[0].FirstSeenAtUtc == now.AddSeconds(2), "离场键未淘汰");
Check(projection.Project(new[] { nextLife }, 2, now.AddSeconds(3))[0].FirstSeenAtUtc == now.AddSeconds(3), "经营换代继承旧时间");
Check(projection.Project(Array.Empty<NormalBusinessOrder>(), 2, now.AddSeconds(4)).Count == 0, "空场没有清理");
Check(projection.Project(new[] { nextLife }, 2, now.AddSeconds(5))[0].FirstSeenAtUtc == now.AddSeconds(5), "空场后重现继承旧时间");
var isolated = new RuntimeNormalOrderProjection();
Check(isolated.Project(new[] { nextLife }, 2, now)[0].FirstSeenAtUtc == now, "独立实例共享首次观察表");
Console.WriteLine($"PASS: {checks} normal-order projection assertions; 6000 full-output differential cases, ownership, lifecycle and business generations.");
