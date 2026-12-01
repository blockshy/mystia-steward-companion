using System.Text.Json;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

// 此专项完整链接生产LoadState/LoadChangedState，并通过精确反射调用可计数原生替身。
// 对同一目录/数量逐字段比较完整读取和窄读取；不把替身次数宣称为真实游戏耗时。
var checks=0;
void Check(bool value,string reason){checks++;if(!value)throw new InvalidOperationException(reason);}
void Reject(Action action,string reason){try{action();}catch(InvalidOperationException){checks++;return;}throw new InvalidOperationException(reason);}
var catalog=args.Length==0?new RuntimeDataCatalog{IsComplete=true,
    Recipes=new(){new(){Id=10,RecipeId=20,Name="测试料理"}},Ingredients=new(){new(){Id=0,Name="测试食材"}},
    Beverages=new(){new(){Id=0,Name="测试酒"}},FoodTagIdMap=new(){{"1","清淡"}},BeverageTagIdMap=new(){{"1","甘"}}}
    :JsonSerializer.Deserialize<RuntimeDataCatalog>(File.ReadAllText(args[0]),new JsonSerializerOptions{PropertyNameCaseInsensitive=true})!;
if(args.Length>0)Check(catalog.Recipes.Count==163&&catalog.Ingredients.Count==61&&catalog.Beverages.Count==46,"目录不完整");
var repository=DataRepository.FromRuntime(catalog);
var ingredientIds=catalog.Ingredients.Select(x=>x.Id).ToArray();var beverageIds=catalog.Beverages.Select(x=>x.Id).ToArray();
foreach(var id in ingredientIds)NativeBoundaries.Ingredients[id]=5;
foreach(var id in beverageIds)NativeBoundaries.Beverages[id]=6;
var provider=new RuntimeReflectionRecommendationStateProvider(repository,includePlacedCookers:true,includeDaySceneState:true);
var mirror=new RuntimeInventoryFactMirror();long revision=1;
RuntimeInventoryReadPlan Plan(int[]? ingredients=null,int[]? beverages=null)=>new(1,revision,true,false,false,
    ingredients??Array.Empty<int>(),beverages??Array.Empty<int>());
RecommendationState Delta(RecommendationState baseline,RuntimeInventoryReadPlan plan,bool cookers=false,bool full=false)=>
    provider.LoadChangedState(baseline,mirror,plan,()=>revision==plan.Revision,full,cookers);
int Count(string name)=>NativeBoundaries.Calls.GetValueOrDefault(name);
void NoUnrelated()
{
    foreach(var key in new[]{"recipes","player","rules","album","day",
        "type:GameData.RunTime.Common.RunTimePlayerData","type:GameData.RunTime.DaySceneUtility.RunTimeDayScene"})
        Check(Count(key)==0,"窄入口调用了无关域："+key);
}
var baseline=provider.LoadState(mirror,Plan(),()=>true,true);
Check(Count("recipes")==catalog.Recipes.Select(x=>x.RecipeId).Distinct().Count(),"完整入口没有读取实际配方目录");
Check(Count("ingredients")==ingredientIds.Length&&Count("beverages")==beverageIds.Length,"完整库存读取数量不符");
var original=Canonical(baseline);

// 连续单项事件必须只读两件库存；包含零、无限数量和重复ID，不触碰其它原生域。
for(var i=0;i<240;i++)
{
    var ingredient=ingredientIds[i%ingredientIds.Length];var beverage=beverageIds[i%beverageIds.Length];
    NativeBoundaries.Ingredients[ingredient]=i%7==0?-1:i%4;NativeBoundaries.Beverages[beverage]=i%5;
    revision++;NativeBoundaries.Reset();
    var next=Delta(baseline,Plan(new[]{ingredient,ingredient},new[]{beverage,beverage}));
    NoUnrelated();Check(Count("ingredients")==1&&Count("beverages")==1,"库存增量重复或丢失精确读取");
    Check(Count("cookers")==0&&Count("missions")==0&&Count("dark")==0,"库存事件触发厨具/任务/保温箱扫描");
    Check(Canonical(baseline)==original,"窄读取污染了旧基线");
    var expected=provider.LoadState();Check(Canonical(next)==Canonical(expected),"窄库存结果与完整读取逐字段不一致");
}
NativeBoundaries.Reset();var quiet=Delta(baseline,Plan());NoUnrelated();
Check(Count("ingredients")==0&&Count("beverages")==0&&Count("cookers")==0,"无变化仍原生读取");
Check(provider.LastInventoryFacts is {NativeReads:0},"零读事实没有如实记录");
Check(!ReferenceEquals(quiet.PlacedCookers[0],baseline.PlacedCookers[0])
    &&!ReferenceEquals(quiet.PlacedCookers[0].GridPosition,baseline.PlacedCookers[0].GridPosition),"厨具深复制缺失");
quiet.PlacedCookers[0].TypeIds.Add(88);
Check(Canonical(baseline)==original,"消费方修改污染旧基线");

NativeBoundaries.CookerVersion=2;NativeBoundaries.DarkMission=true;NativeBoundaries.Reset();
var cooker=Delta(baseline,Plan(),cookers:true);NoUnrelated();
Check(Count("ingredients")==0&&Count("beverages")==0&&Count("cookers")==1&&Count("dark")==1,"仅锅次变化读取了无关库存或遗漏黑暗料理");
Check(Canonical(cooker)==Canonical(provider.LoadState()),"厨具窄读取与完整读取不一致");
NativeBoundaries.DarkMission=false;NativeBoundaries.Reset();
var noDark=Delta(cooker,Plan(),cookers:true);Check(noDark.StoredDarkCuisineCount==null&&Count("dark")==0,"结束任务后保留旧保温箱数量");
var dayProvider=new RuntimeReflectionRecommendationStateProvider(repository,includePlacedCookers:false);
NativeBoundaries.Reset();dayProvider.LoadChangedState(baseline,mirror,Plan(),()=>true,false,true);
Check(Count("cookers")==0&&Count("missions")==0,"禁用厨具的入口仍访问厨具原生边界");

// 未覆盖领域仍属于完整周期：窄读取保留先前事实，完整入口随后读取新规则。
NativeBoundaries.FoodTag="新的规则";NativeBoundaries.Reset();var held=Delta(baseline,Plan());NoUnrelated();
Check(held.PopularFoodTag==baseline.PopularFoodTag&&provider.LoadState().PopularFoodTag=="新的规则","窄入口伪造了规则新鲜度或完整入口无法恢复");
NativeBoundaries.FoodTag="清淡";

NativeBoundaries.ThrowIngredient=true;revision++;
Reject(()=>Delta(baseline,Plan(new[]{ingredientIds[0]})),"数量读取失败未拒绝");
Check(provider.LastInventoryFacts==null&&Canonical(baseline)==original,"数量失败仍可被确认或污染基线");
NativeBoundaries.ThrowIngredient=false;NativeBoundaries.Reset();Delta(baseline,Plan());
Check(Count("ingredients")==ingredientIds.Length&&Count("beverages")==beverageIds.Length,"失败后未强制重建库存基线");
NativeBoundaries.ThrowCooker=true;
Reject(()=>Delta(baseline,Plan(),cookers:true),"厨具失败未拒绝");Check(provider.LastInventoryFacts==null,"厨具失败仍暴露成功库存回执");
NativeBoundaries.ThrowCooker=false;
NativeBoundaries.DuringCooker=()=>revision++;
Reject(()=>Delta(baseline,Plan(),cookers:true),"厨具读取中票据变化未拒绝");Check(provider.LastInventoryFacts==null,"失效票据仍可确认");
NativeBoundaries.DuringCooker=null;NativeBoundaries.Reset();Delta(baseline,Plan());
Check(Count("ingredients")==ingredientIds.Length&&Count("beverages")==beverageIds.Length,"读中变化未撤销库存镜像");
NativeBoundaries.Reset();Delta(baseline,Plan(),full:true);NoUnrelated();
Check(Count("ingredients")==ingredientIds.Length&&Count("beverages")==beverageIds.Length&&Count("cookers")==0,"库存完整校准错误升级为全部域读取");
Check(provider.PerformanceMs.Keys.All(key=>key is "state.cloneFacts" or "storage.inventoryDelta"),"窄读取诊断混入未执行域");
Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,fullCatalog=args.Length>0,
    recipes=catalog.Recipes.Count,ingredients=ingredientIds.Length,beverages=beverageIds.Length,
    comparisons=240,boundary="complete production provider entrypoints; native boundaries mocked; no game/FPS claim"}));

// 对象字段按名称排序，HashSet编号数组按值排序；其余数组保持顺序，完整比较所有模型字段。
static string Canonical(RecommendationState value)
{
    using var document=JsonDocument.Parse(JsonSerializer.Serialize(value));
    return JsonSerializer.Serialize(Normalize(document.RootElement,""));
}
static object? Normalize(JsonElement value,string key)=>value.ValueKind switch
{
    JsonValueKind.Object=>value.EnumerateObject().OrderBy(p=>p.Name,StringComparer.Ordinal)
        .ToDictionary(p=>p.Name,p=>Normalize(p.Value,p.Name)),
    JsonValueKind.Array=>key is "AvailableRecipeIds" or "AvailableIngredientIds" or "AvailableBeverageIds" or "UnlockedBeverageIds" or "PlacedCookerTypeIds"
        ?value.EnumerateArray().Select(v=>v.GetInt32()).OrderBy(v=>v).Cast<object?>().ToArray()
        :value.EnumerateArray().Select(v=>Normalize(v,"")).ToArray(),
    JsonValueKind.String=>value.GetString(),JsonValueKind.Number=>value.GetDouble(),
    JsonValueKind.True=>true,JsonValueKind.False=>false,_=>null,
};
