using System.Collections;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Text.Json;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

var checks = 0;
void Check(bool value, string reason) { checks++; if (!value) throw new InvalidOperationException(reason); }
string Json(object value) => JsonSerializer.Serialize(value, value.GetType());
void Coverage(Type type, string names)
{
    var expected = names.Split(' ', StringSplitOptions.RemoveEmptyEntries).OrderBy(value => value);
    Check(type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Select(value => value.Name).OrderBy(value => value).SequenceEqual(expected),
        type.Name + "字段目录改变：必须同时补齐复制、填充和隔离验证。");
    Check(type.GetFields(BindingFlags.Instance | BindingFlags.Public).Length == 0, type.Name + "新增公开字段未进入复制契约。");
}
Coverage(typeof(RecommendationState), "NightCookingRules StoredDarkCuisineCount AvailableRecipeIds AvailableBeverageIds BeverageUnlockReadReady UnlockedBeverageIds AvailableIngredientIds OwnedIngredientQty OwnedBeverageQty PlacedCookerTypeIds PlacedCookers PlacedCookerSnapshotComplete PlacedCookerControllerCount PlacedCookerEmptyControllerCount PlacedCookerLockedControllerCount PlacedCookerReadFailureCount PlacedCookerStatus PopularFoodTag PopularHateFoodTag PopularityTagsAvailable PopularFoodTags PopularHateFoodTags PopularBeverageTags PopularHateBeverageTags FamousShopEnabled");
Coverage(typeof(PlacedCookerInfo), "ControllerIndex GridPosition ControllerIdentity TypeIds TypeNames Name CookerId NativeEffect DisplayName Effect MetadataStatus ChallengeLocked CouldOpen AutomationAvailable AutomationAvailability UnavailableReason AutomationAvailabilityDiagnostic Source");
Coverage(typeof(CookerGridPosition), "X Y Z");

// 每个字段赋非默认值，避免“没复制且恰好默认值相同”的假阳性。反射仅在测试夹具使用。
object Populated(Type type)
{
    var result = Activator.CreateInstance(type)!; var serial = 100;
    foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        serial++; var valueType = property.PropertyType;
        if (valueType == typeof(string)) property.SetValue(result, property.Name + "-中文");
        else if (valueType == typeof(int) || valueType == typeof(int?)) property.SetValue(result, serial);
        else if (valueType == typeof(bool)) property.SetValue(result, true);
        else if (valueType == typeof(HashSet<int>)) ((HashSet<int>)property.GetValue(result)!).UnionWith(new[] { serial, serial + 100 });
        else if (valueType == typeof(Dictionary<int, int>)) ((Dictionary<int, int>)property.GetValue(result)!).Add(serial, serial + 1);
        else if (valueType == typeof(IReadOnlyList<string>)) property.SetValue(result, new List<string> { property.Name, "鲜" });
        else if (valueType == typeof(List<int>)) ((List<int>)property.GetValue(result)!).AddRange(new[] { serial, serial + 1 });
        else if (valueType == typeof(List<string>)) ((List<string>)property.GetValue(result)!).AddRange(new[] { property.Name, "值" });
        else if (valueType == typeof(List<PlacedCookerInfo>)) ((List<PlacedCookerInfo>)property.GetValue(result)!).Add((PlacedCookerInfo)Populated(typeof(PlacedCookerInfo)));
        else if (valueType == typeof(CookerGridPosition)) property.SetValue(result, Populated(valueType));
        else if (valueType == typeof(NativeCookerEffect)) property.SetValue(result, new NativeCookerEffect("SuspiciousSeries", 1.1f, .3f));
        else if (valueType == typeof(NightCookingRules)) property.SetValue(result,
            new NightCookingRules("ready", new[] { 141, 24 }, new[] { 2 }, new[] { 3 }, new[] { 4 },
                new[] { 5 }, new[] { -1, 6 }, true, 2, true, 3));
        else throw new InvalidOperationException("未覆盖的字段类型：" + property);
    }
    return result;
}

void Separate(object left, object right)
{
    if (left is string or NightCookingRules or NativeCookerEffect || left.GetType().IsValueType) return;
    Check(!ReferenceEquals(left, right), "可变引用共享：" + left.GetType().Name);
    if (left is IEnumerable leftValues && right is IEnumerable rightValues)
    {
        var a = leftValues.Cast<object>().ToArray(); var b = rightValues.Cast<object>().ToArray();
        Check(a.Length == b.Length, "深复制集合长度不同");
        for (var index = 0; index < a.Length; index++) Separate(a[index], b[index]);
        return;
    }
    foreach (var property in left.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        var a = property.GetValue(left); var b = property.GetValue(right);
        if (a != null && b != null) Separate(a, b);
    }
}

void MutateCollections(object value)
{
    foreach (var property in value.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public))
    {
        var current = property.GetValue(value);
        if (current is HashSet<int> ids) { ids.Clear(); ids.Add(919); }
        else if (current is IDictionary map) { map.Clear(); map.Add(919, 818); }
        else if (current is IList list)
        {
            foreach (var item in list.Cast<object>().ToArray()) if (item is PlacedCookerInfo) MutateCollections(item);
            if (list.IsReadOnly)
            {
                var rejected = false;
                try { list[0] = "不应写入"; } catch (NotSupportedException) { rejected = true; }
                Check(rejected, "只读流行列表被外部修改");
            }
            else list.Clear();
        }
        else if (current is CookerGridPosition grid)
            typeof(CookerGridPosition).GetProperty(nameof(CookerGridPosition.X))!.SetValue(grid, -919);
    }
}
var source = (RecommendationState)Populated(typeof(RecommendationState));
var cloned = RuntimeRecommendationStateFacts.Clone(source);
Check(Json(source) == Json(cloned), "所有已填字段完整JSON不同");
Separate(source, cloned);
var original = Json(source); MutateCollections(cloned);
Check(Json(source) == original, "修改返回集合/嵌套格位污染原始基线");
source = (RecommendationState)Populated(typeof(RecommendationState)); cloned = RuntimeRecommendationStateFacts.Clone(source);
var frozen = Json(cloned); MutateCollections(source);
Check(Json(cloned) == frozen, "修改原始集合/嵌套格位污染已复制事实");
var defaults = new RecommendationState();
Check(Json(defaults) == Json(RuntimeRecommendationStateFacts.Clone(defaults)), "空集合、未知null和false语义未保留");

// 与已有完整读取+FromSave的零库存/无限哨兵语义比较，同时逐属性保证只修改库存四集合。
for (var scenario = 0; scenario < 64; scenario++)
{
    var ingredients = Enumerable.Range(0, 61).ToDictionary(id => id, id => (id + scenario) % 5 - 1);
    var beverages = Enumerable.Range(0, 46).ToDictionary(id => id, id => (id + scenario * 3) % 5 - 1);
    var target = (RecommendationState)Populated(typeof(RecommendationState));
    var before = RuntimeRecommendationStateFacts.Clone(target);
    var facts = new RuntimeInventoryFacts(1, scenario, false, new ReadOnlyDictionary<int, int>(ingredients), new ReadOnlyDictionary<int, int>(beverages), 107);
    RuntimeRecommendationStateFacts.ApplyInventory(target, facts);
    var reference = RecommendationState.FromSave(DataRepository.Empty(), new ParsedSaveData
    {
        Ingredients = RuntimeStorageStateProjection.ReadIngredientQuantities(ingredients.Keys, id => ingredients[id]),
        Beverages = RuntimeStorageStateProjection.ReadBeverageQuantities(beverages.Keys, id => beverages[id]),
    });
    foreach (var property in typeof(RecommendationState).GetProperties())
    {
        var inventory = property.Name is "OwnedIngredientQty" or "OwnedBeverageQty" or "AvailableIngredientIds" or "AvailableBeverageIds";
        Check(Json(property.GetValue(target)!) == Json(property.GetValue(inventory ? reference : before)!), "域更新影响或漏更新字段：" + property.Name);
    }
    var targetSnapshot = Json(target); ingredients.Clear(); beverages.Clear();
    Check(Json(target) == targetSnapshot, "库存源字典后续写入污染目标");
}
var alias = (RecommendationState)Populated(typeof(RecommendationState));
var aliasFacts = new RuntimeInventoryFacts(1, 1, false, new ReadOnlyDictionary<int, int>(alias.OwnedIngredientQty), new ReadOnlyDictionary<int, int>(alias.OwnedBeverageQty), 0);
var oldIngredient = Json(alias.OwnedIngredientQty); var oldBeverage = Json(alias.OwnedBeverageQty);
RuntimeRecommendationStateFacts.ApplyInventory(alias, aliasFacts);
Check(Json(alias.OwnedIngredientQty) == oldIngredient && Json(alias.OwnedBeverageQty) == oldBeverage, "输入只读包装引用旧字典时Clear丢失数据");
foreach (var invalid in new[] { new Dictionary<int, int> { [0] = -2 }, new Dictionary<int, int> { [-1] = 1 } })
{
    var target = (RecommendationState)Populated(typeof(RecommendationState)); var before = Json(target); var rejected = false;
    try { RuntimeRecommendationStateFacts.ApplyInventory(target, new(1, 1, false, new Dictionary<int, int> { [1] = 4 }, invalid, 0)); }
    catch (InvalidOperationException) { rejected = true; }
    Check(rejected && Json(target) == before, "第二域无效时留下第一域部分更新");
}
// 签名只编码规则语义。输入顺序、重复项或源集合后续被修改均不能影响已交给 Worker 的事实。
var mutable = new List<int> { 141, 24, 24 };
var observed = new NightCookingRules("ready", mutable, extraCookTagIds: new[] { -1, 1 });
mutable.Clear();
Check(observed.ActiveTimedBuffIds.SequenceEqual(new[] { 24, 141 }), "规则快照与源共享集合");
Check(observed.Signature == new NightCookingRules("ready", new[] { 24, 141 }, extraCookTagIds: new[] { 1, -1 }).Signature,
    "等价规则因顺序或重复项而变化");
Check(observed.Signature != new NightCookingRules("ready", new[] { 24, 141 }, extraCookTagIds: new[] { 1 }).Signature,
    "签名吞掉了有符号的成品标签");
Check(NightCookingRules.Inactive.Signature != NightCookingRules.Unavailable.Signature, "读失败被混同为停业");
NightRuleReaderFixtures.Verify(Check);
var propertyCounts = new[] { typeof(RecommendationState), typeof(PlacedCookerInfo), typeof(CookerGridPosition) }
    .Select(type => type.GetProperties(BindingFlags.Instance | BindingFlags.Public).Length);
Console.WriteLine($"Runtime recommendation state facts: PASS ({checks} assertions; properties={string.Join("+", propertyCounts)}; inventoryScenarios=64; bidirectionalIsolation=true; no native execution)");
