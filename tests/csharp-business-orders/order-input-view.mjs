import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 公开旧payload是逐字编码oracle；既验证冻结同步视图，又验证普通/稀客/怪诞输出及异常诊断隔离。
const ingredients=[{id:1,name:'豆腐',tags:['素'],price:1},{id:2,name:'蘑菇',tags:['鲜'],price:2},{id:3,name:'糖',tags:['甜'],price:3}];
const customer={id:31,name:'视图顾客😀',positiveTags:['素','鲜','甜'],negativeTags:[],beverageTags:['水果']};
const data={source:'runtime',ingredients,recipes:[{id:11,recipeId:101,name:'素菜',ingredients:['豆腐'],positiveTags:['素'],negativeTags:[],cooker:'煮锅',price:20,level:1}],
  beverages:[{id:21,name:'果酒',tags:['水果'],price:10,level:1}],rareCustomers:[customer],normalCustomers:[customer],rareCustomerProfiles:[customer],tagPriorityRules:[]};
const runtime={availableRecipeIds:[11],availableIngredientIds:[1,2,3],availableBeverageIds:[21],ownedIngredientQty:{1:99,2:99,3:99},ownedBeverageQty:{21:99},placedCookerTypeIds:[1],
  placedCookers:[{controllerIndex:0,controllerIdentity:'0x1000',gridPosition:{x:0,y:0,z:0},name:'煮锅',typeIds:[1],typeNames:['煮锅'],challengeLocked:false,couldOpen:true,automationAvailable:true,automationAvailability:'StrictIdle'}],
  placedCookerSnapshotComplete:true,placedCookerControllerCount:1,placedCookerEmptyControllerCount:0,placedCookerLockedControllerCount:0,placedCookerReadFailureCount:0,
  popularityTagsAvailable:true,popularFoodTags:[],popularHateFoodTags:[],popularBeverageTags:[],popularHateBeverageTags:[],famousShopEnabled:false};
const normal={orderKey:'N-1',traceId:'N-1',orderLifecycleSequence:1,deskCode:0,guestId:31,guestName:customer.name,foodId:11,beverageId:21,foodPreferenceTags:customer.positiveTags,beveragePreferenceTags:['水果'],patienceRemainingRatio:0.5};
const rare={traceId:'R-1',orderLifecycleSequence:2,deskCode:1,guestId:31,guestName:customer.name,foodTag:'素',beverageTag:'水果',fund:100,automationAllowed:true,patienceRemainingRatio:0.25};
const basis={snapshot:{recommendationState:runtime,specialBusiness:{active:false,challengeTypeAvailable:true,challengeType:'NotChallenge'},nightBusiness:{orders:[],activeRareGuests:[]},normalBusiness:{orders:[]}},data,
  preferences:{filterMissingCookers:true,recommendationExclusions:{excludedIngredientIds:[],excludedBeverageIds:[]}},favorites:{},customRecipes:{},rejected:[]};
const cases=[];
for(const name of ['empty','normal','rare','mixed','wacky-phase1','wacky-phase2','wacky-phase3']){
  const value=structuredClone(basis);
  if(name==='normal'||name==='mixed'||name.startsWith('wacky'))value.snapshot.normalBusiness.orders=[structuredClone(normal)];
  if(name==='rare'||name==='mixed')value.snapshot.nightBusiness.orders=[structuredClone(rare)];
  if(name.startsWith('wacky')){
    value.snapshot.specialBusiness={active:true,challengeTypeAvailable:true,challengeType:'Story_WackyCookingCompetition',phase:`Phase${name.at(-1)}`,foodTargetTags:name.endsWith('1')?[]:['素'],targetTagTimeProgress:1};
    value.snapshot.normalBusiness.orders[0].specialBusinessRole='wacky-target-order';
  }
  cases.push({name,args:value});
}
// 特意保留原始JSON的不同数字文本，检验直接WriteTo与旧Clone标量规范化的区别。
const raw=JSON.stringify({operation:'order-input-view',args:basis}).replace('"data":{','"data":{"rawNumbers":[1.0,1e0,-0.0,2147483648,9223372036854775807,1.2345678901234567],"nullField":null,"escaped":"\\uD83D\\uDE00",');
const host=process.env.CSHARP_BUSINESS_ORDERS_DLL||'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll';
const run=spawnSync('dotnet',[host],{input:cases.map(c=>JSON.stringify({operation:'order-input-view',args:c.args})).concat(raw).join('\n')+'\n',encoding:'utf8',windowsHide:true,maxBuffer:4*1024*1024,timeout:120000});
assert.equal(run.status,0,run.stderr||run.error?.message);
const responses=run.stdout.trim().split(/\r?\n/).map(line=>JSON.parse(line));assert.equal(responses.length,8);
for(let i=0;i<responses.length;i++){assert.equal(responses[i].ok,true,`${cases[i]?.name??'raw-scalars'}: ${responses[i].error}`);assert.equal(responses[i].result.verified,true);}
assert.ok(responses.find(r=>r.result.diagnosticCacheCalls>0));
console.log('PASS order input view: 8 complete JSON/output/ownership/diagnostic-isolation cases, including raw numeric encodings and supplementary Unicode.');
