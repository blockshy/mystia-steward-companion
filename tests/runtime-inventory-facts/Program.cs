using MystiaStewardCompanion.Save;
using System.Text.Json;

// 原全读投影作为独立对照：覆盖增量事件、真实数量、漏事件校准、经营换代和读取中重入。
var checks = 0;
void Check(bool ok, string reason) { checks++; if (!ok) throw new Exception(reason); }
void Reject(Action action, string reason) { var failed = false; try { action(); } catch (InvalidOperationException) { failed = true; } Check(failed, reason); }
var mirror = new RuntimeInventoryFactMirror();
// 默认夹具可独立运行；交付回归显式传入完整游戏目录，覆盖DLC中不连续编号。
using var catalog = args.Length == 0 ? null : JsonDocument.Parse(File.ReadAllText(args[0]));
var ingredients = catalog == null ? Enumerable.Range(0, 61).ToArray()
    : catalog.RootElement.GetProperty("ingredients").EnumerateArray().Select(row => row.GetProperty("id").GetInt32()).ToArray();
var beverages = catalog == null ? Enumerable.Range(0, 46).ToArray()
    : catalog.RootElement.GetProperty("beverages").EnumerateArray().Select(row => row.GetProperty("id").GetInt32()).ToArray();
Check(ingredients.Length == 61 && beverages.Length == 46 && ingredients.Distinct().Count() == 61
    && beverages.Distinct().Count() == 46, "本次完整库存目录数量或唯一性不符");
var stockI = ingredients.ToDictionary(id => id, id => id % 4 == 0 ? -1 : id);
var stockB = beverages.ToDictionary(id => id, id => id % 3 == 0 ? 0 : id);
long revision = 1;
RuntimeInventoryReadPlan Plan(int[]? ids = null, int[]? drinks = null, long generation = 1, bool hooks = true, bool full = false)
    => new(generation, revision, hooks, false, full, ids ?? Array.Empty<int>(), drinks ?? Array.Empty<int>());
RuntimeInventoryFacts Read(RuntimeInventoryReadPlan p, bool full = false) => mirror.Read(p, ingredients, beverages,
    id => stockI[id], id => stockB[id], () => p.Revision == revision, full);
void Equal(RuntimeInventoryFacts value)
{
    var expectedI = RuntimeStorageStateProjection.ReadIngredientQuantities(ingredients, id => stockI[id]);
    var expectedB = RuntimeStorageStateProjection.ReadBeverageQuantities(beverages, id => stockB[id]);
    Check(value.Ingredients.OrderBy(x => x.Key).SequenceEqual(expectedI.OrderBy(x => x.Key)), "食材完整字段不一致");
    Check(value.Beverages.OrderBy(x => x.Key).SequenceEqual(expectedB.OrderBy(x => x.Key)), "酒水完整字段不一致");
}
var original = Read(Plan()); Equal(original); Check(original.FullRead && original.NativeReads == 107, "首次必须全读");
var random = new Random(783);
for (var step = 0; step < 240; step++)
{
    var i = ingredients[random.Next(ingredients.Length)]; var b = beverages[random.Next(beverages.Length)]; revision++;
    stockI[i] = step % 7 == 0 ? -1 : step % 11; stockB[b] = step % 5;
    var next = Read(Plan(new[] { i, i }, new[] { b, b })); Equal(next);
    Check(!next.FullRead && next.NativeReads == 2, "重复事件必须合并为每物品一次真实读取");
}
Check(original.Ingredients[1] == 1 && original.Beverages[1] == 1, "旧快照被后续变更污染");
var quiet = Read(Plan()); Equal(quiet); Check(quiet.NativeReads == 0, "无变更不能重复原生读取");
// 通知不等于实际扣减：无限材料与重复通知都必须读取实际值，而不是按事件次数减一。
stockI[0] = -1; revision++; var infinite = Read(Plan(new[] { 0, 0 })); Equal(infinite);
Check(infinite.Ingredients[0] == -1 && infinite.NativeReads == 1, "无限材料哨兵损坏");
stockI[1] = 877; revision++; var calibrated = Read(Plan(), true); Equal(calibrated);
Check(calibrated.NativeReads == 107, "漏事件后的完整校准未读取全部目录");
Check(Read(Plan(hooks: false)).FullRead, "钩子不完整不得使用增量缓存");
Check(Read(Plan(generation: 2)).FullRead, "跨经营缓存未撤销");
Check(Read(Plan(full: true)).FullRead, "全域失效必须完整核对");
Check(Read(Plan(new[] { 9000 })).FullRead, "目录外事件必须重新核对");
Reject(() => mirror.Read(Plan(), ingredients, beverages, _ => throw new InvalidOperationException("read failed"), id => stockB[id], () => true, true), "读取异常未拒绝");
Check(Read(Plan()).FullRead, "读取失败之后不能续用部分镜像");
var token = Plan(new[] { 1 });
Reject(() => mirror.Read(token, ingredients, beverages, id => { revision++; return stockI[id]; }, id => stockB[id], () => revision == token.Revision), "重入换代未拒绝");
Check(Read(Plan()).FullRead, "重入之后不能续用旧基线");
Reject(() => mirror.Read(Plan() with { InFlight = true }, ingredients, beverages, id => stockI[id], id => stockB[id], () => true), "事务进行中不应采集");
Reject(() => mirror.Read(Plan(), new[] { -1 }, beverages, _ => 1, _ => 1, () => true), "负目录编号未拒绝");
Reject(() => mirror.Read(Plan(), Enumerable.Range(0, 4097), beverages, _ => 1, _ => 1, () => true), "超额目录未拒绝");
Reject(() => mirror.Read(Plan(), ingredients, beverages, _ => -2, _ => 1, () => true), "无效数量未拒绝");
var changedCatalog = mirror.Read(Plan(), ingredients.Take(2), beverages, id => stockI[id], id => stockB[id], () => true);
Check(changedCatalog.FullRead && changedCatalog.NativeReads == 48, "目录变化未重建镜像");
Check(!changedCatalog.Ingredients.ContainsKey(10), "旧目录物品泄漏");
// 容量约束统计唯一编号；恰好装满之后的重复通知仍应合并，不能误判为溢出。
var maximum = Enumerable.Range(0, 4096).ToArray();
mirror.Read(Plan(), maximum, Array.Empty<int>(), _ => 1, _ => 1, () => true);
var duplicateAtCapacity = mirror.Read(Plan(maximum.Concat(new[] { 4095 }).ToArray()), maximum,
    Array.Empty<int>(), _ => 1, _ => 1, () => true);
Check(!duplicateAtCapacity.FullRead && duplicateAtCapacity.NativeReads == 4096, "满容量后的重复通知不应误拒绝");
Console.WriteLine($"PASS inventory facts: {checks} assertions; 240 full-output comparisons, 107→2/0 native reads; catalog={(catalog == null ? "synthetic" : Path.GetFullPath(args[0]))}; no native game execution.");
