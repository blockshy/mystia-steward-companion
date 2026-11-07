import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';

// 完整候选JSON的0CDC冻结结果摘要；不是Top-K/集合摘要，数组和同分排列任何变化都会失败。
// 小型但足以超过64展开状态的目录，覆盖延迟标签物化、组合Key、重复ID及跨状态工作区复用。
const ingredients=Array.from({length:11},(_,id)=>({id,name:`材料${id}`,price:id%3,level:1,
  tags:id===0?['基底']:[['鲜','甜','肉','素'][id%4],id%2?'甲':'乙']}));
const data={ingredients,recipes:[
  {id:11,recipeId:101,name:'菜甲',ingredients:['材料0'],positiveTags:['基底','鲜'],negativeTags:[],cooker:'煮锅',price:40,level:1},
  {id:12,recipeId:102,name:'菜乙',ingredients:['材料0'],positiveTags:['甜','素'],negativeTags:[],cooker:'煮锅',price:40,level:1},
  {id:13,recipeId:103,name:'菜丙',ingredients:['材料0','材料1'],positiveTags:['甲'],negativeTags:['乙'],cooker:'煮锅',price:10,level:1},
],beverages:[],tagPriorityRules:[]};
const base={data,demand:{type:'rare-tag-order',customer:{id:1,name:'搜索边界',positiveTags:['鲜','甜','肉','素','甲','乙'],negativeTags:['厌恶'],beverageTags:[]},requiredFoodTag:'鲜',requiredBeverageTag:'水果'},
  context:{availableRecipeIds:[11,12,13],availableIngredientIds:ingredients.map(x=>x.id),availableBeverageIds:[],ownedIngredientQty:Object.fromEntries(ingredients.map(x=>[x.id,99])),ownedBeverageQty:{},
    disabledIngredientIds:[],excludedIngredientIds:[],placedCookerNames:['煮锅'],hasCookerSnapshot:true,filterMissingCookers:true,maxExtraIngredients:4,tagPriorityRules:[],famousShopEnabled:false,budget:null,budgetPolicy:'block'},options:{}};
const cases=[];
function add(name,mutate=()=>{}){const args=structuredClone(base);mutate(args);cases.push({name,args});}
add('legacy-equal-scores');
add('full-popularity',x=>Object.assign(x.context,{popularityTagsAvailable:true,popularFoodTags:['甜','甲'],popularHateFoodTags:['乙'],popularBeverageTags:[],popularHateBeverageTags:[]}));
add('two-target-representatives',x=>{x.demand.specialFoodTarget={enforcement:'require',match:'all',tags:['甲','乙']};x.options.preserveTwoTagSpecialTargetReachability=true;x.context.tagPriorityRules=[['甲','乙'],['肉','素']];});
add('duplicate-targets',x=>{x.demand.specialFoodTarget={enforcement:'require',match:'any',tags:['鲜','鲜']};x.options.preserveTwoTagSpecialTargetReachability=true;});
add('sequential-suppression',x=>{x.context.tagPriorityRules=[['鲜','甜','鲜'],['素','鲜'],['甲','乙']];x.demand.customer.negativeTags=['甜','乙'];});
add('suppressed-popularity-reappears',x=>{x.data.recipes[0].positiveTags.push('流行喜爱');x.context.tagPriorityRules=[['鲜','流行喜爱']];Object.assign(x.context,{popularityTagsAvailable:true,popularFoodTags:['鲜'],popularHateFoodTags:['甜'],popularBeverageTags:[],popularHateBeverageTags:[]});x.demand.customer.positiveTags.push('流行喜爱');});
add('same-id-last-ingredient',x=>{x.data.ingredients.push({...structuredClone(x.data.ingredients[3]),tags:['甲','甜'],price:0,description:'最后同ID材料'});x.context.availableIngredientIds.push(3);});
add('same-id-recipe-order',x=>{x.data.recipes.splice(1,0,{...structuredClone(x.data.recipes[0]),recipeId:999,name:'同ID第二配方',positiveTags:['甲','乙']});});
add('fractional-and-large-id-key',x=>{const ids=[0,1.5,2,10,1e22,7.25,0.125,33,44,55,66];x.data.ingredients.forEach((v,i)=>v.id=ids[i]);x.context.availableIngredientIds=ids;x.context.ownedIngredientQty=Object.fromEntries(ids.map(id=>[id,99]));});
add('required-and-forbidden',x=>{x.options.requiredExtraIngredientIds=[3,5];x.options.forbiddenExtraIngredientIds=[2,4];});
add('low-inventory-pressure',x=>{x.context.ownedIngredientQty={0:-1,1:5,2:4,3:3,4:0,5:-1,6:2,7:1,8:9,9:99,10:4};});
add('whitespace-unicode-tags',x=>{x.data.ingredients[2].tags=[' 甜 ','甲','😀'];x.demand.customer.positiveTags.push('😀');x.context.tagPriorityRules=[['😀','甲']];});
add('three-extra-limit',x=>x.context.maxExtraIngredients=3);
add('zero-extra-limit',x=>x.context.maxExtraIngredients=0);
add('popularity-unavailable',x=>{x.context.popularityTagsAvailable=false;});
add('full-popularity-empty',x=>Object.assign(x.context,{popularityTagsAvailable:true,popularFoodTags:[],popularHateFoodTags:[],popularBeverageTags:[],popularHateBeverageTags:[],famousShopEnabled:true,popularFoodTag:'鲜'}));

// 摘要由本轮保全Business 0CDC3791C67F90DCE808342FC33F3D6E98F3F8FEF009B245ECE6086235FE87E8
// 生成；源码优化不得更新oracle迎合差异。记录模式只打印值，绝不自动重写测试期望。
const expected=[
  'e5ccc53ecf050faabfa191b795ac302519ff102d0bdfa24cd1ca4f412dd6cd96',
  '1637e97d0d6fbc840443aed5bb6710b87e81d416407df54e4636572e7fc90a3d',
  'aa5fbdae13cbd989349139bc2689ba24de473e6de15742813dd34d0d758486de',
  '3d2f14fecd8e4ef12a845653bab4807defb468f0cc680e08e9c2e7becd555afd',
  'e2f0e9f86c6d838ce1e13e025070500032f8d96996434ba5bd20baa518d25911',
  '4a596544dc438cc0667b566e41f0139a4578bef4ed378527f524a3432eec38c6',
  '71d3fb39c8700540bea7766829b0c734725b329577e19d2470697aaa22204de5',
  'b61ffc6328b61cf31ba42abf4bf3e4a8e0f5d6554d9f87eec1eeae8bdf292fef',
  '733b2984d028d2889cdcff374916c70fb1d6eeddf77a636fe3283dea74283a35',
  '3073c97cbe704dfca4ed3bdef9db6e35f74eb25fc8c02884978054e47779f9ef',
  '6278e8b0d061a2f67fb19788f975569d545a0650cdbd600e786a9743cdaf61fb',
  '082b20c9ad3fcd079df6ea6e96c5abaa17a97a080d831e83d48553c38facc8b7',
  'e5ccc53ecf050faabfa191b795ac302519ff102d0bdfa24cd1ca4f412dd6cd96',
  'd1407b844c2b28949329a95e9d8ed55a32fec3f867c2b853db6f0e70145d954f',
  '4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945',
  'e5ccc53ecf050faabfa191b795ac302519ff102d0bdfa24cd1ca4f412dd6cd96',
];
const baselineIndex=process.argv.indexOf('--record-baseline');
const baseline=baselineIndex>=0;
const host=baseline?process.argv[baselineIndex+1]:(process.env.CSHARP_BUSINESS_ORDERS_DLL||'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll');
assert.ok(host,'缺少离线宿主');
const run=spawnSync('dotnet',[host],{input:cases.map(c=>JSON.stringify({operation:baseline?'food':'candidate-food',args:c.args})).join('\n')+'\n',encoding:'utf8',windowsHide:true,maxBuffer:32*1024*1024,timeout:120000});
assert.equal(run.status,0,run.stderr||run.error?.message);
const responses=run.stdout.trim().split(/\r?\n/).map(line=>JSON.parse(line));assert.equal(responses.length,cases.length);
const actual=responses.map((response,i)=>{assert.equal(response.ok,true,`${cases[i].name}: ${response.error}`);return createHash('sha256').update(JSON.stringify(response.result)).digest('hex');});
if(baseline)console.log(JSON.stringify(actual,null,2));
else{assert.equal(expected.length,cases.length);for(let i=0;i<cases.length;i++)assert.equal(actual[i],expected[i],`${cases[i].name}: 完整候选或稳定顺序改变`);console.log(`PASS allocation refactor candidate oracle: ${cases.length} complete 0CDC result fingerprints, including >64-state Beam and independent input checks.`);}
