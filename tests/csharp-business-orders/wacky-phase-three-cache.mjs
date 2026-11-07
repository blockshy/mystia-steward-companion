import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';

// 怪诞三阶段的搜索范围与缓存依赖回归。旧版宿主可由环境变量显式提供，逐字段比较完整
// 输出；常规门禁仍比较本轮独立冷算与缓存结果，并检查重复ID、实时阻断和绑定语义。
// 小目录完全人工构造，不连接游戏、不读取私有配置；完整真实目录由独立审计重放。
const basis = {
  orders: [], normalOrders: [{ orderKey: 'N-phase3', traceId: 'N-phase3', orderLifecycleSequence: 1,
    deskCode: 1, guestId: 31, guestName: '三阶段普客', specialBusinessRole: 'wacky-ghost-order',
    foodId: 11, beverageId: 21, foodName: '原始素菜', beverageName: '原始果酒',
    foodPreferenceTags: ['素', '鲜', '甜'], beveragePreferenceTags: ['水果', '低酒精'],
    firstSeenAtUtc: '2026-11-07T00:00:00Z', lastSeenAtUtc: '2026-11-07T00:00:00Z',
    fund: 500, remainingOrderCount: 4 }],
  includeNormalOrderDetails: true, includeNormalExecutionTargets: true,
  specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
    phase: 'Phase3', foodTargetTags: ['鲜'], targetTagTimeProgress: 1,
    wackyKoishiRulesAvailable: true, wackyKoishiShieldBroken: false,
    wackyKoishiFoodPreferenceTags: ['素', '鲜', '甜'], wackyKoishiFoodHateTags: [],
    wackyKoishiBeveragePreferenceTags: ['水果'], wackyKoishiLevelToDamage: { 1: 1, 2: 2, 3: 3, 4: 4, 5: 5 },
    maxValue: 20, currentValue: 0 },
  data: { source: 'runtime', status: '',
    ingredients: [ { id: 1, name: '豆腐', tags: ['素'], price: 1, level: 1 },
      { id: 2, name: '蘑菇', tags: ['鲜'], price: 2, level: 2 },
      { id: 3, name: '糖', tags: ['甜'], price: 3, level: 3 } ],
    recipes: [
      { id: 11, recipeId: 101, name: '原始素菜', ingredients: ['豆腐'], positiveTags: ['素'], negativeTags: [], cooker: '煮锅', price: 20, level: 3 },
      { id: 12, recipeId: 102, name: '其他鲜菜', ingredients: ['豆腐'], positiveTags: ['鲜'], negativeTags: [], cooker: '煮锅', price: 35, level: 2 },
    ],
    beverages: [ { id: 21, name: '原始果酒', tags: ['水果'], price: 30, level: 3 },
      { id: 22, name: '其他果饮', tags: ['水果', '低酒精'], price: 20, level: 1 } ],
    normalCustomers: [{ id: 31, name: '三阶段普客', positiveTags: ['素'], beverageTags: ['水果'] }],
    rareCustomers: [], rareCustomerProfiles: [], tagPriorityRules: [] },
  runtime: { availableRecipeIds: [11, 12], availableIngredientIds: [1, 2, 3], availableBeverageIds: [21, 22],
    ownedIngredientQty: { 1: 20, 2: 20, 3: 20 }, ownedBeverageQty: { 21: 20, 22: 20 },
    placedCookerTypeIds: [1], placedCookers: [{ controllerIndex: 0, controllerIdentity: '0x1000',
      gridPosition: { x: 0, y: 0, z: 0 }, name: '煮锅', typeIds: [1], typeNames: ['煮锅'],
      challengeLocked: false, couldOpen: true, automationAvailable: true, automationAvailability: 'StrictIdle' }],
    placedCookerSnapshotComplete: true, placedCookerControllerCount: 1, placedCookerEmptyControllerCount: 0,
    placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0,
    popularityTagsAvailable: true, popularFoodTags: [], popularHateFoodTags: [],
    popularBeverageTags: [], popularHateBeverageTags: [], famousShopEnabled: false },
  preferences: { filterMissingCookers: true, recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } },
  specialBusinessRejectedRecipeKeys: [],
};
const cases = []; const requests = []; const baselineRequests = [];
const order = x => x.normalOrders[0];
const target = x => x.normalExecutionTargets[0]?.target;
function scenario(kind, label, mutate, mode, prepare = () => {}) {
  const original = structuredClone(basis); original.data.status = `phase3-${kind}-${label}`;
  if (kind !== 'exact') order(original).specialBusinessRole = 'wacky-koishi-boss';
  if (kind === 'broken') original.specialBusiness.wackyKoishiShieldBroken = true;
  prepare(original); const changed = structuredClone(original); mutate(changed);
  const start = requests.length;
  for (const [args, cached] of [[original, false], [original, true], [changed, false], [changed, true]])
    requests.push({ operation: cached ? 'orders-cached' : 'orders', args });
  baselineRequests.push({ operation: 'orders', args: original }, { operation: 'orders', args: changed });
  cases.push({ kind, label, start, mode, original, changed });
}
for (const kind of ['exact', 'shield', 'broken']) {
  scenario(kind, 'observation', x => { order(x).lastSeenAtUtc = 'later'; x.specialBusiness.source = 'new native observation'; x.specialBusiness.changeVersion = 999; }, 'hit');
  scenario(kind, 'countdown-safe', x => { x.specialBusiness.targetTagTimeProgress = 0.6; }, 'hit');
  scenario(kind, 'new-order-identity', x => { Object.assign(order(x), { traceId: 'N-next', orderKey: 'N-next', deskCode: 8, orderLifecycleSequence: 99 }); }, 'hit');
  scenario(kind, 'physical-cooker', x => { Object.assign(x.runtime.placedCookers[0], { controllerIdentity: '0x2000', automationAvailable: false, automationAvailability: 'Unavailable' }); }, 'hit');
  scenario(kind, 'ingredient-pressure-equivalent', x => { x.runtime.ownedIngredientQty[2] = 19; }, 'hit');
  scenario(kind, 'ingredient-pressure-low', x => { x.runtime.ownedIngredientQty[2] = 4; }, 'miss');
  scenario(kind, 'beverage-exact-stock', x => { x.runtime.ownedBeverageQty[21] = 19; }, 'miss');
  scenario(kind, 'full-food-popularity', x => { x.runtime.popularFoodTags = ['鲜']; }, 'miss');
  scenario(kind, 'full-beverage-popularity', x => { x.runtime.popularBeverageTags = ['水果']; }, 'miss');
  scenario(kind, 'ingredient-exclusion', x => { x.preferences.recommendationExclusions.excludedIngredientIds = [2]; }, 'miss');
  scenario(kind, 'beverage-exclusion', x => { x.preferences.recommendationExclusions.excludedBeverageIds = [21]; }, 'miss');
  scenario(kind, 'popularity-unavailable', x => { x.runtime.popularityTagsAvailable = false; }, 'blocked');
}
scenario('exact', 'countdown-block', x => { x.specialBusiness.targetTagTimeProgress = 0.01; }, 'blocked');
scenario('exact', 'target-tags', x => { x.specialBusiness.foodTargetTags = ['甜']; }, 'miss');
scenario('exact', 'rejected-combination', x => { x.specialBusinessRejectedRecipeKeys = ['鲜|food:11|recipe:101|extra:2,3']; }, 'miss');
scenario('exact', 'required-original-ids', x => { order(x).foodId = 12; order(x).beverageId = 22; }, 'miss');
scenario('exact', 'phase-two-block', x => { x.specialBusiness.phase = 'Phase2'; }, 'blocked');
scenario('shield', 'countdown-irrelevant', x => { x.specialBusiness.targetTagTimeProgress = 0.01; }, 'hit');
scenario('shield', 'original-ids-rebound', x => { order(x).foodId = 12; order(x).beverageId = 22; }, 'hit');
scenario('shield', 'revealed-likes', x => { x.specialBusiness.wackyKoishiFoodPreferenceTags = ['鲜']; }, 'miss');
scenario('shield', 'revealed-hates', x => { x.specialBusiness.wackyKoishiFoodHateTags = ['甜']; }, 'miss');
scenario('shield', 'revealed-beverages', x => { x.specialBusiness.wackyKoishiBeveragePreferenceTags = ['水果', '低酒精']; }, 'miss');
scenario('shield', 'rules-unavailable', x => { x.specialBusiness.wackyKoishiRulesAvailable = false; }, 'blocked');
scenario('shield', 'damage-table-invalid', x => { x.specialBusiness.wackyKoishiLevelToDamage = {}; }, 'blocked');
scenario('shield', 'shield-break', x => { x.specialBusiness.wackyKoishiShieldBroken = true; }, 'miss');
scenario('broken', 'budget', x => { order(x).fund = 30; }, 'miss');
scenario('broken', 'remaining-orders', x => { order(x).remainingOrderCount = 1; }, 'miss');
scenario('broken', 'remaining-score', x => { x.specialBusiness.currentValue = 4; }, 'miss');
scenario('broken', 'damage-table', x => { x.specialBusiness.wackyKoishiLevelToDamage[3] = 9; }, 'miss');
scenario('broken', 'required-original-ids', x => { order(x).foodId = 12; order(x).beverageId = 22; }, 'miss');

// 故意制造重复ID：Recipe.Last和Beverage.First仍参与需求/说明，但其他同ID候选不能丢失。
// 首个同ID配方等级/售价更高，最后同ID配方仍可制作；最后同ID酒水偏好和等级更高。
for (const kind of ['exact', 'broken']) scenario(kind, 'duplicate-ids', () => {}, 'hit', x => {
  x.data.recipes[0].level = 5; x.data.recipes[0].price = 60;
  x.data.recipes.push({ ...structuredClone(x.data.recipes[0]), recipeId: 199, name: 'Last原始料理', level: 1, price: 10 });
  x.data.beverages.push({ ...structuredClone(x.data.beverages[0]), name: '重复ID高阶酒水', tags: ['水果', '低酒精'], level: 5, price: 40 });
});
for (const kind of ['exact', 'broken']) scenario(kind, 'duplicate-id-first-unavailable', () => {}, 'hit', x => {
  // 最后同ID基准配方缺基础材料，首个同ID配方仍可行，提前只取Last会错误返回空目标。
  x.data.recipes.push({ ...structuredClone(x.data.recipes[0]), recipeId: 199, name: 'Last缺料料理', ingredients: ['不存在材料'] });
});

function run(host, input) {
  const result = spawnSync('dotnet', [host], { input: input.map(x => JSON.stringify(x)).join('\n') + '\n',
    encoding: 'utf8', windowsHide: true, maxBuffer: 64 * 1024 * 1024, timeout: 120000 });
  assert.equal(result.status, 0, result.stderr || result.error?.message);
  const output = result.stdout.trim().split(/\r?\n/).map(x => JSON.parse(x));
  assert.equal(output.length, input.length);
  output.forEach(x => assert.equal(x.ok, true, x.error)); return output;
}
const host = process.env.CSHARP_BUSINESS_ORDERS_DLL || 'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll';
const responses = run(host, requests);
const old = process.env.WACKY_PHASE3_BASELINE_HOST ? run(process.env.WACKY_PHASE3_BASELINE_HOST, baselineRequests) : null;
for (const [index, test] of cases.entries()) {
  const label = `${test.kind}/${test.label}`;
  const [plain, cold, changedPlain, changedCached] = responses.slice(test.start, test.start + 4);
  assert.ok(target(plain.result), `${label}: 基准必须有真实目标`);
  assert.deepStrictEqual(cold.result, plain.result, `${label}: 冷缓存完整结果`);
  assert.deepStrictEqual(changedCached.result, changedPlain.result, `${label}: 更新后完整结果`);
  if (old) {
    assert.deepStrictEqual(plain.result, old[index * 2].result, `${label}: 与改造前独立冷算完整一致`);
    assert.deepStrictEqual(changedPlain.result, old[index * 2 + 1].result, `${label}: 变化后与改造前完整一致`);
  }
  if (test.mode === 'hit') {
    assert.equal(changedCached.cacheMisses, cold.cacheMisses, `${label}: 等价变化不得重搜`);
    assert.equal(changedCached.cacheHits, cold.cacheHits + 1, `${label}: 最终投影命中`);
  } else if (test.mode === 'miss') {
    assert.ok(changedCached.cacheMisses > cold.cacheMisses, `${label}: 真实依赖必须失效`);
    if (test.kind === 'shield' && test.label === 'beverage-exact-stock') {
      assert.equal(changedCached.cacheHits, cold.cacheHits + 1, `${label}: 只复用料理短名单`);
      assert.equal(changedCached.cacheMisses, cold.cacheMisses + 2, `${label}: 只重算酒水和配对`);
    }
  } else {
    assert.equal(target(changedCached.result), null, `${label}: 当前门禁必须阻断`);
    assert.equal(changedCached.cacheMisses, cold.cacheMisses, `${label}: 阻断时不搜索`);
  }
  if (target(changedCached.result)) {
    assert.equal(target(changedCached.result).matchFoodId, order(test.changed).foodId, `${label}: 当前原料理绑定`);
    assert.equal(target(changedCached.result).matchBeverageId, order(test.changed).beverageId, `${label}: 当前原酒水绑定`);
    assert.equal(target(changedCached.result).specialTargetGeneration, 0, `${label}: 不缓存执行许可`);
  }
  if (test.label.startsWith('duplicate-id')) assert.equal(target(plain.result).recipeId, 101, `${label}: 保留Last以外的同ID候选`);
  if (test.label === 'duplicate-ids') assert.equal(target(plain.result).beverageName, '重复ID高阶酒水', `${label}: 保留First以外同ID酒水`);
  assert.ok(changedCached.cacheEntries <= 32 && changedCached.cacheBytes <= 32 * 1024 * 1024, `${label}: 总容量不变`);
}
const summary = { passed: true, cases: cases.length, completeCachedComparisons: cases.length * 2,
  previousVersionComparisons: old ? cases.length * 2 : 0, duplicateIdCases: cases.filter(x => x.label.startsWith('duplicate-id')).length };
if (process.env.WACKY_PHASE3_EVIDENCE) writeFileSync(process.env.WACKY_PHASE3_EVIDENCE,
  JSON.stringify({ summary, cases: cases.map((test, index) => ({ kind: test.kind, label: test.label, mode: test.mode,
    new: responses.slice(test.start, test.start + 4).map(({ result, ...metrics }) => metrics),
    old: old?.slice(index * 2, index * 2 + 2).map(({ result, ...metrics }) => metrics) })) }, null, 2));
console.log(`PASS Wacky phase3 cache: ${JSON.stringify(summary)}`);
