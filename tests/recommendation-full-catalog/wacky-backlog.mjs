import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { resolve, join, dirname } from 'node:path';
import { createInterface } from 'node:readline';
import { gzipSync } from 'node:zlib';
import { expectedFoodTags, expectedBeverageTags } from './dynamic-native-oracle.mjs';

// 本轮积单修复的完整目录差分：输入目录来自实际游戏；库存、订单与阶段是显式构造场景。
// 独立保存每份完整输入/输出，逐字段比较修复前后，不把零返回或高缓存命中当作正确性。
// 用法：node wacky-backlog.mjs <目录JSON> <旧宿主DLL> <新宿主DLL> <新证据目录>
const [catalogArg, oldArg, newArg, evidenceArg] = process.argv.slice(2);
assert.ok(evidenceArg, '缺少完整目录、旧新宿主或新证据目录');
const evidence = resolve(evidenceArg); assert.ok(!existsSync(evidence), '证据目录已存在，拒绝覆盖');
mkdirSync(evidence, { recursive: true });
const hash = value => createHash('sha256').update(value).digest('hex');
const save = (name, value) => writeFileSync(join(evidence, name), JSON.stringify(value, null, 2) + '\n');
const zip = (name, value) => writeFileSync(join(evidence, name), gzipSync(JSON.stringify(value)));
const data = JSON.parse(readFileSync(resolve(catalogArg), 'utf8').replace(/^\uFEFF/, ''));
const clone = value => structuredClone(value);
const names = ['煮锅', '烧烤架', '油锅', '蒸锅', '料理台'];
const quantities = rows => Object.fromEntries(rows.map(row => [row.id, 99]));

/** 一个进程每次只有一个请求，计时区间由相同的纯业务宿主实现，避免并行测量互相争抢CPU。 */
class Host {
  constructor(path) {
    this.pending = null; this.stderr = '';
    this.process = spawn('dotnet', [resolve(path)], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', chunk => { this.stderr += chunk; });
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending; this.pending = null;
      if (!pending) return;
      clearTimeout(pending.timer);
      try { const value = JSON.parse(line); assert.equal(value.ok, true, value.error); pending.resolve(value); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => this.pending?.reject(error));
    this.process.on('exit', code => {
      if (this.pending) { clearTimeout(this.pending.timer); this.pending.reject(new Error(`宿主退出${code}: ${this.stderr}`)); this.pending = null; }
    });
  }
  call(args) {
    assert.equal(this.pending, null);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.process.kill(); reject(new Error('离线场景超过5分钟')); }, 300000);
      this.pending = { resolve, reject, timer };
      this.process.stdin.write(JSON.stringify({ operation: 'orders-cached', args }) + '\n');
    });
  }
  close() {
    if (this.process.exitCode != null) return Promise.resolve();
    const done = new Promise(resolve => this.process.once('exit', resolve)); this.process.stdin.end(); return done;
  }
}
function basis(customers = data.normalCustomers.slice(0, 8)) {
  return { data, dataSignature: 'full-catalog-wacky-backlog', orders: [],
    normalOrders: customers.map((customer, index) => ({ traceId: `N-${index + 1}`, orderKey: `ptr:${index + 256}`,
      orderLifecycleSequence: index + 1, deskCode: index, guestId: customer.id, guestName: customer.name,
      foodId: data.recipes[index % data.recipes.length].id, foodName: data.recipes[index % data.recipes.length].name,
      beverageId: data.beverages[0].id, beverageName: data.beverages[0].name,
      firstSeenAtUtc: `2026-11-07T08:06:${String(index).padStart(2, '0')}Z`, specialBusinessRole: 'wacky-target-order',
      hasEvaluated: false, hasServedFood: false, hasServedBeverage: false })),
    specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
      phase: 'Phase 1', foodTargetTags: [], beverageTargetTags: [], targetTagTimeProgress: 1 },
    runtime: { availableRecipeIds: data.recipes.map(x => x.id), availableIngredientIds: data.ingredients.map(x => x.id),
      availableBeverageIds: data.beverages.map(x => x.id), ownedIngredientQty: quantities(data.ingredients),
      ownedBeverageQty: quantities(data.beverages), placedCookerTypeIds: [1, 2, 3, 4, 5],
      placedCookers: names.map((name, index) => ({ controllerIndex: index, controllerIdentity: `cooker-${index}`,
        gridPosition: { x: index, y: 0, z: 0 }, name, typeIds: [index + 1], typeNames: [name],
        automationAvailable: true, automationAvailability: 'StrictIdle', couldOpen: true, challengeLocked: false })),
      placedCookerSnapshotComplete: true, placedCookerControllerCount: 5, placedCookerEmptyControllerCount: 0,
      placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0, popularityTagsAvailable: true,
      popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [], famousShopEnabled: false },
    preferences: { filterMissingCookers: true, recipeVariantLimitPerBase: 3, recommendationBudgetPolicy: 'block',
      recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } },
    favorites: {}, customRecipes: {}, activeRareGuests: [], specialBusinessRejectedRecipeKeys: [],
    includeNormalOrderDetails: true, includeNormalExecutionTargets: true, usage: 'display' };
}
function seed() {
  // 预算各不相同，真实生成32项最终稀客投影，模拟此前经营留下的满缓存；没有伪造内部条目。
  const payload = basis(); payload.normalOrders = []; payload.specialBusiness = null;
  const customer = data.rareCustomers.find(x => x.positiveTags.length && x.beverageTags.length);
  payload.orders = Array.from({ length: 32 }, (_, index) => ({ traceId: `seed-${index}`, deskCode: index,
    guestId: customer.id, guestName: customer.name, foodTag: customer.positiveTags[0], beverageTag: customer.beverageTags[0], fund: 10000 + index }));
  return payload;
}
const set = list => [...new Set(list)].sort(); let nativeTargets = 0;
function validate(input, result) {
  for (const row of result.normalOrderDetailPlans) {
    if (!row.usesSpecialExecution) continue;
    const key = `${row.order.orderKey}|lifecycle:${row.order.orderLifecycleSequence}`;
    const target = result.normalExecutionTargets.find(x => x.orderKey === key)?.target;
    assert.ok(target, '有特殊执行详情的未评价订单必须有同一生命周期执行目标');
    assert.equal(target.matchFoodId, row.order.foodId); assert.equal(target.matchBeverageId, row.order.beverageId);
    assert.equal(target.foodId, row.executionFood.foodId); assert.equal(target.beverageId, row.executionBeverage.beverageId);
    if (input.specialBusiness?.challengeType !== 'Story_WackyCookingCompetition' || input.specialBusiness.phase !== 'Phase 1') continue;
    const food = row.executionFood, beverage = row.executionBeverage;
    const expectedFood = expectedFoodTags({ recipe: food.recipe, extraIngredients: food.extraIngredients,
      ...input.runtime, tagPriorityRules: input.data.tagPriorityRules });
    const expectedBeverage = expectedBeverageTags({ beverage: beverage.beverage, ...input.runtime });
    assert.deepStrictEqual(set(food.activeTags), set(expectedFood.activeTags));
    assert.deepStrictEqual(set(beverage.activeTags), set(expectedBeverage.activeTags));
    const customer = input.data.normalCustomers.find(x => x.id === row.order.guestId);
    const foodLikes = set([...(customer?.positiveTags ?? []), ...(row.order.foodPreferenceTags ?? [])]);
    const drinkLikes = set([...(customer?.beverageTags ?? []), ...(row.order.beveragePreferenceTags ?? [])]);
    // 原生第一阶段不计料理“流行喜爱”；其余喜好按有效标签交集，至少3才允许推进。
    const score = expectedFood.activeTags.filter(x => x !== '流行喜爱' && foodLikes.includes(x)).length
      + expectedBeverage.activeTags.filter(x => drinkLikes.includes(x)).length;
    assert.ok(score >= 3, `原生第一阶段喜好不足: ${row.order.guestName}/${score}`);
    assert.ok(input.runtime.availableRecipeIds.includes(food.foodId));
    assert.ok(input.runtime.availableBeverageIds.includes(beverage.beverageId));
    assert.ok(food.extraIngredients.length + food.recipe.ingredients.length <= 5);
    for (const ingredient of food.extraIngredients) assert.ok(input.runtime.availableIngredientIds.includes(ingredient.id));
    if (input.specialBusiness.foodTargetTags.length)
      assert.ok(input.specialBusiness.foodTargetTags.some(tag => expectedFood.activeTags.includes(tag)));
    nativeTargets++;
  }
}
const scenarios = []; const add = (label, mutate = () => {}) => { const args = basis(); mutate(args); scenarios.push({ label, args }); };
add('cold'); add('hot');
add('observations', x => { x.normalOrders.forEach(o => { o.lastSeenAtUtc = 'later'; }); x.specialBusiness.targetValue = 18; });
add('ingredient99-to98', x => { for (const id in x.runtime.ownedIngredientQty) x.runtime.ownedIngredientQty[id] = 98; });
add('beverage99-to98', x => { for (const id in x.runtime.ownedBeverageQty) x.runtime.ownedBeverageQty[id] = 98; });
add('new-order-same-preferences', x => { x.normalOrders.forEach((o, i) => { o.traceId = `N-new-${i}`; o.orderLifecycleSequence += 100; o.foodId = data.recipes[(i + 8) % data.recipes.length].id; o.beverageId = data.beverages[1].id; }); });
// 后续场景验证真实失效轴，不要求全部产生方案；每个已有方案仍检查原生资格。
add('ingredient-low4', x => { for (const id in x.runtime.ownedIngredientQty) x.runtime.ownedIngredientQty[id] = 4; });
add('no-ingredients', x => { x.runtime.availableIngredientIds = []; for (const id in x.runtime.ownedIngredientQty) x.runtime.ownedIngredientQty[id] = 0; });
add('no-beverages', x => { x.runtime.availableBeverageIds = []; for (const id in x.runtime.ownedBeverageQty) x.runtime.ownedBeverageQty[id] = 0; });
add('target-tag', x => { x.specialBusiness.foodTargetTags = ['鲜']; });
add('countdown-blocked', x => { x.specialBusiness.foodTargetTags = ['鲜']; x.specialBusiness.targetTagTimeProgress = 0.01; });
add('dynamic-popularity', x => { Object.assign(x.runtime, { popularFoodTags: ['肉', '甜'], popularHateFoodTags: ['肉'], popularBeverageTags: ['高酒精', '可加冰'], popularHateBeverageTags: ['苦'] }); });
add('popularity-unavailable', x => { x.runtime.popularityTagsAvailable = false; });
add('ordinary-night', x => { x.specialBusiness = null; });
add('wacky-phase2', x => { x.specialBusiness.phase = 'Phase 2'; });
add('wacky-phase3', x => { x.specialBusiness.phase = 'Phase 3'; x.specialBusiness.foodTargetTags = ['鲜']; });
add('yuyuko-retry', x => { x.specialBusiness.challengeType = 'Challenge_Yuyuko'; });
add('yuuma', x => { x.specialBusiness.challengeType = 'Story_BloodPondHell'; });
for (let offset = 0; offset < data.normalCustomers.length; offset += 8)
  scenarios.push({ label: `all-normal-customers-${offset}`, args: basis(data.normalCustomers.slice(offset, offset + 8)) });
const metadata = { catalogSha256: hash(readFileSync(catalogArg)), counts: Object.fromEntries(['recipes', 'ingredients', 'beverages', 'normalCustomers'].map(k => [k, data[k].length])),
  assemblies: Object.fromEntries([['old', oldArg], ['new', newArg]].map(([name, file]) => [name, { host: resolve(file), businessSha256: hash(readFileSync(join(dirname(resolve(file)), 'MystiaStewardCompanion.Business.dll'))) }])),
  boundary: '真实完整目录；构造的库存、订单和特殊阶段。旧新版指本次积单修复前后，非最早算法重构前后；不代表Unity实机结算或FPS。' };
save('identity.json', metadata); zip('inputs.json.gz', scenarios);
const measurements = []; const references = new Map();
for (const [version, file] of [['old', oldArg], ['new', newArg]]) {
  const host = new Host(file);
  try {
    const seeded = await host.call(seed());
    assert.equal(seeded.result.recommendations.length, 32);
    assert.ok(seeded.cacheEntries > 0 && seeded.cacheEntries <= 32 && seeded.cacheBytes <= 32 * 1024 * 1024);
    // 完整目录投影可能先触及字节上限；精确32条的容量红绿由自包含宿主回归单独验证。
    save(`${version}-seed.json`, { cacheEntries: seeded.cacheEntries, cacheBytes: seeded.cacheBytes });
    for (let index = 0; index < scenarios.length; index++) {
      const { label, args } = scenarios[index]; const output = await host.call(args);
      validate(args, output.result);
      if (version === 'old') references.set(label, output.result);
      else assert.deepStrictEqual(output.result, references.get(label), `${label}: 修复前后完整结果不同`);
      if (index < 6) assert.equal(output.result.normalExecutionTargets.filter(x => x.target).length, 8, `${label}: 八笔订单必须有解`);
      zip(`${version}-${String(index).padStart(2, '0')}.json.gz`, output.result);
      const { result, ...metrics } = output; measurements.push({ version, label, ...metrics }); save('metrics.json', measurements);
      console.log(`${version} ${label}: ${output.elapsedMs.toFixed(1)}ms, ${output.allocatedBytes}B`);
    }
  } finally { await host.close(); }
}
// 三轮正式时序测量，每轮重启并真实填满缓存，交替先后顺序；保留每轮完整结果。
// 冷算、热算、观察进度、食材等价变化、精确酒水变化及新身份，均使用上述同一批输入。
const benchmark = [];
for (let round = 0; round < 3; round++) {
  for (const [version, file] of (round % 2 ? [['new', newArg], ['old', oldArg]] : [['old', oldArg], ['new', newArg]])) {
    const host = new Host(file);
    try {
      const seeded = await host.call(seed());
      assert.equal(seeded.result.recommendations.length, 32);
      assert.ok(seeded.cacheEntries > 0 && seeded.cacheEntries <= 32 && seeded.cacheBytes <= 32 * 1024 * 1024);
      for (const { label, args } of scenarios.slice(0, 6)) {
        const output = await host.call(args); assert.deepStrictEqual(output.result, references.get(label));
        zip(`round${round}-${version}-${label}.json.gz`, output.result);
        const { result, ...metrics } = output; benchmark.push({ round, version, label, inputSha256: hash(JSON.stringify(args)), ...metrics });
        save('benchmark.json', benchmark);
      }
    } finally { await host.close(); }
    console.log(`benchmark round ${round + 1} ${version} complete`);
  }
}
const median = rows => [...rows].sort((a, b) => a - b)[Math.floor(rows.length / 2)];
const summary = scenarios.slice(0, 6).map(({ label }) => ({ label, ...Object.fromEntries(['old', 'new'].map(version => {
  const rows = benchmark.filter(x => x.label === label && x.version === version);
  return [version, { medianMs: median(rows.map(x => x.elapsedMs)), minMs: Math.min(...rows.map(x => x.elapsedMs)), maxMs: Math.max(...rows.map(x => x.elapsedMs)),
    medianAllocatedBytes: median(rows.map(x => x.allocatedBytes)) }];
})) }));
save('complete.json', { ...metadata, fullComparisons: scenarios.length, nativeTargetsChecked: nativeTargets,
  benchmarkComparisons: benchmark.length, summary });
console.log(`PASS ${scenarios.length} full-output comparisons; ${nativeTargets} native Phase1 targets; ${benchmark.length} serial measurements.`);
