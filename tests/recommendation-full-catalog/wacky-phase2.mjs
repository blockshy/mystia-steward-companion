import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { resolve, join, dirname } from 'node:path';
import { createInterface } from 'node:readline';
import { gzipSync } from 'node:zlib';
import { expectedFoodTags, expectedBeverageTags } from './dynamic-native-oracle.mjs';
import { nativeEvaluation } from '../recommendation-pair-search/native-ranking-reference.mjs';

// 第二阶段完整订单入口差分。日志提供跨时间8个不同真实画像及原Tag点单，目录保留全部
// 163配方/61食材/46酒水/46普客，不用小目录替代缓存容量问题。库存99、预算1000、
// 全解锁与空流行列表均为显式构造；不是同一实机帧或当前存档的完整重放。
// 用法：node wacky-phase2.mjs <完整目录JSON> <Phase2日志字段JSON> <旧宿主DLL> <新宿主DLL> <新证据目录>
// 所有正式调用串行，输入/完整输出压缩归档；输出必须逐字段一致，同时独立验证原生规则。
const [catalogArg, demandsArg, oldArg, newArg, evidenceArg, expectedBaselineSha256] = process.argv.slice(2);
assert.ok(evidenceArg, '缺少目录、日志字段、旧新宿主或新证据目录');
const evidence = resolve(evidenceArg); assert.ok(!existsSync(evidence), '证据目录已存在，拒绝覆盖');
const clone = value => structuredClone(value), hash = value => createHash('sha256').update(value).digest('hex');
const catalogBytes = readFileSync(resolve(catalogArg)), demandBytes = readFileSync(resolve(demandsArg));
const data = JSON.parse(catalogBytes.toString('utf8').replace(/^\uFEFF/, ''));
const actual = JSON.parse(demandBytes.toString('utf8').replace(/^\uFEFF/, ''));
const counts = Object.fromEntries(['recipes', 'ingredients', 'beverages', 'normalCustomers'].map(key => [key, data[key].length]));
assert.deepStrictEqual(counts, { recipes: 163, ingredients: 61, beverages: 46, normalCustomers: 46 });
assert.equal(data.source, 'runtime'); assert.equal(actual.selectedOrders.length, 8);
assert.equal(new Set(actual.selectedOrders.map(x => x.guestId)).size, 8);
assert.ok(actual.selectedOrders.some(x => x.guestId === 2005));
const quantities = rows => Object.fromEntries(rows.map(row => [row.id, 99]));
const names = ['煮锅', '烧烤架', '油锅', '蒸锅', '料理台', '料理台', '料理台', '料理台'];
const types = [1, 2, 3, 4, 5, 5, 5, 5], set = rows => [...new Set(rows)].sort();
const save = (name, value) => writeFileSync(join(evidence, name), JSON.stringify(value, null, 2) + '\n');
const zip = (name, value) => writeFileSync(join(evidence, name), gzipSync(JSON.stringify(value)));

/** 每个宿主只接受一个未完成请求，异常/提前退出/超时显式失败，禁止并发争抢测量CPU。 */
class Host {
  constructor(file) {
    this.pending = null; this.exited = false; this.error = null; this.stderr = '';
    this.process = spawn('dotnet', [resolve(file)], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', chunk => { this.stderr = (this.stderr + chunk).slice(-8192); });
    this.process.stdin.on('error', error => this.fail(error));
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending;
      if (!pending) { this.error = new Error('宿主返回无对应请求的输出'); return; }
      this.pending = null; clearTimeout(pending.timer);
      try { const response = JSON.parse(line); assert.equal(response.ok, true, response.error); pending.resolve(response); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => { this.error = error; this.exited = true; this.fail(error); });
    this.process.on('exit', code => { this.exited = true; this.fail(new Error(`宿主提前退出 ${code}: ${this.stderr}`)); });
  }
  fail(error) {
    if (!this.pending) return;
    const pending = this.pending; this.pending = null; clearTimeout(pending.timer); pending.reject(error);
  }
  call(args) {
    assert.equal(this.pending, null); assert.equal(this.error, null); assert.equal(this.exited, false);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.fail(new Error('完整目录单请求超过5分钟')); this.process.kill(); }, 300000);
      this.pending = { resolve, reject, timer };
      this.process.stdin.write(JSON.stringify({ operation: 'orders-cached', args }) + '\n');
    });
  }
  close() {
    if (this.exited) return Promise.resolve();
    const done = new Promise(resolve => this.process.once('exit', resolve)); this.process.stdin.end(); return done;
  }
}

/** 每次返回独立输入树，画像变更场景不能污染后面的目录/案例；冷测不预填缓存。 */
function basis(kind = 'eight') {
  const orders = actual.selectedOrders.map((order, index) => ({ traceId: order.traceId, deskCode: index,
    orderKey: `phase2-offline-${index}`, orderLifecycleSequence: 1000 + index,
    guestId: order.guestId, runtimeGuestId: order.guestId, guestName: order.guestName,
    foodTag: order.foodTag, beverageTag: order.beverageTag, specialBusinessRole: order.specialBusinessRole,
    firstSeenAtUtc: '2026-11-07T08:45:30Z', lastSeenAtUtc: '2026-11-07T08:45:31Z',
    automationAllowed: true, hasServedFood: false, hasServedBeverage: false, fund: 1000 }));
  const input = { data, dataSignature: 'actual163-wacky-phase2-20261107', orders, normalOrders: [],
    specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
      phase: 'Phase2', foodTargetTags: kind === 'conflict' ? ['菌类'] : kind === 'utsuho' ? ['甜'] : ['梦幻'],
      beverageTargetTags: [], targetTagTimeProgress: 1, currentValue: 0, maxValue: 10 },
    runtime: { availableRecipeIds: data.recipes.map(x => x.id), availableIngredientIds: data.ingredients.map(x => x.id),
      availableBeverageIds: data.beverages.map(x => x.id), ownedIngredientQty: quantities(data.ingredients),
      ownedBeverageQty: quantities(data.beverages), placedCookerTypeIds: [1, 2, 3, 4, 5],
      placedCookers: names.map((name, index) => ({ controllerIndex: index, controllerIdentity: `phase2-cooker-${index}`,
        gridPosition: { x: index, y: 0, z: 0 }, name, typeIds: [types[index]], typeNames: [name],
        automationAvailable: true, automationAvailability: 'StrictIdle', couldOpen: true, challengeLocked: false })),
      placedCookerSnapshotComplete: true, placedCookerControllerCount: 8, placedCookerEmptyControllerCount: 0,
      placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0, popularityTagsAvailable: true,
      popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [], famousShopEnabled: false },
    preferences: { filterMissingCookers: true, recipeVariantLimitPerBase: 3, recommendationBudgetPolicy: 'block',
      recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } },
    favorites: {}, customRecipes: {}, activeRareGuests: [], specialBusinessRejectedRecipeKeys: [],
    includeNormalOrderDetails: true, includeNormalExecutionTargets: true, usage: 'display' };
  if (kind === 'utsuho') input.orders = input.orders.filter(x => x.guestId === 2005);
  return clone(input);
}
const changeQuantity = (input, field, value) => Object.keys(input.runtime[field]).forEach(id => { input.runtime[field][id] = value; });
const observe = input => {
  input.orders.forEach(order => { order.lastSeenAtUtc = '2026-11-07T08:45:32Z'; });
  Object.assign(input.specialBusiness, { source: 'later-offline-observation', changeVersion: 20000, targetTagTimeProgress: 0.8 });
};
const profile = input => input.data.rareCustomerProfiles.find(x => x.id === 2005);
const scenarios = [];
function add(label, mutate = () => {}, expectation = { minOrdersWithPlans: 1 }, kind = 'eight') {
  const args = basis(kind); mutate(args); scenarios.push({ label, kind, args, expectation });
}
add('eight-dream-positive');
add('observation-only', observe);
add('beverage99-to98', x => changeQuantity(x, 'ownedBeverageQty', 98));
add('ingredient99-to98', x => changeQuantity(x, 'ownedIngredientQty', 98));
add('ingredient-pressure-four', x => changeQuantity(x, 'ownedIngredientQty', 4));
add('no-ingredients', x => { changeQuantity(x, 'ownedIngredientQty', 0); x.runtime.availableIngredientIds = []; }, { ordersWithPlans: 0 });
add('no-beverages', x => { changeQuantity(x, 'ownedBeverageQty', 0); x.runtime.availableBeverageIds = []; }, { ordersWithPlans: 0 });
add('target-mushroom-conflict', () => {}, { minOrdersWithPlans: 1, blockedGuests: [2005] }, 'conflict');
add('target-sweet-recovery', x => { x.specialBusiness.foodTargetTags = ['甜']; }, { minOrdersWithPlans: 1, requiredGuests: [2005] });
add('target-impossible', x => { x.specialBusiness.foodTargetTags = ['离线不存在的目标标签']; }, { ordersWithPlans: 0 });
add('profile-food-likes-change', x => { profile(x).positiveTags.push('鲜'); });
add('profile-food-hates-change', x => { profile(x).negativeTags.push('果味'); });
add('profile-beverage-likes-change', x => { profile(x).beverageTags.push('气泡'); });
add('exclude-ingredient', x => { x.preferences.recommendationExclusions.excludedIngredientIds = [2001]; });
add('exclude-beverages', x => { x.preferences.recommendationExclusions.excludedBeverageIds = [21, 5002]; });
add('remove-preparation-cooker', x => {
  x.runtime.placedCookerTypeIds = [1, 2, 3, 4]; x.runtime.placedCookers = x.runtime.placedCookers.filter(c => !c.typeIds.includes(5));
  x.runtime.placedCookerControllerCount = x.runtime.placedCookers.length;
});
add('no-cookers', x => { x.runtime.placedCookerTypeIds = []; x.runtime.placedCookers = []; x.runtime.placedCookerControllerCount = 0; }, { ordersWithPlans: 0 });
add('budget-thirty', x => { x.orders.forEach(o => { o.fund = 30; }); }, {});
add('budget-zero', x => { x.orders.forEach(o => { o.fund = 0; }); }, { ordersWithPlans: 0 });
add('budget-unknown', x => { x.orders.forEach(o => { o.fund = null; }); });
add('new-order-identity-and-lifecycle', x => {
  x.orders.forEach((o, i) => Object.assign(o, { traceId: `R-next-${i}`, orderKey: `phase2-next-${i}`, orderLifecycleSequence: 2000 + i, deskCode: 7 - i }));
});
add('required-food-beverage-change', x => {
  const o = x.orders.find(o => o.guestId === 2005); o.foodTag = '辣'; o.beverageTag = '鸡尾酒';
});
add('dynamic-popularity', x => Object.assign(x.runtime, { popularFoodTags: ['肉'], popularHateFoodTags: ['素'],
  popularBeverageTags: ['低酒精'], popularHateBeverageTags: ['苦'] }));
add('popularity-unavailable', x => { x.runtime.popularityTagsAvailable = false; }, { ordersWithPlans: 0 });
add('utsuho-mushroom-no-solution', x => { x.specialBusiness.foodTargetTags = ['菌类']; }, { ordersWithPlans: 0, blockedGuests: [2005] }, 'utsuho');
add('utsuho-sweet-positive', () => {}, { ordersWithPlans: 1, requiredGuests: [2005] }, 'utsuho');
add('challenge-type-unavailable', x => { x.specialBusiness.challengeTypeAvailable = false; }, { ordersWithPlans: 0 });
add('explicit-non-paying', x => { x.orders.forEach(o => { o.willPayMoney = false; }); }, { ordersWithPlans: 0 });
assert.equal(scenarios.length, 28);

// 在所有执行方案上独立重算标签和原生档位；不信任输出中的meets/matched字段作为期望。
// 只核对项目承诺的完整安全方案，空结果必须符合明确负例或保留阻断诊断。
const verification = { outputs: 0, orders: 0, plans: 0, emptyOrders: 0 };
function validate(args, output, expectation, label) {
  assert.ok(output.cacheEntries <= 32 && output.cacheBytes <= 32 * 1024 * 1024, `${label}: 缓存容量上限`);
  const result = output.result;
  assert.equal(result.normalOrderDetailPlans.length, 0); assert.equal(result.normalExecutionTargets.length, 0);
  const planned = result.recommendations.filter(row => row.executionPlans.length > 0);
  if (expectation.ordersWithPlans != null) assert.equal(planned.length, expectation.ordersWithPlans, `${label}: 有方案订单数`);
  if (expectation.minOrdersWithPlans != null) assert.ok(planned.length >= expectation.minOrdersWithPlans, `${label}: 必须有非空正例`);
  for (const id of expectation.requiredGuests ?? []) assert.ok(planned.some(row => row.order.guestId === id), `${label}: 指定画像必须恢复方案${id}`);
  for (const id of expectation.blockedGuests ?? []) assert.ok(!planned.some(row => row.order.guestId === id), `${label}: 冲突画像必须阻断${id}`);
  assert.equal(result.recommendations.length + result.recommendationIssues.length, args.orders.length, `${label}: 不丢失输入订单`);
  for (const row of [...result.recommendations, ...result.recommendationIssues]) {
    const order = args.orders.find(o => o.traceId === row.order.traceId); assert.ok(order);
    assert.deepStrictEqual(row.order, order, `${label}: 缓存结果必须绑定当前完整订单`);
  }
  for (const row of result.recommendations) {
    const order = row.order, customer = args.data.rareCustomerProfiles.find(x => x.id === order.guestId); assert.ok(customer);
    for (const field of ['positiveTags', 'negativeTags', 'beverageTags', 'beverageNegativeTags'])
      assert.deepStrictEqual(row.customer[field] ?? [], customer[field] ?? [], `${label}: 当前画像${field}`);
    if (!row.executionPlans.length) { assert.ok(row.blockedDiagnostic || row.blockedMessages.length, `${label}: 空结果须保留诊断`); verification.emptyOrders++; }
    for (const plan of row.executionPlans) {
      assert.ok(plan.food && plan.beverage && plan.bucket !== 'blocked');
      const food = plan.food, drink = plan.beverage, recipe = food.recipe, beverage = drink.beverage;
      const expectedFood = expectedFoodTags({ ...args.runtime, recipe, extraIngredients: food.extraIngredients, tagPriorityRules: args.data.tagPriorityRules });
      const expectedDrink = expectedBeverageTags({ ...args.runtime, beverage });
      assert.deepStrictEqual(set(food.activeTags), set(expectedFood.activeTags));
      assert.deepStrictEqual(set(food.suppressedTags), set(expectedFood.suppressedTags));
      assert.deepStrictEqual(set(drink.activeTags), set(expectedDrink.activeTags));
      const meetsFood = expectedFood.activeTags.includes(order.foodTag), meetsDrink = expectedDrink.activeTags.includes(order.beverageTag);
      assert.equal(food.meetsRequiredFood, meetsFood); assert.equal(drink.meetsRequiredBeverage, meetsDrink);
      const grade = nativeEvaluation({ food: { activeTags: expectedFood.activeTags, meetsRequiredFood: meetsFood },
        beverage: { activeTags: expectedDrink.activeTags, meetsRequiredBeverage: meetsDrink },
        demand: { customer, requiredFoodTag: order.foodTag, requiredBeverageTag: order.beverageTag } });
      assert.equal(grade.basics, 2); assert.equal(grade.negative, 0); assert.ok(grade.positive >= 2); assert.equal(grade.evaluation, 4);
      assert.ok(args.specialBusiness.foodTargetTags.some(tag => expectedFood.activeTags.includes(tag)), `${label}: 满足本轮怪诞目标`);
      assert.equal(plan.demand.requiredFoodTag, order.foodTag); assert.equal(plan.demand.requiredBeverageTag, order.beverageTag);
      for (const field of ['positiveTags', 'negativeTags', 'beverageTags', 'beverageNegativeTags'])
        assert.deepStrictEqual(plan.demand.customer[field] ?? [], customer[field] ?? [], `${label}: 方案需求画像${field}`);
      assert.ok(args.runtime.availableRecipeIds.includes(recipe.id)); assert.ok(args.runtime.availableBeverageIds.includes(beverage.id));
      assert.ok(!args.preferences.recommendationExclusions.excludedBeverageIds.includes(beverage.id));
      assert.ok(args.runtime.ownedBeverageQty[beverage.id] === -1 || args.runtime.ownedBeverageQty[beverage.id] >= 1);
      assert.ok(args.runtime.placedCookers.some(c => c.typeNames.includes(recipe.cooker)), `${label}: 当前厨具资格`);
      const base = recipe.ingredients.map(name => args.data.ingredients.findLast(x => x.name === name)); assert.ok(base.every(Boolean));
      assert.ok(base.length + food.extraIngredients.length <= 5);
      const usage = new Map();
      for (const ingredient of [...base, ...food.extraIngredients]) {
        assert.ok(args.runtime.availableIngredientIds.includes(ingredient.id));
        assert.ok(!args.preferences.recommendationExclusions.excludedIngredientIds.includes(ingredient.id));
        usage.set(ingredient.id, (usage.get(ingredient.id) ?? 0) + 1);
      }
      for (const [id, count] of usage) assert.ok(args.runtime.ownedIngredientQty[id] === -1 || args.runtime.ownedIngredientQty[id] >= count);
      for (const ingredient of food.extraIngredients) assert.ok(!ingredient.tags.some(tag => recipe.negativeTags.includes(tag)));
      const estimatedPrice = Math.max(0, recipe.price) + Math.max(0, beverage.price);
      assert.equal(plan.estimatedPrice, estimatedPrice);
      assert.ok(order.willPayMoney !== false);
      if (typeof order.fund === 'number') assert.ok(estimatedPrice <= Math.max(0, Math.trunc(order.fund)), `${label}: 实际执行预算`);
      verification.plans++;
    }
    verification.orders++;
  }
  verification.outputs++;
}

const expectationFor = kind => kind === 'utsuho' ? { ordersWithPlans: 1, requiredGuests: [2005] }
  : kind === 'conflict' ? { minOrdersWithPlans: 1, blockedGuests: [2005] } : { minOrdersWithPlans: 1 };
const benchmarkInputs = ['eight', 'conflict', 'utsuho'].flatMap(kind => {
  const inputs = ['cold', 'hot', 'beverage99-to98', 'ingredient99-to98', 'target-change'].map(state => ({ kind, state, label: `${kind}-${state}`, args: basis(kind), expectation: expectationFor(kind) }));
  changeQuantity(inputs[2].args, 'ownedBeverageQty', 98); changeQuantity(inputs[3].args, 'ownedIngredientQty', 98);
  inputs[4].args.specialBusiness.foodTargetTags = kind === 'utsuho' ? ['菌类'] : ['甜'];
  inputs[4].expectation = kind === 'utsuho' ? { ordersWithPlans: 0, blockedGuests: [2005] } : { minOrdersWithPlans: 1, requiredGuests: [2005] };
  return inputs;
});
const metadata = { catalogSha256: hash(catalogBytes), demandSha256: hash(demandBytes), counts,
  assemblies: Object.fromEntries([['old', oldArg], ['new', newArg]].map(([name, file]) => [name,
    { host: resolve(file), hostSha256: hash(readFileSync(resolve(file))), businessSha256: hash(readFileSync(join(dirname(resolve(file)), 'MystiaStewardCompanion.Business.dll'))) }])),
  constructions: { ingredientQuantity: 99, beverageQuantity: 99, fund: 1000,
    note: '日志前8个不同画像与Tag点单跨时间合并；桌号重排、生命周期、预算、全解锁、8锅身份和空流行集合为构造。阿空菌类冲突由真实画像厌恶和日志目标共同确定。' },
  boundary: '完整真实目录的纯业务orders入口；旧版为上次部署1FEF，新版以本次实际程序集SHA为准。严格完整输出、独立原生最高评价/目标/预算/资源验证；串行CLR时间和线程分配，不代表游戏FPS。冷测新进程包含首次求解/JIT。' };
// 后续性能轮次可以显式绑定新的已安装基线；省略时仍锁定最初回归版本，不能静默把
// 当前构建当作旧版。哈希进入已有 identity.json，测试调用者须先保全并核对安装原件。
const baselineSha256 = expectedBaselineSha256 ?? '1FEFAF6F2812A201A150A1B89426AE3DD88DFFF26410F9727565DC25189BD589';
assert.match(baselineSha256, /^[a-fA-F0-9]{64}$/);
assert.equal(metadata.assemblies.old.businessSha256.toUpperCase(), baselineSha256.toUpperCase());
mkdirSync(evidence, { recursive: true }); save('identity.json', metadata);
zip('correctness-inputs.json.gz', scenarios); zip('benchmark-inputs.json.gz', benchmarkInputs);
const references = new Map(), benchmarkReferences = new Map(), correctness = [], benchmark = [];
try {
  for (const [version, file] of [['old', oldArg], ['new', newArg]]) {
    const host = new Host(file);
    try {
      for (const [index, test] of scenarios.entries()) {
        const output = await host.call(test.args); validate(test.args, output, test.expectation, `${version}/${test.label}`);
        if (version === 'old') references.set(test.label, output.result);
        else assert.deepStrictEqual(output.result, references.get(test.label), `${test.label}: 旧新完整结果`);
        zip(`correctness-${version}-${String(index).padStart(2, '0')}.json.gz`, output.result);
        const { result, ...metrics } = output;
        correctness.push({ version, label: test.label, inputSha256: hash(JSON.stringify(test.args)), outputSha256: hash(JSON.stringify(result)), ...metrics });
        save('correctness-metrics.json', correctness);
      }
    } finally { await host.close(); }
    console.log(`correctness ${version}: ${scenarios.length} complete outputs`);
  }
  // 每轮/负载使用独立宿主；两版交替先后，各调用保留同一输入哈希和完整结果。
  // 正式执行由主任务协调，避免与构建/其他基准并行；归档和JS独立验证不计入宿主时间。
  for (let round = 0; round < 3; round++) for (const [kindIndex, kind] of ['eight', 'conflict', 'utsuho'].entries()) {
    const versions = (round + kindIndex) % 2 ? [['new', newArg], ['old', oldArg]] : [['old', oldArg], ['new', newArg]];
    for (const [version, file] of versions) {
      const host = new Host(file);
      try {
        for (const test of benchmarkInputs.filter(x => x.kind === kind)) {
          const output = await host.call(test.args); validate(test.args, output, test.expectation, `${round}/${version}/${test.label}`);
          const inputSha256 = hash(JSON.stringify(test.args)), previous = benchmarkReferences.get(test.label);
          if (previous) {
            assert.equal(inputSha256, previous.inputSha256);
            assert.deepStrictEqual(output.result, previous.result, `${test.label}: 所有版本/轮次完整结果`);
          } else benchmarkReferences.set(test.label, { inputSha256, result: output.result });
          zip(`round${round}-${version}-${test.label}.json.gz`, output.result);
          const { result, ...metrics } = output;
          benchmark.push({ round, version, kind, state: test.state, label: test.label, inputSha256, outputSha256: hash(JSON.stringify(result)), ...metrics });
          save('benchmark.json', benchmark);
        }
      } finally { await host.close(); }
    }
    console.log(`benchmark round ${round + 1} ${kind} complete`);
  }
  const median = values => [...values].sort((a, b) => a - b)[Math.floor(values.length / 2)];
  const summary = benchmarkInputs.map(({ label }) => ({ label, ...Object.fromEntries(['old', 'new'].map(version => {
    const rows = benchmark.filter(x => x.label === label && x.version === version); assert.equal(rows.length, 3);
    return [version, { medianMs: median(rows.map(x => x.elapsedMs)), minMs: Math.min(...rows.map(x => x.elapsedMs)),
      maxMs: Math.max(...rows.map(x => x.elapsedMs)), medianAllocatedBytes: median(rows.map(x => x.allocatedBytes)) }];
  })) }));
  assert.equal(benchmark.length, 90);
  save('complete.json', { ...metadata, passed: true, correctnessComparisons: scenarios.length, benchmarkMeasurements: benchmark.length, verification, summary });
  console.log(`PASS ${scenarios.length} full-output comparisons; ${benchmark.length} serial measurements; ${verification.plans} independently validated plans.`);
} catch (error) {
  save('failed.json', { passed: false, message: String(error.message), correctnessCompleted: correctness.length, benchmarkCompleted: benchmark.length });
  throw error;
}
