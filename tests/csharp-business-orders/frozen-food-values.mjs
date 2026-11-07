import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 每个输入都独立对照生产完整候选入口。重复ID、同名异ID、未知元数据及字段缺失不能被
// 紧凑表示吞掉；数量/需求变化仍由现有candidate-cache及完整订单差分验证。
const ingredient = (id, name, tags) => ({ id, name, tags, price: id / 10, level: 1,
  unknown: { text: '完整材料正文🙂', sequence: [null, false, 0, '', '重复', '重复'] } });
const recipe = (id, recipeId, name) => ({ id, recipeId, name, ingredients: ['基础'], positiveTags: ['素'],
  negativeTags: [], cooker: '煮锅', price: 20.25, level: 2, unknown: { explicitNull: null, repeated: ['甲', '乙', '甲'] } });
const basis = { data: { ingredients: [ingredient(1, '基础', ['素']), ingredient(2, '加料', ['鲜', '甜'])],
  recipes: [recipe(101, 201, '料理A'), recipe(101, 202, '同ID料理B')], beverages: [], tagPriorityRules: [] },
  demand: { type: 'rare-tag-order', customer: { id: 1, positiveTags: ['素', '鲜', '甜'], negativeTags: [], beverageTags: [] },
    requiredFoodTag: '素', requiredBeverageTag: '水果' },
  context: { availableRecipeIds: [101], availableIngredientIds: [1, 2], availableBeverageIds: [],
    ownedIngredientQty: {1:99,2:99}, ownedBeverageQty: {}, disabledIngredientIds: [], excludedIngredientIds: [],
    placedCookerNames: ['煮锅'], hasCookerSnapshot: true, filterMissingCookers: true, maxExtraIngredients: 4,
    tagPriorityRules: [], famousShopEnabled: false, budget: null, budgetPolicy: 'block' }, options: {} };
const cases = [{ label: 'small-raw', args: structuredClone(basis) }];
const large = structuredClone(basis);
large.data.recipes = Array.from({length:32}, (_, i) => ({...recipe(101 + i,201+i,`料理${i}`),
  unknown: { description: Array.from({length:100},(_,j)=>`完整正文-${i}-${j}`).join('|') } }));
large.context.availableRecipeIds = large.data.recipes.map(x=>x.id);
cases.push({label:'large-compressed',args:large});
const duplicate = structuredClone(basis);
duplicate.data.ingredients.push({...ingredient(2,'加料', ['甜','鲜']), unknown:{chosen:'最后同ID材料',nullValue:null}});
duplicate.data.recipes.push(structuredClone(duplicate.data.recipes[0]));
cases.push({label:'duplicate-identities-and-order',args:duplicate});
const missing = structuredClone(basis);
delete missing.data.recipes[0].recipeId; missing.data.recipes[1].recipeId = null;
cases.push({label:'missing-versus-null',args:missing});
const host=process.env.CSHARP_BUSINESS_ORDERS_DLL||'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll';
const run=spawnSync('dotnet',[host],{input:cases.map(x=>JSON.stringify({operation:'frozen-food-values',args:x.args})).join('\n')+'\n',
  encoding:'utf8',windowsHide:true,maxBuffer:8*1024*1024,timeout:120000});
assert.equal(run.status,0,run.stderr||run.error?.message);
const rows=run.stdout.trim().split(/\r?\n/).map(JSON.parse); assert.equal(rows.length,cases.length);
for(let i=0;i<rows.length;i++) {
  const row=rows[i]; assert.equal(row.ok,true,`${cases[i].label}: ${row.error}`);
  assert.equal(row.result.verified,true); assert.equal(row.result.malformedRejected,14);
  assert.ok(row.result.candidateCount>0); assert.equal(row.result.exactAccounting,true); assert.equal(row.result.cacheRecovered,true);
  assert.equal(row.result.stableInterningRoots,4); assert.equal(row.result.publicInternalOwnership,true);
  assert.equal(row.result.capacityRejectedOwnership,true);
}
assert.equal(rows[0].result.compressed,false); assert.equal(rows[1].result.compressed,true);
console.log(`PASS frozen food values: ${cases.length} full-candidate cold/hit/internal-public/ownership/accounting/corruption cases; 16 stable interning roots; capacity-rejected ownership; numeric text, null, duplicates, 56 raw/buffered malformed inputs rejected.`);
