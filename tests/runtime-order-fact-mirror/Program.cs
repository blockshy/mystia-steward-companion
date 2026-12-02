using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using MystiaStewardCompanion.Core;
using MystiaStewardCompanion.Save;

// 使用完整生产普客服务、完整生产纯值归并及稀客订单投影。原生getter为可计数/重入替身；
// 真实目录只是输入，结果必须逐字段一致，不能用只比较候选数掩盖字段或权限变化。
var checks=0;var normalCases=0;var rareCases=0;long nextPointer=100;
var json=new JsonSerializerOptions{PropertyNameCaseInsensitive=true};
RuntimeDataCatalog catalog;
string? catalogSha=null;
if(args.Length>0){var bytes=File.ReadAllBytes(args[0]);catalogSha=Convert.ToHexString(SHA256.HashData(bytes));catalog=JsonSerializer.Deserialize<RuntimeDataCatalog>(bytes,json)!;}
else catalog=new RuntimeDataCatalog{IsComplete=true,Recipes=new(){new(){Id=10,RecipeId=20,Name="测试料理"}},
    Ingredients=new(){new(){Id=1,Name="测试食材"}},Beverages=new(){new(){Id=30,Name="测试酒水"}},
    NormalCustomers=new(){new(){Id=40,Name="测试普客",PositiveTags=new(){"鲜"},BeverageTags=new(){"甘"}}},
    RareCustomers=new(){new(){Id=50,Name="测试稀客"}},FoodTagIdMap=new(){{"0","肉"}},BeverageTagIdMap=new(){{"-1","无酒精"}}};
var repository=DataRepository.FromRuntime(catalog);
if(args.Length>0){Check(catalog.Recipes.Count==163&&catalog.Ingredients.Count==61&&catalog.Beverages.Count==46,"完整目录覆盖数量");}

// 每次计时都在独立进程里开始，目录加载和构造输入放在计时区间外。
if (args.Length == 2 && args[1] is "--measure-current-single" or "--measure-baseline-single")
{
    var fixture = CreateNormal(catalog.Recipes[0].Id, catalog.Beverages[0].Id, catalog.NormalCustomers[0].Id, false, 1);
    NormalOrderRuntimeCapture.Orders = new() { fixture.Capture };
    SingleOrderTests.Measure(repository, args[1] == "--measure-current-single", catalogSha!);
    return;
}
checks += SingleOrderTests.Verify();
var callbackOwner = new NightScene.GuestManagementUtility.GuestGroupController();
Check(RuntimeGuestReorderFacts.HasOverride(callbackOwner) == false && RuntimeGuestReorderFacts.HasOverride(new object()) == null,
    "客组无续单覆盖与读取形状未知应可区分");
callbackOwner.ContinueOrderProbabilityCallback = (_, _) => throw new InvalidOperationException("续单观察禁止执行回调");
Check(RuntimeGuestReorderFacts.HasOverride(callbackOwner) == true, "只观察续单回调存在性，不试行任何结算");
var extraOrders = callbackOwner.ExtraOrderVariableSource!;
Check(RuntimeGuestReorderFacts.NextQueuedFreeOrder(callbackOwner) == false && extraOrders.Peeks == 0,
    "空队列应确认无排头免单且绝不调用 Peek");
extraOrders.Items.Enqueue(new(false));
extraOrders.Items.Enqueue(new(true));
Check(RuntimeGuestReorderFacts.NextQueuedFreeOrder(callbackOwner) == false && extraOrders.Count == 2,
    "排在普通单后面的奖励免单不应套到眼前这一笔");
extraOrders.Items.Dequeue(); // 只由测试驱动模拟游戏正式接受一单后的状态。
Check(RuntimeGuestReorderFacts.NextQueuedFreeOrder(callbackOwner) == true && extraOrders.Count == 1
    && RuntimeGuestReorderFacts.NextQueuedFreeOrder(callbackOwner) == true && extraOrders.Count == 1,
    "奖励排头强制续单，反复预览不得消耗该项");
callbackOwner.ExtraOrderVariableSource = null;
Check(RuntimeGuestReorderFacts.NextQueuedFreeOrder(callbackOwner) == null
    && RuntimeGuestReorderFacts.NextQueuedFreeOrder(new object()) == null, "缺失队列、所有者或形状时保留未知");
// 在当前稀客完整投影入口验证：空中也应停掉二次配送，但只有真正落桌后才能承诺菜酒评价。
var servedOrder = CreateRare(catalog.RareCustomers[0], int.Parse(catalog.FoodTagIdMap.Keys.First()),
    int.Parse(catalog.BeverageTagIdMap.Keys.First()), 98);
var servedProbe = new CurrentRareProjectionProbe(repository);
NightBusinessOrder SnapshotServed() => servedProbe.Read(new[] { servedOrder.Capture }, Array.Empty<NightBusinessGuest>()).Single();
var drink = new GameData.Core.Collections.Sellable(0, GameData.Core.Collections.Sellable.SellableType.Beverage, new[] { 1 });
var dish = new GameData.Core.Collections.Sellable(-1, GameData.Core.Collections.Sellable.SellableType.Food, new[] { 25, -30, 25 });
servedOrder.Order.Set("ServedBeverageInAir", drink).Set("ServedFoodInAir", dish);
var flying = SnapshotServed();
Check(flying.HasServedBeverage && flying.HasServedFood && flying.ServedBeverageId == null && flying.ServedFoodId == null,
    "飞行中不可推断已上桌的实际菜酒");
servedOrder.Order.Set("ServBeverage", drink).Set("ServFood", dish);
RuntimeCookerReflection.Manager = new() { Source = new(7) };
var landed = SnapshotServed();
Check(landed.ServedBeverageId == 0 && landed.ServedBeverageTagIds!.SequenceEqual(new[] { 1 })
    && landed.ServedFoodId == -1 && landed.ServedFoodTagIds!.SequenceEqual(new[] { -30, 25 }) && landed.ServedFoodCookerId == 7,
    "真实菜酒零号、特殊标签或原生来源锅在完整订单投影中丢失");
Check(flying.ServedFoodHasReorderPoison == null && landed.ServedFoodHasReorderPoison == false,
    "未落桌时未知，已落桌且原始附加字段为 null 时等价于空列表");
servedOrder.Order.Set("ServFood", dish with { Tags = new[] { 4000 }, RawAdditive = new() });
Check(SnapshotServed().ServedFoodHasReorderPoison == false, "逻辑 Tags 含 4000 而附加标签没有时不应阻断续单");
var poisoned = dish with { RawAdditive = new(5, 4000) };
servedOrder.Order.Set("ServFood", poisoned);
Check(SnapshotServed().ServedFoodHasReorderPoison == true, "真实附加毒性不能被虚 Tags 缺失掩盖");
servedOrder.Order.Set("ServFood", dish with { FailAdditiveRead = true });
Check(SnapshotServed().ServedFoodHasReorderPoison == null, "原始字段读取失败不能当作无毒");
var normalPoison = CreateNormal(catalog.Recipes[0].Id, catalog.Beverages[0].Id, catalog.NormalCustomers[0].Id, false, 99);
normalPoison.Order.Set("ServFood", poisoned).Set("ServBeverage", drink with { Id = 24 });
NormalOrderRuntimeCapture.Orders = new() { normalPoison.Capture };
NormalOrderRuntimeCapture.ChangeVersion++;
var actualNormal = ReadCurrent(repository, true).Orders.Single();
Check(actualNormal.ServedFoodHasReorderPoison == true && actualNormal.ServedBeverageId == 24,
    "普客必须用桌上菜的附加标签和实际解毒酒，而非原单");
RuntimeCookerReflection.Manager.Source = null;
Check(SnapshotServed().ServedFoodCookerId == -1, "原生 GetCooker 明确未登记没有与读失败区分");
RuntimeCookerReflection.Manager = null;
servedOrder.Order.Set("ServFood", dish with { Tags = null }).Set("ServBeverage", dish);
var unavailableServed = SnapshotServed();
Check(unavailableServed.ServedFoodId == -1 && unavailableServed.ServedFoodTagIds == null
    && unavailableServed.ServedFoodCookerId == null && unavailableServed.ServedBeverageId == null,
    "标签未知、来源不明或商品种类错误时不得猜测身份");
VerifyMirrorBoundaries();
foreach(var recipe in catalog.Recipes)
foreach(var beverage in catalog.Beverages)
{
    var index=normalCases++;
    var rare=index%3==0;
    var guestId=rare?catalog.RareCustomers[index%catalog.RareCustomers.Count].Id:catalog.NormalCustomers[index%catalog.NormalCustomers.Count].Id;
    var pair=CreateNormal(recipe.Id,beverage.Id,guestId,rare,index+1);
    NormalOrderRuntimeCapture.Orders=new(){pair.Capture};NormalOrderRuntimeCapture.ChangeVersion++;
    var current=ReadCurrent(repository,true);var baseline=ReadBaseline(repository);
    Equal(current,baseline,"normal cold");
    Equal(CurrentOrderPatienceProbe.Refresh(current), BaselineOrderPatienceProbe.Refresh(baseline), "normal published patience");
    pair.Order.Reads.Clear();
    Equal(ReadCurrent(repository),baseline,"normal hot");
    Check(pair.Order.Reads.GetValueOrDefault("RequestFood")==0&&pair.Order.Reads.GetValueOrDefault("RequestBeverage")==0,"稳定普客仍读取原生静态点单");
}
VerifyDynamicAndInvalidation();
VerifyNormalFreeOrder();
var foodTags=catalog.FoodTagIdMap.Keys.Select(int.Parse).ToArray();
var beverageTags=catalog.BeverageTagIdMap.Keys.Select(int.Parse).ToArray();
var rareCurrent=new CurrentRareProjectionProbe(repository);var rareBaseline=new BaselineRareProjectionProbe(repository);
foreach(var guest in catalog.RareCustomers)
foreach(var foodTag in foodTags)
{
    var index=rareCases++;var beverageTag=beverageTags[index%beverageTags.Length];
    var pair=CreateRare(guest,foodTag,beverageTag,index+10000);
    SpecialOrderRuntimeCapture.ChangeVersion++;
    var captures=new[]{pair.Capture};var guests=new[]{new NightBusinessGuest{DeskCode=1,GuestId=guest.Id,GuestName=guest.Name,Fund=123,BaseFundCarry=90,MaxFundCarry=150,ExtraFundByBuff=5,WillPayMoney=true}};
    var expected=rareBaseline.Read(captures,guests,true);
    Equal(rareCurrent.Read(captures,guests,true),expected,"rare cold");
    Equal(rareCurrent.Read(captures,guests),expected,"rare hot");
    SpecialOrderRuntimeCapture.Orders.Clear();
    SpecialOrderRuntimeCapture.Orders.Add(pair.Capture);
    var rareContext = new NightBusinessContext { OrdersReadComplete = true, Orders = expected };
    Equal(CurrentOrderPatienceProbe.Refresh(rareContext), BaselineOrderPatienceProbe.Refresh(rareContext), "rare published patience");
    pair.Controller.Set("Classification",new SpecialBusinessOrderClassification(false,"phase-changed","阶段已变","等待新阶段",guest.Id));
    pair.Order.Set("ServBeverage",new object()).Set("Patience",.12d);pair.Controller.Set("RemainOrderCount",2);
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare dynamic phase and delivery");
}
VerifyRareInvalidation();
Check(catalog.Ingredients.All(i=>repository.Ingredients.Any(row=>row.Id==i.Id&&row.Name==i.Name&&row.Tags.SequenceEqual(i.Tags))),"完整食材目录输入被镜像改写");
Console.WriteLine(JsonSerializer.Serialize(new{passed=true,checks,normalCases,rareCases,fullCatalog=args.Length>0,catalogSha,
    frozenBaseline=TestEvidence.HasFrozenBaseline,boundary="production normal service and projection; full rare order projection; native boundaries mocked, no Unity execution or FPS claim"}));

void Check(bool value,string message){checks++;if(!value)throw new InvalidOperationException(message);}
void Equal<T>(T current,T baseline,string label){checks++;if(JsonSerializer.Serialize(current)!=JsonSerializer.Serialize(baseline))throw new InvalidOperationException(label+" output mismatch\n"+JsonSerializer.Serialize(current)+"\n"+JsonSerializer.Serialize(baseline));}
FakeNode Node(string kind="")=>new(){Pointer=(nint)(++nextPointer),Kind=kind};
(FakeNode Order,FakeNode Controller,CapturedRuntimeNormalOrder Capture) CreateNormal(int food,int beverage,int guestId,bool rare,long lifecycle)
{
    var guest=Node(rare?RuntimeGuestImageIdentityReader.RareType:RuntimeGuestImageIdentityReader.NormalType).Set("Id",guestId).Set("Name","原生名字");
    var order=Node("normal-order").Set("RequestFood",Node().Set("Id",food)).Set("RequestBeverage",Node().Set("Id",beverage))
        .Set("Guest",guest).Set("DeskCode",1).Set("Patience",.8d).Set("IsFullfilled",false);
    var controller=Node().Set("IsOrdering",true).Set("OnPatientUpdatedCallback",new object()).Set("CurrentPatient",3).Set("MaxPatient",5)
        .Set("OrderingGuest",guest).Set("GetFund",100).Set("BaseFundCarry",80).Set("MaxFundCarry",120)
        .Set("ExtraFundByBuff",7).Set("WillPayMoney",true).Set("RemainOrderCount",4).Set("HasEvaluated",false)
        .Set("Classification",new SpecialBusinessOrderClassification(true,"fixture-role","角色","",guestId));
    RuntimeOrderTerminalReceiptStore.Active[(order.Pointer,controller.Pointer)]=lifecycle;
    return(order,controller,new(order,controller,lifecycle,1));
}
(FakeNode Order,FakeNode Controller,CapturedRuntimeSpecialOrder Capture) CreateRare(RareCustomer guest,int foodTag,int beverageTag,long lifecycle)
{
    var order=Node("special-order").Set("Patience",.7d).Set("IsFullfilled",false);
    var controller=Node().Set("IsOrdering",true).Set("OnPatientUpdatedCallback",new object()).Set("CurrentPatient",4).Set("MaxPatient",7).Set("RemainOrderCount",5)
        .Set("Classification",new SpecialBusinessOrderClassification(true,"wacky-target","目标稀客","",guest.Id));
    RuntimeOrderTerminalReceiptStore.Active[(order.Pointer,controller.Pointer)]=lifecycle;
    var capture=new CapturedRuntimeSpecialOrder(1,guest.Id,guest.Name,foodTag,beverageTag,false,false,DateTime.UnixEpoch,DateTime.UnixEpoch,"ptr:"+order.Pointer.ToString("x"),"Fixture")
        {OrderObject=order,ControllerObject=controller,OrderLifecycleSequence=lifecycle,FactRevision=1};
    return(order,controller,capture);
}
void SeedFirstSeen(Type serviceType)
{
    // 仅同步两套投影的测试时钟；不忽略任何输出字段，也不改生产时间读取或游戏状态。
    var flags=BindingFlags.Static|BindingFlags.NonPublic;
    var projection=serviceType.GetField("FirstSeenProjection",flags)!.GetValue(null)!;
    var fields=BindingFlags.Instance|BindingFlags.NonPublic;
    projection.GetType().GetField("_generation",fields)!.SetValue(projection,RuntimeNightBusinessLifecycle.Generation);
    var first=(Dictionary<string,DateTime>)projection.GetType().GetField("_firstSeen",fields)!.GetValue(projection)!;
    first.Clear();foreach(var row in NormalOrderRuntimeCapture.Orders){var node=(FakeNode)row.OrderObject!;first[$"ptr:{node.Pointer:x}|lifecycle:{row.OrderLifecycleSequence}"]=DateTime.UnixEpoch;}
}
NormalBusinessContext ReadCurrent(DataRepository repo,bool reconcile=false){SeedFirstSeen(typeof(RuntimeNormalOrderSnapshotService));return new RuntimeNormalOrderSnapshotService(repo).Load(reconcile);}
NormalBusinessContext ReadBaseline(DataRepository repo)
{
    SeedFirstSeen(typeof(BaselineNormalOrderSnapshotService));
    var service=new BaselineNormalOrderSnapshotService(repo);var method=service.GetType().GetMethod("Load")!;
    // 冻结旧版只有无参Load；缺少冻结路径的功能运行则强制当前副本完整校准，不能两边都
    // 复用相同缓存而使错误互相抵消。反射仅存在于测试入口，不进入生产采集路径。
    return (NormalBusinessContext)method.Invoke(service,method.GetParameters().Length==0?null:new object[]{true})!;
}
void MustReject(Action action,string label){try{action();}catch(InvalidOperationException){checks++;return;}throw new InvalidOperationException("未拒绝："+label);}

/// <summary>免单属订单，不属桌或控制器；同一真实捕获对象上的 getter 变化也不能被静态菜酒缓存遮蔽。</summary>
void VerifyNormalFreeOrder()
{
    var sample = CreateNormal(catalog.Recipes[0].Id, catalog.Beverages[0].Id, catalog.NormalCustomers[0].Id, false, 900003);
    NormalOrderRuntimeCapture.Orders = new() { sample.Capture };
    NormalOrderRuntimeCapture.ChangeVersion++;
    sample.Controller.Set("FreeOrder", true);
    Check(ReadCurrent(repository).Orders.Single().IsFreeOrder == null, "缺原生订单证据时借用了控制器或默认值");
    foreach (var free in new[] { false, true, false })
    {
        sample.Order.Set("FreeOrder", free);
        var actual = ReadCurrent(repository).Orders.Single();
        Check(actual.IsFreeOrder == free && actual.WillPayMoney == true && actual.CanAutomate,
            "免单标记未独立于客人付款能力和自动化许可读取");
    }
    sample.Order.Set("FreeOrder", "false");
    Check(ReadCurrent(repository).Orders.Single().IsFreeOrder == null, "非原生布尔值被当作收费凭据");
}

void VerifyDynamicAndInvalidation()
{
    var recipe=catalog.Recipes[0];var beverage=catalog.Beverages[0];var guest=catalog.NormalCustomers[0];
    var a=CreateNormal(recipe.Id,beverage.Id,guest.Id,false,900001);var b=CreateNormal(recipe.Id,beverage.Id,guest.Id,false,900002);
    NormalOrderRuntimeCapture.Orders=new(){a.Capture,b.Capture};NormalOrderRuntimeCapture.ChangeVersion++;
    ReadCurrent(repository,true);
    // 同帧同一单多次事件只呈现最终revision；另一单静态getter必须为零。
    NormalOrderRuntimeCapture.Orders[0]=a.Capture with{FactRevision=4};NormalOrderRuntimeCapture.ChangeVersion+=3;
    a.Order.Reads.Clear();b.Order.Reads.Clear();
    var updated=ReadCurrent(repository);Check(a.Order.Reads.GetValueOrDefault("RequestFood")>0&&b.Order.Reads.GetValueOrDefault("RequestFood")==0,"单项事件使全表重新解析");
    Equal(updated,ReadBaseline(repository),"one changed order");
    for(var i=0;i<50;i++)
    {
        a.Controller.Set("GetFund",i).Set("ExtraFundByBuff",i%3).Set("RemainOrderCount",50-i)
            .Set("Classification",new SpecialBusinessOrderClassification(i%2==0,"stage-"+i,"阶段"+i,i%2==0?"":"blocked",guest.Id));
        a.Order.Set("ServFood",i%2==0?new object():null).Set("ServBeverage",i%3==0?new object():null)
            .Set("IsFullfilled",i%5==0).Set("Patience",i/50d);a.Controller.Set("HasEvaluated",i%7==0);
        a.Order.Reads.Clear();var current=ReadCurrent(repository);Check(a.Order.Reads.GetValueOrDefault("RequestFood")==0,"动态变化不应读取静态点单");
        Equal(current,ReadBaseline(repository),"continuous dynamic");
    }
    // 清理后同地址新生命周期不得继承上一单名称、请求或首次观察。
    NormalOrderRuntimeCapture.Orders.RemoveAt(0);RuntimeOrderTerminalReceiptStore.Active.Remove((a.Order.Pointer,a.Controller.Pointer));NormalOrderRuntimeCapture.ChangeVersion++;
    Equal(ReadCurrent(repository),ReadBaseline(repository),"terminal removal");
    var replacement=a.Capture with{OrderLifecycleSequence=900003,FactRevision=5};NormalOrderRuntimeCapture.Orders.Add(replacement);
    RuntimeOrderTerminalReceiptStore.Active[(a.Order.Pointer,a.Controller.Pointer)]=900003;NormalOrderRuntimeCapture.ChangeVersion++;
    a.Order.Reads.Clear();var aba=ReadCurrent(repository);Check(a.Order.Reads.GetValueOrDefault("RequestFood")>0,"ABA复用了旧事实");Equal(aba,ReadBaseline(repository),"ABA");
    NormalOrderRuntimeCapture.FactEpoch++;a.Order.Reads.Clear();ReadCurrent(repository);Check(a.Order.Reads.GetValueOrDefault("RequestFood")>0,"捕获失败epoch未撤销镜像");
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;NormalOrderRuntimeCapture.ChangeVersion++;};
    MustReject(()=>ReadCurrent(repository),"同步事件变化");Equal(ReadCurrent(repository),ReadBaseline(repository),"event recovery");
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;ReadCurrent(repository,true);};
    MustReject(()=>ReadCurrent(repository),"同步读取重入");Equal(ReadCurrent(repository),ReadBaseline(repository),"reentry recovery");
    var sameInstance=new RuntimeNormalOrderSnapshotService(repository);
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;sameInstance.Load();};
    MustReject(()=>sameInstance.Load(),"同一服务实例同步重入");Equal(ReadCurrent(repository),ReadBaseline(repository),"same instance recovery");
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;RuntimeNightBusinessLifecycle.Generation++;};
    MustReject(()=>ReadCurrent(repository),"经营换代");Equal(ReadCurrent(repository),ReadBaseline(repository),"generation recovery");
    // 不可读的静态项不进入缓存；恢复getter后下一事件立即重新读取，而不是等TTL。
    a.Order.OnRead=name=>{if(name=="RequestFood")throw new InvalidOperationException("fixture getter failure");};
    Equal(ReadCurrent(repository,true),ReadBaseline(repository),"failed static getter");a.Order.OnRead=null;a.Order.Reads.Clear();
    var recovered=ReadCurrent(repository);Check(a.Order.Reads.GetValueOrDefault("RequestFood")>0,"失败值进入镜像");Equal(recovered,ReadBaseline(repository),"static recovery");
    var changedCatalog=JsonSerializer.Deserialize<RuntimeDataCatalog>(JsonSerializer.Serialize(catalog),json)!;changedCatalog.Recipes[0].Name+="目录换代";
    var changedRepository=DataRepository.FromRuntime(changedCatalog);Equal(ReadCurrent(changedRepository),ReadBaseline(changedRepository),"catalog replacement");
    var stable=ReadCurrent(repository);stable.Orders[0].FoodPreferenceTags.Add("不应污染镜像");
    Equal(ReadCurrent(repository),ReadBaseline(repository),"output ownership");
}
void VerifyMirrorBoundaries()
{
    var mirror=new RuntimeOrderFactMirror<string>(2);var a=new RuntimeOrderFactKey(1,1,1,1);var b=new RuntimeOrderFactKey(1,2,2,2);var c=new RuntimeOrderFactKey(1,3,3,3);
    var lease=mirror.Begin(1,0,false);Check(mirror.Put(lease,a,1,"a")&&mirror.Put(lease,b,1,"b"),"初次写入");
    Check(!mirror.Put(lease,c,1,"c"),"镜像超过容量");Check(!mirror.TryGet(lease,a,2,out _),"旧revision被复用");
    Check(!mirror.TryGet(lease,a with{Lifecycle=9},1,out _),"镜像ABA");
    var next=mirror.Begin(1,0,false);Check(!mirror.Put(lease,a,2,"old")&&mirror.TryGet(next,a,1,out var value)&&value=="a","重入旧栈覆盖");
    mirror.Retain(next,new HashSet<RuntimeOrderFactKey>{b});Check(!mirror.TryGet(next,a,1,out _),"终结条目仍可读取");
    lease=mirror.Begin(1,1,false);Check(!mirror.TryGet(lease,b,1,out _),"失败epoch未撤销");
    mirror.Put(lease,a,1,"a");lease=mirror.Begin(2,1,false);Check(!mirror.TryGet(lease,a,1,out _),"换代未撤销");
    Check(!mirror.Put(lease,c with{Generation=2,Lifecycle=0},1,"bad"),"无生命周期获得镜像");
    lease=mirror.Begin(1,0,false);mirror.Put(lease,a,1,"a");lease=mirror.Begin(1,0,true);Check(!mirror.TryGet(lease,a,1,out _),"完整对账未重读");
    mirror.NoteStaticRead();mirror.Invalidate();var counters=mirror.Diagnostics;
    Check(counters.Hits>0&&counters.StaticReads==1&&counters.Reconciliations==1&&counters.EpochResets>0
        &&counters.GenerationResets>0&&counters.Invalidations==1&&counters.CapacityMisses==1&&counters.Entries==0,"镜像诊断累计计数不准确");
}

void VerifyRareInvalidation()
{
    var guest=catalog.RareCustomers[0];
    var a=CreateRare(guest,foodTags[0],beverageTags[0],990001);var b=CreateRare(guest,foodTags[0],beverageTags[0],990002);
    var guests=new[]{new NightBusinessGuest{DeskCode=1,GuestId=guest.Id,GuestName=guest.Name}};
    var captures=new[]{a.Capture,b.Capture};rareCurrent.Read(captures,guests,true);
    var before=rareCurrent.Diagnostics;
    captures[0]=a.Capture with{FactRevision=4};SpecialOrderRuntimeCapture.ChangeVersion+=3;
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare one changed identity");
    Check(rareCurrent.Diagnostics.StaticReads-before.StaticReads==1&&rareCurrent.Diagnostics.Hits-before.Hits==1,"稀客单项变化未保留其它项映射");
    SpecialOrderRuntimeCapture.FactEpoch++;before=rareCurrent.Diagnostics;rareCurrent.Read(captures,guests);
    Check(rareCurrent.Diagnostics.StaticReads-before.StaticReads==2,"稀客失败epoch未撤销全部映射");
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;SpecialOrderRuntimeCapture.ChangeVersion++;};
    MustReject(()=>rareCurrent.Read(captures,guests),"稀客采集内事件变化");
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare event recovery");
    a.Order.OnRead=name=>{if(name!="Patience")return;a.Order.OnRead=null;rareCurrent.Read(captures,guests,true);};
    MustReject(()=>rareCurrent.Read(captures,guests),"稀客同步重入");
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare reentry recovery");
    RuntimeOrderTerminalReceiptStore.Active.Remove((a.Order.Pointer,a.Controller.Pointer));
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare terminated identity");
    Check(rareCurrent.Diagnostics.Entries==1,"稀客终结后仍保留映射");
    captures[0]=a.Capture with{OrderLifecycleSequence=990003,FactRevision=5};
    RuntimeOrderTerminalReceiptStore.Active[(a.Order.Pointer,a.Controller.Pointer)]=990003;before=rareCurrent.Diagnostics;
    Equal(rareCurrent.Read(captures,guests),rareBaseline.Read(captures,guests,true),"rare ABA");
    Check(rareCurrent.Diagnostics.StaticReads-before.StaticReads==1,"稀客同址新生命周期复用旧映射");
}
