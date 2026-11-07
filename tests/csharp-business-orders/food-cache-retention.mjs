import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 描述字段故意重复，形成足以走压缩分支的完整食品候选；这不是减候选的性能夹具。
// 压缩驻留、返回节点所有权和容量边界均由C#探针调用实际生产缓存验证。
const ingredients = ['素', '鲜', '甜'].map((tag, index) => ({ id:index+1, name:`材料${index+1}`, tags:[tag],
  price:index+1, level:1, description:'完整目录材料说明'.repeat(100), type:'', dlc:0, from:{} }));
const data = { source:'runtime', ingredients, recipes:Array.from({length:12},(_,index)=>({
  id:101+index, recipeId:201+index, name:`料理${index}`, ingredients:['材料1'],
  positiveTags:['素'], negativeTags:[], cooker:'煮锅', level:1, price:20,
  description:'保留完整原始配方说明'.repeat(100), dlc:0, from:{} })), beverages:[], tagPriorityRules:[] };
const args = { data, demand:{ type:'rare-tag-order', customer:{ id:1, name:'容量客人',
  positiveTags:['素','鲜','甜'], negativeTags:[], beverageTags:['水果'] }, requiredFoodTag:'素', requiredBeverageTag:'水果' },
  context:{ availableRecipeIds:data.recipes.map(x=>x.id), availableIngredientIds:[1,2,3], availableBeverageIds:[],
    disabledIngredientIds:[], excludedIngredientIds:[], excludedBeverageIds:[], ownedIngredientQty:{1:99,2:99,3:99},
    ownedBeverageQty:{1:99}, placedCookerNames:['煮锅'], hasCookerSnapshot:true, filterMissingCookers:true,
    maxExtraIngredients:4, tagPriorityRules:[], famousShopEnabled:false, budget:null, budgetPolicy:'block' }, options:{} };
const host=process.env.CSHARP_BUSINESS_ORDERS_DLL||'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll';
const result=spawnSync('dotnet',[host],{ input:JSON.stringify({operation:'food-cache-retention',args})+'\n',
  encoding:'utf8',windowsHide:true,maxBuffer:4*1024*1024,timeout:120000 });
assert.equal(result.status,0,result.stderr||result.error?.message);
const response=JSON.parse(result.stdout);assert.equal(response.ok,true,response.error);
assert.equal(response.result.verified,true);assert.ok(response.result.candidateCount>0);
console.log(`PASS complete food compressed cache retention: ${JSON.stringify(response.result)}`);
