import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 单笔普客展示回归。真实目录另由 Worker IPC 回放；本夹具给每种材料显式 ID 和数量，
// 因而可独立核验重复用料、不同加料与同菜换酒，不借主线程校验替测试结果兜底。
const ingred = (id, name, tags) => ({ id, name, tags, level: 1, price: 1 });
const ingredients = [ingred(1, '面粉', ['家常']), ingred(2, '豆子', ['甜']), ingred(3, '鱼', ['鲜']), ingred(4, '青菜', ['素'])];
const recipes = Array.from({ length: 5 }, (_, i) => ({
  id: 101 + i, recipeId: 201 + i, name: `料理${i}`, ingredients: ['面粉', '面粉'], ingredientIds: [1, 1],
  positiveTags: ['家常', '鲜'], negativeTags: [], level: 3, price: 45 - i, cooker: '煮锅',
}));
const beverages = Array.from({ length: 6 }, (_, i) => ({
  id: 301 + i, name: `酒水${i}`, tags: i === 5 ? ['其他'] : ['水果'], level: 3, price: 30 - i,
}));
const guest = { id: 6, name: '普客', positiveTags: ['家常', '甜', '鲜', '素'], negativeTags: [], beverageTags: ['水果'] };
const order = { guestId: 6, guestName: '普客', traceId: 'N-1', deskCode: 0, orderKey: 'normal:1', orderLifecycleSequence: 1,
  foodId: 101, beverageId: 301, foodName: '料理0', beverageName: '酒水0', fund: 100, specialBusinessRole: 'wacky-target-order' };
const basis = { orders: [], normalOrders: [order], includeNormalOrderDetails: true, includeNormalExecutionTargets: true,
  data: { source: 'runtime', ingredients, recipes, beverages, normalCustomers: [guest], rareCustomers: [],
    rareCustomerProfiles: [{ ...guest, id: 23 }, { ...guest, id: 1003 }], tagPriorityRules: [] },
  runtime: { availableRecipeIds: recipes.map(x => x.id), availableBeverageIds: beverages.map(x => x.id),
    availableIngredientIds: ingredients.map(x => x.id), ownedIngredientQty: { 1: 12, 2: 2, 3: 2, 4: 2 },
    ownedBeverageQty: Object.fromEntries(beverages.map(x => [x.id, 2])),
    placedCookerTypeIds: [1], placedCookers: [{controllerIndex: 0, controllerIdentity: '0x1', typeIds: [1],
      typeNames: ['煮锅'], challengeLocked: false, couldOpen: true, automationAvailable: true, automationAvailability: 'StrictIdle'}],
    placedCookerSnapshotComplete: true, placedCookerControllerCount: 1, placedCookerEmptyControllerCount: 0,
    placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0, popularityTagsAvailable: true,
    popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [] },
  preferences: { filterMissingCookers: true }, specialBusinessRejectedRecipeKeys: [],
  specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
    phase: 'Phase1', foodTargetTags: [], targetTagTimeProgress: 1, wackyKoishiRulesAvailable: true },
};
const cases = new Map();
function add(label, edit = () => {}) {
  const input = structuredClone(basis);
  edit(input, input.normalOrders[0]);
  cases.set(label, input);
}
add('常规');
add('不付款', (_, o) => { o.willPayMoney = false; });
add('预算不足', (_, o) => { o.fund = 1; });
add('基础料不足', x => { x.runtime.ownedIngredientQty[1] = 1; });
add('免费点单', (_, o) => { o.fund = 0; o.isFreeOrder = true; });
add('酒水用尽', x => { x.runtime.ownedBeverageQty[301] = 0; });
add('只剩原酒', x => { x.preferences.recommendationExclusions = { excludedBeverageIds: [302, 303, 304, 305, 306] }; });
add('固定普通点单', x => { x.specialBusiness = null; });
add('怪诞二阶段阻断', x => { x.specialBusiness.phase = 'Phase2'; });
add('怪诞三阶段分身', (x, o) => { x.specialBusiness.phase = 'Phase3'; x.specialBusiness.foodTargetTags = ['鲜']; o.specialBusinessRole = 'wacky-ghost-order'; });
for (const [label, tags] of [['严格', ['家常', '鲜']], ['受控', ['无法获得', '家常']]]) {
  add(`饕餮${label}`, (x, o) => { x.specialBusiness.challengeType = 'Story_BloodPondHell'; x.specialBusiness.foodTargetTags = tags;
    o.runtimeGuestId = 1003; o.specialBusinessRole = 'yuuma-boss-order'; });
}
add('幽幽子推进', (x, o) => { x.specialBusiness.challengeType = 'Challenge_Yuyuko'; x.specialBusiness.phase = 'Phase3'; o.specialBusinessRole = 'yuyuko-boss-order'; });
add('幽幽子清理', (x, o) => { x.specialBusiness.challengeType = 'Challenge_Yuyuko'; x.specialBusiness.phase = 'Phase3'; o.specialBusinessRole = 'yuyuko-boss-order';
  x.data.rareCustomerProfiles[0].positiveTags = []; });

const requests = [];
for (const input of cases.values()) {
  requests.push({ operation: 'orders-cached', args: { ...input, includeNormalOrderDetails: false } },
    { operation: 'orders-cached', args: input }, { operation: 'orders', args: input }, { operation: 'orders-cached', args: input });
}
requests.push({ operation: 'normal-pair-window', args: {} });
const run = spawnSync('dotnet', ['tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll'], {
  input: requests.map(x => JSON.stringify(x)).join('\n') + '\n', encoding: 'utf8', maxBuffer: 64 * 1024 * 1024, windowsHide: true,
});
assert.equal(run.status, 0, run.stderr || run.error?.message);
const rows = run.stdout.trim().split(/\r?\n/).map(line => JSON.parse(line));
const results = new Map();
let at = 0;
for (const [name, input] of cases) {
  const [onlyTarget, withDisplay, cold, warm] = rows.slice(at, at + 4);
  at += 4;
  for (const row of [onlyTarget, withDisplay, cold, warm]) assert.equal(row.ok, true, row.error);
  assert.deepEqual(withDisplay.result, cold.result, name);
  assert.deepEqual(warm.result, cold.result, name);
  assert.deepEqual(onlyTarget.result.normalExecutionTargets, withDisplay.result.normalExecutionTargets, name);
  const detail = withDisplay.result.normalOrderDetailPlans[0];
  results.set(name, detail);
  const groups = detail.displayGroups ?? [];
  assert.ok(groups.length <= 3 && new Set(groups.map(g => g.foodId)).size === groups.length, name);
  let primaryCount = 0;
  for (const group of groups) {
    const recipe = input.data.recipes.find(r => r.id === group.foodId);
    assert.ok(group.variants.length >= 1 && group.variants.length <= 3, name);
    for (const method of group.variants) {
      const ids = [...method.baseIngredients, ...method.extraIngredients].map(item => item.id);
      for (const id of new Set(ids)) assert.ok(input.runtime.ownedIngredientQty[id] >= ids.filter(x => x === id).length);
      assert.ok(method.beverages.length >= 1 && method.beverages.length <= 3);
      assert.equal(new Set(method.beverages.map(x => x.id)).size, method.beverages.length);
      for (const drink of method.beverages) {
        const wine = input.data.beverages.find(b => b.id === drink.id);
        assert.equal(drink.estimatedPrice, recipe.price + wine.price);
        assert.ok(input.runtime.ownedBeverageQty[wine.id] > 0 && drink.reason);
        if (drink.primary) {
          primaryCount++;
          assert.equal(recipe.id, detail.executionFood.foodId);
          assert.deepEqual(method.extraIngredients.map(x => x.id), detail.executionFood.extraIngredientIds);
          assert.equal(wine.id, detail.executionBeverage.beverageId);
        }
        if (/饕餮|幽幽子|三阶段分身/.test(name)) {
          assert.equal(recipe.id, order.foodId);
          assert.equal(wine.id, order.beverageId);
        }
        if (name === '饕餮受控') assert.match(drink.reason, /受控推进/);
        if (name === '幽幽子推进') assert.match(drink.reason, /用于推进挑战进度/);
      }
    }
  }
  assert.equal(primaryCount, groups.length ? 1 : 0, name);
}
assert.equal(results.get('常规').displayGroups.length, 3);
assert.equal(results.get('固定普通点单').displayGroups.length, 1);
for (const name of ['不付款', '预算不足', '基础料不足', '怪诞二阶段阻断']) assert.ok(!results.get(name).displayGroups?.length, name);
for (const name of ['免费点单', '只剩原酒', '怪诞三阶段分身', '饕餮严格', '饕餮受控', '幽幽子推进'])
  assert.ok(results.get(name).displayGroups?.length, name);
assert.ok(results.get('只剩原酒').displayGroups.every(g => g.variants.every(v => v.beverages.every(b => b.id === 301))));
assert.equal(rows.at(-1).ok, true, rows.at(-1).error);
assert.deepEqual(rows.at(-1).result, { executionVisits: 1536, displayVisits: 1536 });
console.log(`PASS 普客搭配：${cases.size} 个场景，冷/热详情和执行专用结果一致；同一 48×32 窗口评分次数均为 1536。`);
