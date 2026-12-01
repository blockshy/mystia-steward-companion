import assert from 'node:assert/strict';
import {readFileSync,writeFileSync,mkdirSync,existsSync} from 'node:fs';
import {createHash} from 'node:crypto';
import {spawn} from 'node:child_process';
import {createInterface} from 'node:readline';
import {resolve,join} from 'node:path';
import {gzipSync} from 'node:zlib';
import {nativeEvaluation} from '../recommendation-pair-search/native-ranking-reference.mjs';
import {expectedFoodTags,expectedBeverageTags} from './dynamic-native-oracle.mjs';

// 完整真实目录与本轮三个真实点单/强制 Tag；库存99、全解锁和空流行标签是受控构造，
// 不能把离线再现描述为捕获了现场全部库存，也不替代实际原生回调的游戏复测。
// 用法：node wacky-forced-negative.mjs <完整目录JSON> <已构建宿主DLL> <证据目录> [baseline|candidate]
const [catalogArg, hostArg, outputArg, mode='candidate']=process.argv.slice(2);
assert.ok(outputArg && ['baseline','candidate'].includes(mode), '必须指定目录、宿主、证据目录和验证模式');
const data=JSON.parse(readFileSync(resolve(catalogArg),'utf8'));
assert.deepEqual(['recipes','ingredients','beverages','rareCustomerProfiles'].map(key=>data[key].length),[163,61,46,70]);
const clone=x=>structuredClone(x), output=resolve(outputArg);
assert.ok(!existsSync(output),'证据目录已经存在，拒绝覆盖');mkdirSync(output,{recursive:true});
const hash=path=>createHash('sha256').update(readFileSync(path)).digest('hex');
writeFileSync(join(output,'identity.json'),JSON.stringify({mode,catalog:resolve(catalogArg),catalogSha256:hash(catalogArg),host:resolve(hostArg),
 businessSha256:hash(join(resolve(hostArg,'..'),'MystiaStewardCompanion.Business.dll'))},null,2));
const orders=[{traceId:'R3',guestId:27,guestName:'帕秋莉',foodTag:'甜',beverageTag:'鸡尾酒',target:'生'},
 {traceId:'R7',guestId:2000,guestName:'黑谷山女',foodTag:'鲜',beverageTag:'低酒精',target:'重油'},
 {traceId:'R8',guestId:6,guestName:'森近霖之助',foodTag:'鲜',beverageTag:'啤酒',target:'重油'}];
const names=['煮锅','烧烤架','油锅','蒸锅','料理台'];
function basis(order){return {data:clone(data),dataSignature:'actual163-jit-wait-20261108',orders:[{...order,deskCode:0,
 runtimeGuestId:order.guestId,orderKey:order.traceId,orderLifecycleSequence:1,automationAllowed:true,fund:1000,
 specialBusinessRole:'wacky-rare-guest',hasServedFood:false,hasServedBeverage:false}],normalOrders:[],
 specialBusiness:{active:true,challengeTypeAvailable:true,challengeType:'Story_WackyCookingCompetition',phase:'Phase2',foodTargetTags:[order.target],beverageTargetTags:[],targetTagTimeProgress:1,currentValue:0,maxValue:10},
 runtime:{availableRecipeIds:data.recipes.map(x=>x.id),availableIngredientIds:data.ingredients.map(x=>x.id),availableBeverageIds:data.beverages.map(x=>x.id),
 ownedIngredientQty:Object.fromEntries(data.ingredients.map(x=>[x.id,99])),ownedBeverageQty:Object.fromEntries(data.beverages.map(x=>[x.id,99])),
 placedCookerTypeIds:[1,2,3,4,5],placedCookers:names.map((name,index)=>({controllerIndex:index,controllerIdentity:`audit-${index}`,name,typeIds:[index+1],typeNames:[name],automationAvailable:true,automationAvailability:'StrictIdle',couldOpen:true,challengeLocked:false})),
 placedCookerSnapshotComplete:true,placedCookerControllerCount:5,placedCookerEmptyControllerCount:0,placedCookerLockedControllerCount:0,placedCookerReadFailureCount:0,
 popularityTagsAvailable:true,popularFoodTags:[],popularHateFoodTags:[],popularBeverageTags:[],popularHateBeverageTags:[],famousShopEnabled:false},
 preferences:{filterMissingCookers:true,recipeVariantLimitPerBase:3,recommendationBudgetPolicy:'block',recommendationExclusions:{excludedIngredientIds:[],excludedBeverageIds:[]}},
 favorites:{},customRecipes:{},activeRareGuests:[],specialBusinessRejectedRecipeKeys:[],includeNormalOrderDetails:true,includeNormalExecutionTargets:true,usage:'display'};}
const processHost=spawn('dotnet',[resolve(hostArg)],{windowsHide:true,stdio:['pipe','pipe','inherit']});
let pending; const lineReader=createInterface({input:processHost.stdout});
lineReader.on('line',line=>{const value=JSON.parse(line);const p=pending;pending=null;value.ok?p.resolve(value):p.reject(new Error(value.error));});
processHost.on('exit',code=>{if(pending)pending.reject(new Error(`host exited ${code}`));});
const call=args=>new Promise((resolve,reject)=>{assert.equal(pending,null);pending={resolve,reject};processHost.stdin.write(JSON.stringify({operation:'orders-cached',args})+'\n');});
pending=null; const summary=[];let verifiedPlans=0;
const sorted=values=>[...new Set(values)].sort();
// 标签与评价由独立原生模型重新推导，不仅复查生产函数返回的 meets/score 字段。
function validate(input,row){for(const plan of row.executionPlans){
 const order=input.orders[0],customer=data.rareCustomerProfiles.find(x=>x.id===order.guestId),food=plan.food,drink=plan.beverage;
 const tags=expectedFoodTags({...input.runtime,recipe:food.recipe,extraIngredients:food.extraIngredients,tagPriorityRules:data.tagPriorityRules});
 const beverageTags=expectedBeverageTags({...input.runtime,beverage:drink.beverage});
 assert.deepEqual(sorted(food.activeTags),sorted(tags.activeTags));assert.deepEqual(sorted(food.suppressedTags),sorted(tags.suppressedTags));
 assert.deepEqual(sorted(drink.activeTags),sorted(beverageTags.activeTags));
 const score=nativeEvaluation({food:{activeTags:tags.activeTags,meetsRequiredFood:tags.activeTags.includes(order.foodTag)},
  beverage:{activeTags:beverageTags.activeTags,meetsRequiredBeverage:beverageTags.activeTags.includes(order.beverageTag)},
  demand:{customer,requiredFoodTag:order.foodTag,requiredBeverageTag:order.beverageTag}});
 assert.equal(score.basics,2);assert.equal(score.evaluation,4);assert.ok(score.positive>=2);
 const forced=input.specialBusiness.foodTargetTags[0];assert.ok(tags.activeTags.includes(forced));
 const negatives=tags.activeTags.filter(tag=>tag!==order.foodTag&&!customer.positiveTags.includes(tag)&&customer.negativeTags.includes(tag));
 assert.ok(negatives.every(tag=>tag===forced));assert.equal(score.negative,negatives.length);
 assert.ok(input.runtime.availableRecipeIds.includes(food.recipe.id));assert.ok(input.runtime.availableBeverageIds.includes(drink.beverage.id));
 assert.ok(input.runtime.ownedBeverageQty[drink.beverage.id]>0);assert.ok(!input.preferences.recommendationExclusions.excludedBeverageIds.includes(drink.beverage.id));
 assert.ok(input.runtime.placedCookers.some(x=>x.typeNames.includes(food.recipe.cooker)));
 assert.ok(plan.estimatedPrice<=order.fund);assert.notEqual(plan.bucket,'blocked');
 const base=food.recipe.ingredients.map(name=>data.ingredients.findLast(x=>x.name===name));assert.ok(base.every(Boolean));
 assert.ok(base.length+food.extraIngredients.length<=5);
 const usage=new Map();for(const item of [...base,...food.extraIngredients])usage.set(item.id,(usage.get(item.id)??0)+1);
 for(const [id,count] of usage){assert.ok(input.runtime.availableIngredientIds.includes(id));assert.ok(input.runtime.ownedIngredientQty[id]>=count);}
 assert.ok(food.extraIngredients.every(x=>!input.preferences.recommendationExclusions.excludedIngredientIds.includes(x.id)));
 assert.deepEqual(plan.demand.customer,row.customer);verifiedPlans++;
}}
function acceptable(plan,target){const score=nativeEvaluation(plan),d=plan.demand, c=d.customer;
 const negative=plan.food.activeTags.filter(tag=>tag!==d.requiredFoodTag&&!c.positiveTags.includes(tag)&&c.negativeTags.includes(tag));
 return score.basics===2&&score.evaluation===4&&score.positive>=2&&score.negative===1&&negative.length===1&&negative[0]===target&&plan.food.activeTags.includes(target);}
try {for(const order of orders){
 const input=basis(order), response=await call(input), row=response.result.recommendations[0];validate(input,row);
 writeFileSync(join(output,`${order.traceId}-input.json.gz`),gzipSync(JSON.stringify(input)));
 writeFileSync(join(output,`${order.traceId}-result.json.gz`),gzipSync(JSON.stringify(response)));
 if(mode==='baseline'||order.traceId==='R8')assert.equal(row.executionPlans.length,0);
 else {assert.ok(row.executionPlans.length>0);assert.ok(row.executionPlans.every(plan=>acceptable(plan,order.target)));}
 // 使用原始生产引擎的一阶段入口枚举同一完整目录与强制Tag；这里只证明存在达到 P2 原生评分的
 // 完整配对，绝不把一阶段执行许可拿去实际二阶段执行。
 const diagnostic=clone(input);diagnostic.specialBusiness.phase='Phase1';const probe=await call(diagnostic);
 const witness=probe.result.recommendations[0].executionPlans.find(plan=>acceptable(plan,order.target));
 if(order.traceId==='R8'){
   assert.equal(witness,undefined,'R8 不得伪造完美评价');
   const profile=data.rareCustomerProfiles.find(x=>x.id===6);
   assert.deepEqual(profile.positiveTags,['家常','饱腹','鲜']);
   assert.deepEqual(profile.beverageTags,['烧酒','啤酒']);
   assert.ok(data.beverages.filter(x=>x.tags.includes('啤酒')).every(x=>!x.tags.includes('烧酒')));
 } else assert.ok(witness,`${order.traceId}: 原生 ExGood 反例不存在`);
 if(witness)writeFileSync(join(output,`${order.traceId}-witness.json`),JSON.stringify({plan:witness,native:nativeEvaluation(witness)},null,2));
 summary.push({trace:order.traceId,guest:order.guestName,target:order.target,plans:row.executionPlans.length,blockedDiagnostic:row.blockedDiagnostic,
 witness:witness?{foodId:witness.food.recipe.id,extras:witness.food.extraIngredients.map(x=>x.id),beverageId:witness.beverage.beverage.id,native:nativeEvaluation(witness)}:null,elapsedMs:response.elapsedMs});
 }
 if(mode==='candidate') for(const order of orders){
  for(const boundary of ['no-beverages','exclude-beverages','zero-budget','exclude-extra','target-change']){
   const input=basis(order);
   if(boundary==='no-beverages'){input.runtime.availableBeverageIds=[];Object.keys(input.runtime.ownedBeverageQty).forEach(id=>input.runtime.ownedBeverageQty[id]=0);}
   if(boundary==='exclude-beverages')input.preferences.recommendationExclusions.excludedBeverageIds=data.beverages.map(x=>x.id);
   if(boundary==='zero-budget')input.orders[0].fund=0;
   if(boundary==='exclude-extra')input.preferences.recommendationExclusions.excludedIngredientIds=[0];
   if(boundary==='target-change')input.specialBusiness.foodTargetTags=['鲜'];
   const response=await call(input), row=response.result.recommendations[0];validate(input,row);
   if(['no-beverages','exclude-beverages','zero-budget'].includes(boundary))assert.equal(row.executionPlans.length,0,order.traceId+': '+boundary);
   if(boundary==='exclude-extra')assert.ok(row.executionPlans.every(plan=>!plan.food.extraIngredients.some(x=>x.id===0)),'强制目标不能绕过用户排除');
   if(boundary==='target-change'){
    assert.ok(row.executionPlans.length>0,'目标变化后应重新生成可执行方案');
    assert.ok(row.executionPlans.every(plan=>plan.food.activeTags.includes('鲜')&&nativeEvaluation(plan).evaluation===4),'不能复用旧目标或弱化评价');
   }
   writeFileSync(join(output,order.traceId+'-'+boundary+'.json.gz'),gzipSync(JSON.stringify({input,response})));
   summary.push({trace:order.traceId,boundary,plans:row.executionPlans.length,blockedCode:row.blockedDiagnostic?.code??null});
  }
 }
}finally {processHost.stdin.end();}
writeFileSync(join(output,'summary.json'),JSON.stringify(summary,null,2));
writeFileSync(join(output,'complete.json'),JSON.stringify({scenarios:summary.length,verifiedPlans,mode},null,2));
console.log(JSON.stringify({scenarios:summary.length,verifiedPlans,mode,summary},null,2));
