import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 普客最终投影的时序回归。每项都比较完整冷/热输出，不以命中率代替评分或身份检查。
// 此处使用小型合成目录隔离依赖；真实全目录及旧投影占满32项的经营重放由独立审计覆盖。
const ingredients = [
  { id: 1, name: '豆腐', tags: ['素'], price: 1, level: 1 },
  { id: 2, name: '蘑菇', tags: ['鲜'], price: 2, level: 2 },
  { id: 3, name: '糖', tags: ['甜'], price: 3, level: 3 },
];
const basis = {
  order: { orderKey: 'N-1', traceId: 'N-1', orderLifecycleSequence: 1, deskCode: 1,
    guestId: 31, guestName: '缓存回归普客', foodId: 11, beverageId: 21,
    foodName: '素菜', beverageName: '果酒', specialBusinessRole: 'wacky-target-order',
    foodPreferenceTags: ['素', '鲜', '甜'], beveragePreferenceTags: ['水果', '低酒精'],
    firstSeenAtUtc: '2026-11-07T00:00:00Z', lastSeenAtUtc: '2026-11-07T00:00:00Z' },
  specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
    phase: 'Phase 1', foodTargetTags: [], targetTagTimeProgress: 1 },
  data: { source: 'runtime', status: '', ingredients,
    recipes: [
      { id: 11, recipeId: 101, name: '素菜', ingredients: ['豆腐'], positiveTags: ['素'], negativeTags: [], cooker: '煮锅', price: 20, level: 1 },
      { id: 12, recipeId: 102, name: '鲜菜', ingredients: ['豆腐'], positiveTags: ['鲜'], negativeTags: [], cooker: '煮锅', price: 35, level: 3 },
    ],
    beverages: [ { id: 21, name: '果酒', tags: ['水果'], price: 30, level: 3 },
      { id: 22, name: '果饮', tags: ['水果', '低酒精'], price: 20, level: 1 } ],
    normalCustomers: [{ id: 31, name: '缓存回归普客', positiveTags: ['素'], beverageTags: ['水果'] }],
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
  rejectedRecipeKeys: [],
};
const cases = []; const requests = [];
function scenario(label, mutate, mode, prepare = () => {}) {
  const original = structuredClone(basis); original.data.status = `normal-cache-${label}`; prepare(original);
  const changed = structuredClone(original); mutate(changed);
  const start = requests.length;
  for (const [args, cached] of [[original, false], [original, true], [changed, false], [changed, true]])
    requests.push({ operation: cached ? 'normal-cached' : 'normal', args });
  cases.push({ label, start, mode, original, changed });
}

scenario('observation', x => { x.order.lastSeenAtUtc = '2026-11-07T00:00:20Z'; x.specialBusiness.lastTargetUpdated = 'later'; }, 'hit');
scenario('stage-progress', x => { x.specialBusiness.currentCount = 30; x.specialBusiness.currentScore = 90; }, 'hit');
scenario('countdown-safe', x => { x.specialBusiness.targetTagTimeProgress = 0.9; }, 'hit', x => { x.specialBusiness.foodTargetTags = ['鲜']; });
scenario('new-order-binding', x => { Object.assign(x.order, { traceId: 'N-99', orderKey: 'N-99', orderLifecycleSequence: 99, deskCode: 9, foodId: 12, beverageId: 22 }); }, 'hit');
scenario('physical-cooker-busy', x => { Object.assign(x.runtime.placedCookers[0], { automationAvailable: false, automationAvailability: 'Unavailable' }); }, 'hit');
scenario('physical-cooker-identity', x => { x.runtime.placedCookers[0].controllerIdentity = '0x2000'; x.runtime.placedCookers[0].gridPosition.x = 9; }, 'hit');
scenario('ingredient-pressure-equivalent', x => { x.runtime.ownedIngredientQty[2] = 19; }, 'hit');
scenario('ingredient-pressure-infinite', x => { x.runtime.ownedIngredientQty[2] = -1; }, 'hit');
scenario('ingredient-pressure-low', x => { x.runtime.ownedIngredientQty[2] = 4; }, 'miss');
scenario('ingredient-unavailable', x => { x.runtime.availableIngredientIds = [1, 3]; x.runtime.ownedIngredientQty[2] = 0; }, 'miss');
scenario('beverage-exact-stock', x => { x.runtime.ownedBeverageQty[21] = 19; }, 'miss');
scenario('beverage-unavailable', x => { x.runtime.availableBeverageIds = [21]; }, 'miss');
scenario('ingredient-exclusion', x => { x.preferences.recommendationExclusions.excludedIngredientIds = [2]; }, 'miss');
scenario('beverage-exclusion', x => { x.preferences.recommendationExclusions.excludedBeverageIds = [21]; }, 'miss');
scenario('order-food-preference', x => { x.order.foodPreferenceTags = ['鲜']; }, 'miss');
scenario('order-beverage-preference', x => { x.order.beveragePreferenceTags = ['水果']; }, 'miss');
scenario('catalog-preference', x => { x.data.normalCustomers[0].positiveTags = ['甜']; }, 'miss');
scenario('target-tags', x => { x.specialBusiness.foodTargetTags = ['甜']; }, 'miss');
scenario('rejected-recipe', x => { x.rejectedRecipeKeys = ['鲜|food:12|recipe:102|extra:3']; }, 'miss', x => { x.specialBusiness.foodTargetTags = ['鲜']; });
for (const field of ['popularFoodTags', 'popularHateFoodTags', 'popularBeverageTags', 'popularHateBeverageTags'])
  scenario(field, x => { x.runtime[field] = [field.includes('Beverage') ? '水果' : '鲜']; }, 'miss');
scenario('phase-transition', x => { x.specialBusiness.phase = 'Phase 2'; }, 'blocked');

// 门禁在最终投影查询之前执行；安全倒计时、能力或挑战状态变化不能被旧目标遮蔽。
scenario('countdown-block', x => { x.specialBusiness.targetTagTimeProgress = 0.01; }, 'blocked', x => { x.specialBusiness.foodTargetTags = ['鲜']; });
scenario('popularity-unavailable', x => { x.runtime.popularityTagsAvailable = false; }, 'blocked');
scenario('challenge-unavailable', x => { x.specialBusiness.challengeTypeAvailable = false; }, 'blocked');
scenario('challenge-inactive', x => { x.specialBusiness.active = false; }, 'blocked');
scenario('runtime-source-unavailable', x => { x.data.source = 'unknown'; }, 'blocked');
requests.push({ operation: 'normal-ownership', args: basis });

const host = process.env.CSHARP_BUSINESS_ORDERS_DLL || 'tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll';
const run = spawnSync('dotnet', [host], { input: requests.map(value => JSON.stringify(value)).join('\n') + '\n',
  encoding: 'utf8', windowsHide: true, maxBuffer: 32 * 1024 * 1024, timeout: 120000 });
assert.equal(run.status, 0, run.stderr || run.error?.message);
const responses = run.stdout.trim().split(/\r?\n/).map(line => JSON.parse(line));
assert.equal(responses.length, requests.length);
responses.forEach(response => assert.equal(response.ok, true, response.error));
for (const test of cases) {
  const [plain, cold, changedPlain, changedCached] = responses.slice(test.start, test.start + 4);
  assert.ok(plain.result.target, `${test.label}: 基准必须产生真实可执行选择`);
  assert.deepStrictEqual(cold.result, plain.result, `${test.label}: 冷缓存完整结果`);
  assert.deepStrictEqual(changedCached.result, changedPlain.result, `${test.label}: 更新后完整结果`);
  assert.ok(cold.cacheMisses > plain.cacheMisses, `${test.label}: 首次必须冷计算`);
  if (test.mode === 'hit') {
    assert.equal(changedCached.cacheMisses, cold.cacheMisses, `${test.label}: 等价变化不能重复搜索`);
    assert.equal(changedCached.cacheHits, cold.cacheHits + 1, `${test.label}: 只命中最终投影`);
  } else if (test.mode === 'miss') {
    assert.ok(changedCached.cacheMisses > cold.cacheMisses, `${test.label}: 真依赖变化必须失效`);
    if (test.label === 'beverage-exact-stock') {
      assert.equal(changedCached.cacheHits, cold.cacheHits + 1, '送酒后必须复用未受影响的料理短名单');
      assert.equal(changedCached.cacheMisses, cold.cacheMisses + 2, '送酒后只重算当前酒水候选及最终配对');
    }
  } else {
    assert.equal(changedCached.result.target, null, `${test.label}: 当前门禁必须阻止旧目标`);
    assert.equal(changedCached.cacheHits, cold.cacheHits, `${test.label}: 不查询旧目标`);
    assert.equal(changedCached.cacheMisses, cold.cacheMisses, `${test.label}: 不进行搜索`);
  }
  if (changedCached.result.target) {
    assert.equal(changedCached.result.target.matchFoodId, test.changed.order.foodId, `${test.label}: 当前原料理绑定`);
    assert.equal(changedCached.result.target.matchBeverageId, test.changed.order.beverageId, `${test.label}: 当前原酒水绑定`);
    assert.equal(changedCached.result.target.specialTargetGeneration, 0, `${test.label}: 纯目标不授予执行代次`);
  }
  assert.ok(changedCached.cacheEntries <= 32 && changedCached.cacheBytes <= 32 * 1024 * 1024, `${test.label}: 原总容量不变`);
}
assert.equal(responses.at(-1).result.verified, true);
console.log(`PASS normal selection cache: ${cases.length} temporal cases, ${cases.length * 2} complete cold/hit comparisons, current-ID rebinding and independent-node ownership.`);
