import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { resolve, join, dirname } from 'node:path';
import { createInterface } from 'node:readline';
import { gzipSync } from 'node:zlib';
import { expectedFoodTags, expectedBeverageTags } from './dynamic-native-oracle.mjs';

// 怪诞第三阶段完整目录差分与串行时序测量。两版收到逐字相同的完整输入，不截短目录，
// 不以空结果代替正确性证明。完整输入、完整输出和逐次指标分别归档，目录存在即拒绝覆盖。
// 用法：node wacky-phase3.mjs <完整目录JSON> <日志字段JSON> <旧宿主DLL> <新宿主DLL> <新证据目录>
// 本脚本只运行纯业务宿主，不启动游戏或修改配置。真实日志缺失的酒水、库存、预算、
// 剩余次数及等级映射明确构造；它不是当前存档的完整回放，也不测Unity帧率或原生结算。
const [catalogArg, demandsArg, oldArg, newArg, evidenceArg] = process.argv.slice(2);
assert.ok(evidenceArg, '缺少完整目录、日志字段、旧新宿主或新证据目录');
const evidence = resolve(evidenceArg);
assert.ok(!existsSync(evidence), '证据目录已存在，拒绝覆盖');
const clone = value => structuredClone(value);
const hash = value => createHash('sha256').update(value).digest('hex');
const catalogBytes = readFileSync(resolve(catalogArg));
const demandBytes = readFileSync(resolve(demandsArg));
const data = JSON.parse(catalogBytes.toString('utf8').replace(/^\uFEFF/, ''));
const actual = JSON.parse(demandBytes.toString('utf8').replace(/^\uFEFF/, ''));
const counts = Object.fromEntries(['recipes', 'ingredients', 'beverages', 'normalCustomers'].map(key => [key, data[key].length]));
assert.deepStrictEqual(counts, { recipes: 163, ingredients: 61, beverages: 46, normalCustomers: 46 }, '必须使用本轮完整163目录');
assert.equal(data.source, 'runtime');
assert.deepStrictEqual(actual.orders.map(x => x.traceId), Array.from({ length: 8 }, (_, i) => `N-${String(i + 24).padStart(4, '0')}`));
const revealed = actual.revealTimeline.find(x => x.wackyKoishiFoodPreferenceTags.length && x.wackyKoishiBeveragePreferenceTags.length);
assert.ok(revealed, '缺少日志中明确揭示的本体偏好');
const recipe = id => data.recipes.findLast(x => x.id === id);
const beverage = id => data.beverages.find(x => x.id === id);
const koishi = data.rareCustomers.find(x => x.id === 2006);
assert.ok(koishi && beverage(24), '缺少日志中的本体/牛奶目录项');
const quantities = rows => Object.fromEntries(rows.map(row => [row.id, 99]));
const set = rows => [...new Set(rows)].sort();
const names = ['煮锅', '烧烤架', '油锅', '蒸锅', '料理台', '料理台', '料理台', '料理台'];
const types = [1, 2, 3, 4, 5, 5, 5, 5];
const save = (name, value) => writeFileSync(join(evidence, name), JSON.stringify(value, null, 2) + '\n');
const zip = (name, value) => writeFileSync(join(evidence, name), gzipSync(JSON.stringify(value)));

/** 单进程只保留一个待应答请求；退出、超时及非JSON输出都失败，不吞掉宿主错误。 */
class Host {
  constructor(file) {
    this.pending = null; this.stderr = ''; this.protocolError = null; this.exited = false;
    this.process = spawn('dotnet', [resolve(file)], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', chunk => { this.stderr = (this.stderr + chunk).slice(-8192); });
    this.process.stdin.on('error', error => this.fail(error));
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending;
      if (!pending) { this.protocolError = new Error('宿主输出了没有对应请求的行'); return; }
      this.pending = null; clearTimeout(pending.timer);
      try { const value = JSON.parse(line); assert.equal(value.ok, true, value.error); pending.resolve(value); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => { this.protocolError = error; this.fail(error); });
    this.process.on('exit', code => {
      this.exited = true;
      this.fail(new Error(`宿主提前退出 ${code}: ${this.stderr}`));
    });
  }
  fail(error) {
    if (!this.pending) return;
    const pending = this.pending; this.pending = null; clearTimeout(pending.timer); pending.reject(error);
  }
  call(args) {
    assert.equal(this.pending, null); assert.equal(this.protocolError, null); assert.equal(this.exited, false);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.fail(new Error('完整目录单请求超过5分钟')); this.process.kill(); }, 300000);
      this.pending = { resolve, reject, timer };
      this.process.stdin.write(JSON.stringify({ operation: 'orders-cached', args }) + '\n');
    });
  }
  close() {
    if (this.exited) return Promise.resolve();
    const done = new Promise(resolve => this.process.once('exit', resolve));
    this.process.stdin.end(); return done;
  }
}

/** 保留日志原料理与桌号。缺失的七杯原酒水构造为牛奶，名字由目录补齐并在身份清单标注。 */
function loggedOrders() {
  return actual.orders.map((source, index) => {
    const food = recipe(source.matchFoodId), drink = beverage(source.matchBeverageId ?? 24);
    assert.ok(food && drink, `原编号必须在完整目录中: ${source.traceId}`);
    return { traceId: source.traceId, orderKey: source.orderKey, orderLifecycleSequence: 1000 + index,
      deskCode: source.deskCode, guestId: source.guestId, guestName: source.guestName ?? koishi.name,
      foodId: food.id, foodName: food.name, beverageId: drink.id, beverageName: drink.name,
      firstSeenAtUtc: '2026-11-07T08:47:51Z', lastSeenAtUtc: '2026-11-07T08:47:54Z',
      specialBusinessRole: source.specialBusinessRole, fund: 1000, remainingOrderCount: 4,
      hasEvaluated: false, hasServedFood: false, hasServedBeverage: false };
  });
}

/** 完整目录及全部资源可用；物理锅采用日志里的8锅类型，精确对象身份为离线构造。 */
function basis(kind) {
  const normalOrders = loggedOrders();
  const specialBusiness = { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
    phase: 'Phase3', foodTargetTags: clone(revealed.foodTargetTags), beverageTargetTags: [], targetTagTimeProgress: 1,
    wackyKoishiRulesAvailable: true, wackyKoishiShieldBroken: false,
    wackyKoishiFoodPreferenceTags: clone(revealed.wackyKoishiFoodPreferenceTags),
    wackyKoishiFoodHateTags: clone(revealed.wackyKoishiFoodHateTags),
    wackyKoishiBeveragePreferenceTags: clone(revealed.wackyKoishiBeveragePreferenceTags),
    // 日志没有输出等级伤害表：这是显式构造的合法表，不冒充本次原生对象采集值。
    wackyKoishiLevelToDamage: { 0: 0, 1: 1, 2: 2, 3: 3, 4: 4, 5: 5 }, currentValue: 0, maxValue: 20 };
  if (kind === 'exact') {
    normalOrders.forEach(order => { order.specialBusinessRole = 'wacky-target-order'; });
    // 鲜是构造的正例目标；保持8笔日志料理ID，其中麻婆豆腐禁止果味，酸目标不保证有解。
    specialBusiness.foodTargetTags = ['鲜'];
  } else if (kind === 'shield' || kind === 'broken') {
    normalOrders.splice(0, 7);
    specialBusiness.wackyKoishiShieldBroken = kind === 'broken';
  }
  return { data, dataSignature: 'actual163-wacky-phase3-20261107', orders: [], normalOrders, specialBusiness,
    runtime: { availableRecipeIds: data.recipes.map(x => x.id), availableIngredientIds: data.ingredients.map(x => x.id),
      availableBeverageIds: data.beverages.map(x => x.id), ownedIngredientQty: quantities(data.ingredients),
      ownedBeverageQty: quantities(data.beverages), placedCookerTypeIds: [1, 2, 3, 4, 5],
      placedCookers: names.map((name, index) => ({ controllerIndex: index, controllerIdentity: `offline-cooker-${index}`,
        gridPosition: { x: index, y: 0, z: 0 }, name, typeIds: [types[index]], typeNames: [name],
        automationAvailable: true, automationAvailability: 'StrictIdle', couldOpen: true, challengeLocked: false })),
      placedCookerSnapshotComplete: true, placedCookerControllerCount: 8, placedCookerEmptyControllerCount: 0,
      placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0, popularityTagsAvailable: true,
      popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [], famousShopEnabled: false },
    preferences: { filterMissingCookers: true, recipeVariantLimitPerBase: 3, recommendationBudgetPolicy: 'block',
      recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } },
    favorites: {}, customRecipes: {}, activeRareGuests: [], specialBusinessRejectedRecipeKeys: [],
    includeNormalOrderDetails: true, includeNormalExecutionTargets: true, usage: 'display' };
}
const scenarios = [];
function add(kind, label, mutate = () => {}, expectation = {}) {
  const args = basis(kind); mutate(args); scenarios.push({ label, kind, args, expectation });
}
const first = args => args.normalOrders[0];
const rebind = (order, foodId, beverageId, index = 0) => {
  Object.assign(order, { traceId: `N-new-${index}`, orderKey: `ptr:offline-next-${index}`, orderLifecycleSequence: 2000 + index,
    deskCode: index, foodId, foodName: recipe(foodId).name, beverageId, beverageName: beverage(beverageId).name });
};
const zeroIngredients = args => {
  args.runtime.availableIngredientIds = [];
  Object.keys(args.runtime.ownedIngredientQty).forEach(id => { args.runtime.ownedIngredientQty[id] = 0; });
};
const zeroBeverages = args => {
  args.runtime.availableBeverageIds = [];
  Object.keys(args.runtime.ownedBeverageQty).forEach(id => { args.runtime.ownedBeverageQty[id] = 0; });
};
const observe = args => {
  args.normalOrders.forEach(order => { order.lastSeenAtUtc = '2026-11-07T08:47:55Z'; });
  Object.assign(args.specialBusiness, { source: 'offline-later-HUD-observation', changeVersion: 19000, targetTagTimeProgress: 0.8 });
};
const lowIngredients = args => Object.keys(args.runtime.ownedIngredientQty).forEach(id => { args.runtime.ownedIngredientQty[id] = 4; });
add('mixed', 'logged-eight-mixed-with-explicit-gap-filling', () => {}, { minTargets: 1 });
add('exact', 'exact-eight-positive', () => {}, { targets: 8 });
add('exact', 'exact-target-acid', x => { x.specialBusiness.foodTargetTags = ['酸']; }, { minTargets: 1 });
add('exact', 'exact-target-unavailable', x => { x.specialBusiness.foodTargetTags = []; }, { targets: 0 });
add('exact', 'exact-countdown-blocked', x => { x.specialBusiness.targetTagTimeProgress = 0.01; }, { targets: 0 });
add('exact', 'exact-phase-two-blocked', x => { x.specialBusiness.phase = 'Phase2'; }, { targets: 0 });
add('exact', 'exact-new-originals-and-lifecycles', x => {
  const ids = x.normalOrders.map(o => o.foodId);
  x.normalOrders.forEach((order, index) => rebind(order, ids[(index + 1) % ids.length], 21, index));
}, { targets: 8 });
add('exact', 'exact-ingredient-pressure-four', lowIngredients, { targets: 8 });
add('exact', 'exact-no-ingredients', zeroIngredients, { targets: 0 });
add('exact', 'exact-no-beverages', zeroBeverages, { targets: 0 });
add('shield', 'shield-revealed-positive', () => {}, { targets: 1 });
add('shield', 'shield-observation-changed', observe, { targets: 1 });
add('shield', 'shield-countdown-irrelevant', x => { x.specialBusiness.targetTagTimeProgress = 0.01; }, { targets: 1 });
add('shield', 'shield-revealed-likes-changed', x => { x.specialBusiness.wackyKoishiFoodPreferenceTags = ['昂贵', '果味', '甜']; }, { targets: 1 });
add('shield', 'shield-revealed-hates-changed', x => { x.specialBusiness.wackyKoishiFoodHateTags.push('海味'); }, { targets: 1 });
add('shield', 'shield-all-beverage-tags', x => { x.specialBusiness.wackyKoishiBeveragePreferenceTags = ['低酒精', '气泡']; }, { targets: 1 });
add('shield', 'shield-clues-unavailable', x => { x.specialBusiness.wackyKoishiFoodPreferenceTags = []; }, { targets: 0 });
add('shield', 'shield-rules-unavailable', x => { x.specialBusiness.wackyKoishiRulesAvailable = false; }, { targets: 0 });
add('shield', 'shield-damage-table-unavailable', x => { x.specialBusiness.wackyKoishiLevelToDamage = {}; }, { targets: 0 });
add('shield', 'shield-original-ids-rebound', x => rebind(first(x), 15, 21), { targets: 1 });
add('broken', 'broken-originals-positive', () => {}, { targets: 1 });
add('broken', 'broken-budget-thirty', x => { first(x).fund = 30; }, { targets: 1 });
add('broken', 'broken-last-remaining-order', x => { first(x).remainingOrderCount = 0; }, { targets: 1 });
add('broken', 'broken-progress-seventeen', x => { x.specialBusiness.currentValue = 17; }, { targets: 1 });
add('broken', 'broken-damage-table-changed', x => { x.specialBusiness.wackyKoishiLevelToDamage[3] = 9; }, { targets: 1 });
add('broken', 'broken-required-level-missing', x => { delete x.specialBusiness.wackyKoishiLevelToDamage[2]; }, { targets: 0 });
add('broken', 'broken-new-originals-and-lifecycle', x => rebind(first(x), 15, 21), { targets: 1 });
add('broken', 'broken-ingredient-pressure-four', lowIngredients, { targets: 1 });
add('broken', 'broken-no-beverages', zeroBeverages, { targets: 0 });
add('broken', 'broken-popularity-unavailable', x => { x.runtime.popularityTagsAvailable = false; }, { targets: 0 });
assert.equal(scenarios.length, 30);

// 完整规则合法性独立于被测选择器：有效标签使用既有原生模型重算，再检查原始ID、
// 目标Tag、揭示净喜好/全部酒水标签、映射等级覆盖及制作资源，不复制生产评分排序。
const validation = { outputs: 0, targets: 0, exact: 0, shield: 0, broken: 0, blockedOutputs: 0 };
function validate(input, output, expectation, label) {
  assert.ok(output.cacheEntries <= 32 && output.cacheBytes <= 32 * 1024 * 1024, `${label}: 缓存总容量`);
  const result = output.result, targets = result.normalExecutionTargets.filter(x => x.target);
  assert.equal(result.normalOrderDetailPlans.length, input.normalOrders.length, `${label}: 完整订单详情`);
  if (expectation.targets != null) assert.equal(targets.length, expectation.targets, `${label}: 可执行目标数`);
  if (expectation.minTargets != null) assert.ok(targets.length >= expectation.minTargets, `${label}: 必须存在正例`);
  let checked = 0;
  for (const row of result.normalOrderDetailPlans) {
    const order = input.normalOrders.find(x => x.traceId === row.order.traceId);
    assert.ok(order, `${label}: 不得混入旧生命周期订单`);
    assert.deepStrictEqual(row.order, order, `${label}: 展示订单完整绑定`);
    const execution = result.normalExecutionTargets.find(x => x.orderKey === `${order.orderKey}|lifecycle:${order.orderLifecycleSequence}`);
    assert.ok(execution, `${label}: 每单均须有当前生命周期选择结果`);
    assert.equal(row.usesSpecialExecution, execution.target != null);
    if (!execution.target) continue;
    const target = execution.target, food = row.executionFood, drink = row.executionBeverage;
    assert.equal(target.matchFoodId, order.foodId); assert.equal(target.matchBeverageId, order.beverageId);
    assert.equal(target.specialTargetGeneration, 0, `${label}: 缓存不授予现帧执行许可`);
    assert.equal(target.foodId, food.foodId); assert.equal(target.beverageId, drink.beverageId);
    assert.equal(target.recipeId, food.recipe.recipeId);
    const foodTags = expectedFoodTags({ recipe: food.recipe, extraIngredients: food.extraIngredients,
      ...input.runtime, tagPriorityRules: input.data.tagPriorityRules }).activeTags;
    const drinkTags = expectedBeverageTags({ beverage: drink.beverage, ...input.runtime }).activeTags;
    assert.deepStrictEqual(set(food.activeTags), set(foodTags)); assert.deepStrictEqual(set(target.foodTags), set(foodTags));
    assert.deepStrictEqual(set(drink.activeTags), set(drinkTags)); assert.deepStrictEqual(set(target.beverageTags), set(drinkTags));
    assert.ok(input.runtime.availableRecipeIds.includes(food.foodId));
    assert.ok(input.runtime.availableBeverageIds.includes(drink.beverageId));
    assert.ok(input.runtime.ownedBeverageQty[drink.beverageId] === -1 || input.runtime.ownedBeverageQty[drink.beverageId] >= 1);
    assert.ok(food.extraIngredients.length + food.recipe.ingredients.length <= 5);
    const base = food.recipe.ingredients.map(name => input.data.ingredients.findLast(x => x.name === name));
    assert.ok(base.every(Boolean));
    const materialCounts = new Map();
    for (const ingredient of [...base, ...food.extraIngredients]) {
      assert.ok(input.runtime.availableIngredientIds.includes(ingredient.id));
      materialCounts.set(ingredient.id, (materialCounts.get(ingredient.id) ?? 0) + 1);
    }
    for (const [id, required] of materialCounts) assert.ok(input.runtime.ownedIngredientQty[id] === -1 || input.runtime.ownedIngredientQty[id] >= required);
    for (const ingredient of food.extraIngredients) {
      assert.ok(!base.some(x => x.id === ingredient.id));
      assert.ok(!ingredient.tags.some(tag => food.recipe.negativeTags.includes(tag)), `${label}: 配方禁止的加料标签`);
    }
    const special = input.specialBusiness, boss = order.specialBusinessRole === 'wacky-koishi-boss';
    if (boss) {
      assert.equal(special.wackyKoishiRulesAvailable, true);
      const table = special.wackyKoishiLevelToDamage;
      assert.ok(Object.keys(table).length > 0 && Object.entries(table).every(([level, damage]) =>
        /^(0|[1-9]\d*)$/.test(level) && Number.isInteger(damage) && damage >= 0 && damage <= 100000));
      if (!special.wackyKoishiShieldBroken) {
        const likes = set(special.wackyKoishiFoodPreferenceTags), hates = set(special.wackyKoishiFoodHateTags), drinks = set(special.wackyKoishiBeveragePreferenceTags);
        assert.ok(likes.length && drinks.length);
        const net = likes.filter(tag => foodTags.includes(tag)).length - hates.filter(tag => foodTags.includes(tag)).length;
        assert.ok(net >= likes.length - 1, `${label}: 料理净喜好必须达到揭示阈值`);
        assert.ok(drinks.every(tag => drinkTags.includes(tag)), `${label}: 酒水必须覆盖全部揭示标签`);
        validation.shield++;
      } else {
        assert.equal(food.foodId, order.foodId); assert.equal(drink.beverageId, order.beverageId);
        assert.ok(Number.isInteger(food.recipe.level) && Number.isInteger(drink.beverage.level));
        assert.ok(Object.hasOwn(table, food.recipe.level) && Object.hasOwn(table, drink.beverage.level), `${label}: 原生伤害表必须覆盖两个等级`);
        validation.broken++;
      }
    } else {
      assert.equal(special.phase, 'Phase3');
      assert.equal(food.foodId, order.foodId); assert.equal(drink.beverageId, order.beverageId);
      assert.ok(special.foodTargetTags.length > 0 && special.foodTargetTags.some(tag => foodTags.includes(tag)), `${label}: 随从原ID且目标Tag命中`);
      assert.ok(special.targetTagTimeProgress == null || special.targetTagTimeProgress >= 0.35);
      validation.exact++;
    }
    checked++; validation.targets++;
  }
  assert.equal(checked, targets.length, `${label}: 所有执行目标均经独立校验`);
  validation.outputs++; if (!checked) validation.blockedOutputs++;
}

const benchmarkInputs = ['exact', 'shield', 'broken'].flatMap(kind => {
  const cold = basis(kind), hot = clone(cold), observation = clone(cold), sent = clone(cold);
  observe(observation);
  // 送酒变化准确扣减酒水库存；不修改available集合，也不把精确库存变成近似区间。
  Object.keys(sent.runtime.ownedBeverageQty).forEach(id => { sent.runtime.ownedBeverageQty[id] = 98; });
  return [['cold', cold], ['hot', hot], ['observation', observation], ['beverage99-to98', sent]].map(([state, args]) =>
    ({ label: `${kind}-${state}`, kind, state, args, expectation: { targets: kind === 'exact' ? 8 : 1 } }));
});
const metadata = { catalogSha256: hash(catalogBytes), demandSha256: hash(demandBytes), counts,
  assemblies: Object.fromEntries([['old', oldArg], ['new', newArg]].map(([name, file]) => [name,
    { host: resolve(file), hostSha256: hash(readFileSync(resolve(file))), businessSha256: hash(readFileSync(join(dirname(resolve(file)), 'MystiaStewardCompanion.Business.dll'))) }])),
  constructions: { originalBeverageWhenMissing: 24, ingredientQuantity: 99, beverageQuantity: 99, budget: 1000, remainingOrderCount: 4,
    levelToDamage: basis('shield').specialBusiness.wackyKoishiLevelToDamage,
    note: '八单原料理/桌号/角色/本体原酒水和揭示偏好来自日志。七杯缺失原酒水、名字目录补齐、生命周期、预算、次数、等级表、流行空集与库存均显式构造。exact核心将八单均改为随从并设置鲜目标，是正例负载，不称实际八随从。' },
  boundary: '旧版=上轮已部署1FEF业务宿主，新版=本轮未提交工作树；完整163目录输入，严格完整输出比较及独立原生条件校验；纯CLR串行计时不含传输/归档，不等同Unity帧率。冷测每负载每轮新进程，包含该进程首次求解/JIT。' };
mkdirSync(evidence, { recursive: true });
save('identity.json', metadata);
zip('correctness-inputs.json.gz', scenarios);
zip('benchmark-inputs.json.gz', benchmarkInputs);
const references = new Map(), correctness = [], benchmark = [], benchmarkReferences = new Map();
try {
  for (const [version, file] of [['old', oldArg], ['new', newArg]]) {
    const host = new Host(file);
    try {
      for (const [index, test] of scenarios.entries()) {
        const inputSha256 = hash(JSON.stringify(test.args));
        const output = await host.call(test.args);
        validate(test.args, output, test.expectation, `${version}/${test.label}`);
        if (version === 'old') references.set(test.label, output.result);
        else assert.deepStrictEqual(output.result, references.get(test.label), `${test.label}: 旧新完整输出不一致`);
        zip(`correctness-${version}-${String(index).padStart(2, '0')}.json.gz`, output.result);
        const { result, ...metrics } = output;
        correctness.push({ version, label: test.label, inputSha256, outputSha256: hash(JSON.stringify(result)), ...metrics });
        save('correctness-metrics.json', correctness);
      }
    } finally { await host.close(); }
    console.log(`correctness ${version}: ${scenarios.length} complete outputs`);
  }
  // 每个核心负载重启独立宿主，依次冷、热、观察变化、送酒变化；不同轮次交替版本先后。
  // 72次调用完全串行，正式执行应由主任务确保其他构建/测量进程已停止。
  for (let round = 0; round < 3; round++) for (const [kindIndex, kind] of ['exact', 'shield', 'broken'].entries()) {
    const versions = (round + kindIndex) % 2 ? [['new', newArg], ['old', oldArg]] : [['old', oldArg], ['new', newArg]];
    for (const [version, file] of versions) {
      const host = new Host(file);
      try {
        for (const test of benchmarkInputs.filter(x => x.kind === kind)) {
          const inputSha256 = hash(JSON.stringify(test.args));
          const output = await host.call(test.args);
          validate(test.args, output, test.expectation, `round${round}/${version}/${test.label}`);
          const previous = benchmarkReferences.get(test.label);
          if (previous) {
            assert.equal(inputSha256, previous.inputSha256, `${test.label}: 所有轮次及版本输入必须完全相同`);
            assert.deepStrictEqual(output.result, previous.result, `${test.label}: 各版本/轮次完整输出`);
          } else benchmarkReferences.set(test.label, { inputSha256, result: output.result });
          zip(`round${round}-${version}-${test.label}.json.gz`, output.result);
          const { result, ...metrics } = output;
          benchmark.push({ round, version, kind, state: test.state, label: test.label, inputSha256,
            outputSha256: hash(JSON.stringify(result)), ...metrics });
          save('benchmark.json', benchmark);
        }
      } finally { await host.close(); }
    }
    console.log(`benchmark round ${round + 1} ${kind} complete`);
  }
  const median = rows => [...rows].sort((a, b) => a - b)[Math.floor(rows.length / 2)];
  const summary = benchmarkInputs.map(({ label }) => ({ label, ...Object.fromEntries(['old', 'new'].map(version => {
    const rows = benchmark.filter(x => x.label === label && x.version === version); assert.equal(rows.length, 3);
    return [version, { medianMs: median(rows.map(x => x.elapsedMs)), minMs: Math.min(...rows.map(x => x.elapsedMs)),
      maxMs: Math.max(...rows.map(x => x.elapsedMs)), medianAllocatedBytes: median(rows.map(x => x.allocatedBytes)) }];
  })) }));
  assert.equal(benchmark.length, 72);
  save('complete.json', { ...metadata, passed: true, correctnessComparisons: scenarios.length,
    benchmarkMeasurements: benchmark.length, validation, summary });
  console.log(`PASS ${scenarios.length} strict full-output comparisons; ${benchmark.length} serial measurements; ${validation.targets} independently validated targets.`);
} catch (error) {
  save('failed.json', { passed: false, message: String(error.message), correctnessCompleted: correctness.length, benchmarkCompleted: benchmark.length });
  throw error;
}
