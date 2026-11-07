import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync, existsSync } from 'node:fs';
import { resolve, join } from 'node:path';
import { createInterface } from 'node:readline';
import { gzipSync, gunzipSync } from 'node:zlib';
import { compareOrdinary } from './compare-results.mjs';
import { dynamicContexts } from './dynamic-native-oracle.mjs';

// 完整目录只从调用者给出的离线证据读取，绝不访问游戏进程、用户配置或网络。
// 真实的是物品/客人目录；全解锁、固定库存、订单及特殊阶段是明确构造的可重复场景。
const [command, evidenceArg, hostArg, runName = 'baseline', suiteName = 'fixtures'] = process.argv.slice(2);
assert.ok(['prepare', 'prepare-enhanced', 'prepare-impacted', 'prepare-special', 'prepare-dynamic', 'run', 'compare', 'benchmark'].includes(command), '用法：node audit.mjs prepare|prepare-enhanced|prepare-impacted|prepare-special|prepare-dynamic|run|compare <证据目录> <宿主DLL> [运行名] [套件]；benchmark <证据目录> <旧宿主DLL> <新宿主DLL> [输出名]');
const evidence = resolve(evidenceArg);
const hash = text => createHash('sha256').update(text).digest('hex');
const save = (path, value) => writeFileSync(path, JSON.stringify(value, null, 2) + '\n');
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const clone = value => structuredClone(value);
mkdirSync(evidence, { recursive: true });

/** 单一顺序通道避免把多个冷算相互争用的耗时误写成前后性能变化。 */
class Host {
  constructor(path) {
    this.pending = null; this.errors = '';
    this.process = spawn('dotnet', [resolve(path)], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', text => { this.errors += text; });
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending; this.pending = null;
      if (!pending) return;
      clearTimeout(pending.timer);
      try { const result = JSON.parse(line); assert.equal(result.ok, true, result.error); pending.resolve(result); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => this.pending?.reject(error));
    this.process.on('exit', code => {
      if (this.pending) { clearTimeout(this.pending.timer); this.pending.reject(new Error(`审计宿主提前退出 ${code}: ${this.errors}`)); this.pending = null; }
    });
  }
  call(operation, args) {
    assert.equal(this.pending, null, '同一宿主不并发提交测量');
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.process.kill(); reject(new Error('单场景求解超过五分钟，停止并保留已完成证据。')); }, 300_000);
      this.pending = { resolve, reject, timer };
      this.process.stdin.write(JSON.stringify({ operation, args }) + '\n');
    });
  }
  close() {
    if (this.process.exitCode != null) return Promise.resolve();
    const stopped = new Promise(resolve => this.process.once('exit', resolve));
    this.process.stdin.end(); return stopped;
  }
}

const cookerNames = ['煮锅', '烧烤架', '油锅', '蒸锅', '料理台'];
function runtimeFor(data) {
  return {
    availableRecipeIds: data.recipes.map(x => x.id), availableIngredientIds: data.ingredients.map(x => x.id),
    availableBeverageIds: data.beverages.map(x => x.id),
    ownedIngredientQty: Object.fromEntries(data.ingredients.map(x => [x.id, 20])),
    ownedBeverageQty: Object.fromEntries(data.beverages.map(x => [x.id, 20])),
    placedCookerTypeIds: [1, 2, 3, 4, 5], placedCookers: cookerNames.map((name, index) => ({
      controllerIndex: index, controllerIdentity: `audit-cooker-${index}`, gridPosition: { x: index, y: 0, z: 0 },
      name, typeIds: [index + 1], typeNames: [name], challengeLocked: false, couldOpen: true,
      automationAvailable: true, automationAvailability: 'StrictIdle', automationAvailabilityDiagnostic: '', source: 'offline-audit',
    })), placedCookerSnapshotComplete: true, placedCookerControllerCount: 5,
    placedCookerEmptyControllerCount: 0, placedCookerLockedControllerCount: 0, placedCookerReadFailureCount: 0,
    popularFoodTag: null, popularHateFoodTag: null, famousShopEnabled: false, storedDarkCuisineCount: 0,
  };
}
function rareOrder(customer, foodTag, beverageTag, index = 0) {
  return { traceId: `AUDIT-R-${index}`, orderLifecycleSequence: index + 1, deskCode: index,
    guestId: customer.id, runtimeGuestId: customer.id, guestName: customer.name, foodTag, beverageTag,
    automationAllowed: true, hasServedFood: false, hasServedBeverage: false,
    firstSeenAtUtc: '2026-11-07T00:00:00Z', fund: 10000, source: 'offline-audit' };
}
function basePayload(data) {
  const customer = data.rareCustomers[0];
  return { orders: [rareOrder(customer, customer.positiveTags[0], customer.beverageTags[0])], normalOrders: [],
    runtime: runtimeFor(data), data, dataSignature: 'full-real-catalog-20261106',
    preferences: { filterMissingCookers: true, missionRecipePriorityEnabled: true,
      pinFavoriteRecipeEnabled: false, pinFavoriteBeverageEnabled: false, recipeVariantLimitPerBase: 3,
      recommendationBudgetPolicy: 'block', recommendationSortProfile: { preset: 'balanced' },
      recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } },
    favorites: { version: 1, recipes: [], beverages: [] }, customRecipes: { version: 2, enabled: false, activeMode: 'customer', customerRecipes: [], foodRecipes: [] },
    activeRareGuests: [], specialBusiness: null, specialBusinessRejectedRecipeKeys: [],
    includeNormalOrderDetails: true, includeNormalExecutionTargets: true, usage: 'display' };
}
function fixtures(data) {
  const result = []; const basis = basePayload(data);
  const add = (label, patch = {}, expectedChange = false, operation = 'orders-cached') => result.push({ label, operation, patch, expectedChange });
  // 每个有效稀客遍历其全部声明料理请求×酒水请求。每份请求仍使用完整真实物品目录，
  // 不用缩小配方、材料或酒水集合来制造看似快速的结果；组内订单只是离线批处理，不声称是可同时到店人数。
  for (const customer of data.rareCustomers) {
    const orders = customer.positiveTags.flatMap(food => customer.beverageTags.map(beverage => rareOrder(customer, food, beverage)));
    orders.forEach((order, index) => { order.traceId = `AUDIT-${customer.id}-${index}`; order.orderLifecycleSequence = index + 1; order.deskCode = index; });
    add(`all-demands-${customer.id}`, { orders });
  }
  const eight = data.rareCustomers.slice(0, 8).map((customer, index) => rareOrder(customer, customer.positiveTags[0], customer.beverageTags[0], index));
  add('eight-cold', { orders: eight }); add('eight-hot', { orders: eight });
  const equivalent = runtimeFor(data); for (const id of Object.keys(equivalent.ownedIngredientQty)) equivalent.ownedIngredientQty[id] = 19;
  add('eight-pressure-equivalent', { orders: eight, runtime: equivalent });
  for (const quantity of [4, 1, 0, -1]) {
    const runtime = runtimeFor(data); for (const id of Object.keys(runtime.ownedIngredientQty)) runtime.ownedIngredientQty[id] = quantity;
    if (quantity === 0) runtime.availableIngredientIds = [];
    add(`ingredient-quantity-${quantity}`, { runtime });
  }
  for (const kind of ['Recipe', 'Ingredient', 'Beverage']) {
    const runtime = runtimeFor(data); runtime[`available${kind}Ids`] = []; add(`missing-${kind}`, { runtime });
  }
  const missingCookers = runtimeFor(data); missingCookers.placedCookerTypeIds = []; missingCookers.placedCookers = []; missingCookers.placedCookerControllerCount = 0;
  add('missing-cookers', { runtime: missingCookers });
  const lockedCookers = runtimeFor(data); lockedCookers.placedCookerTypeIds = [1]; lockedCookers.placedCookerLockedControllerCount = 4;
  add('locked-cookers', { runtime: lockedCookers });
  for (const preset of ['resources', 'profit', 'simple']) add(`sort-${preset}`, { preferences: { ...basis.preferences, recommendationSortProfile: { preset } } });
  for (const policy of ['block', 'warn', 'ignore']) for (const fund of [0, 30, 100])
    add(`budget-${policy}-${fund}`, { preferences: { ...basis.preferences, recommendationBudgetPolicy: policy }, orders: [{ ...basis.orders[0], fund }] });
  add('budget-unknown', { orders: [{ ...basis.orders[0], fund: null }] });
  add('budget-nonpaying', { orders: [{ ...basis.orders[0], willPayMoney: false }] });
  add('budget-free', { orders: [{ ...basis.orders[0], isFreeOrder: true, fund: 0 }] });
  add('unknown-tags', { orders: [{ ...basis.orders[0], foodTag: '审计不存在的料理标签', beverageTag: '审计不存在的酒水标签' }] });
  add('favorite-pinned', { preferences: { ...basis.preferences, pinFavoriteRecipeEnabled: true, pinFavoriteBeverageEnabled: true },
    favorites: { version: 1, recipes: [{ customerId: basis.orders[0].guestId, foodTag: basis.orders[0].foodTag, recipeId: data.recipes[0].id, extraIngredientIds: [] }], beverages: [{ customerId: basis.orders[0].guestId, beverageTag: basis.orders[0].beverageTag, beverageId: data.beverages[0].id }] } });
  add('favorites-only-empty', { preferences: { ...basis.preferences, automationEnabled: true, autoRareOrderEnabled: true, autoPrepRecipeFavoritesOnly: true, autoPrepBeverageFavoritesOnly: true } });
  // 特殊经营的评分修正允许旧新不同，但后续必须独立验证每个返回方案，不能一概忽略这些结果。
  const yuyuko = data.rareCustomers.find(x => x.name.includes('幽幽子')) ?? data.rareCustomers[0];
  for (const challengeType of ['Story_Yuyuko', 'Challenge_Yuyuko']) for (const phase of ['Phase 2', 'Phase 3']) {
    add(`${challengeType}-${phase}`, { orders: [{ ...rareOrder(yuyuko, yuyuko.positiveTags[0], yuyuko.beverageTags[0]), specialBusinessRole: 'yuyuko-boss-order' }], specialBusiness: { active: true, challengeTypeAvailable: true, challengeType, phase, foodTargetTags: [], beverageTargetTags: [] } }, true);
  }
  const koishi = data.rareCustomers.find(x => x.name.includes('恋')) ?? data.rareCustomers[0];
  for (const broken of [false, true]) {
    add(`koishi-${broken ? 'broken-missing-rules' : 'shield'}`, { orders: [{ ...rareOrder(koishi, koishi.positiveTags[0], koishi.beverageTags[0]), specialBusinessRole: 'wacky-koishi-boss', remainingOrderCount: 3 }], specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition', phase: 'Phase 3', wackyKoishiShieldBroken: broken, wackyKoishiFoodPreferenceTags: koishi.positiveTags, wackyKoishiFoodHateTags: koishi.negativeTags, wackyKoishiBeveragePreferenceTags: koishi.beverageTags, maxValue: 1000, targetValue: 100, currentValue: 100, foodTargetTags: [], beverageTargetTags: [] } }, true);
  }
  // 普客页面以真实全部地点分别覆盖；这是覆盖推荐入口，非假造普客点单标签。
  for (const selectedPlace of [...new Set(data.normalCustomers.flatMap(x => x.places))])
    result.push({ label: `normal-place-${selectedPlace}`, operation: 'page', page: { protocolVersion: 1, kind: 'normal', selectedPlace }, patch: {}, expectedChange: false });
  return result;
}
function inputFor(fixture, data) {
  const payload = { ...basePayload(data), ...clone(fixture.patch) };
  if (fixture.operation === 'page') return { query: fixture.page, snapshot: { recommendationState: payload.runtime }, data,
    preferences: payload.preferences, favorites: payload.favorites, customRecipes: payload.customRecipes };
  return payload;
}

/** 补充无普通到店地点的十个原生画像；不伪造地点，也不将其塞回普通目录。 */
function extraFixtures(data) {
  const cases = []; const basis = basePayload(data);
  for (const customer of data.rareCustomerProfiles.filter(x => !data.rareCustomers.some(y => y.id === x.id))) {
    const orders = customer.positiveTags.flatMap(food => customer.beverageTags.map(beverage => ({
      ...rareOrder(customer, food, beverage), specialBusinessRole: 'wacky-ghost-order',
    })));
    orders.forEach((order, index) => { order.traceId = `AUDIT-PROFILE-${customer.id}-${index}`; order.orderLifecycleSequence = index + 1; order.deskCode = index; });
    cases.push({ label: `exact-profile-demands-${customer.id}`, operation: 'orders-cached', patch: { orders }, expectedChange: false });
  }
  const yuyuko = data.rareCustomerProfiles.find(x => x.id === 23); assert.ok(yuyuko, '真实目录缺幽幽子画像23');
  for (const challengeType of ['Story_Yuyuko', 'Challenge_Yuyuko']) for (const phase of ['Phase 2', 'Phase 3']) {
    cases.push({ label: `exact-yuyuko-${challengeType}-${phase}`, operation: 'orders-cached', expectedChange: true, patch: {
      orders: [{ ...rareOrder(yuyuko, yuyuko.positiveTags[0], yuyuko.beverageTags[0]), specialBusinessRole: 'yuyuko-boss-order' }],
      specialBusiness: { active: true, challengeTypeAvailable: true, challengeType, phase, foodTargetTags: [], beverageTargetTags: [] },
    } });
  }
  const order = basis.orders[0];
  const recipe = data.recipes.find(item => item.positiveTags.includes(order.foodTag)
    && !item.positiveTags.some(tag => data.rareCustomers[0].negativeTags.includes(tag))) ?? data.recipes[0];
  const priority = { foodId: recipe.id, recipeId: recipe.recipeId, missionGeneration: 1, businessGeneration: 1,
    traceId: order.traceId, deskCode: order.deskCode, guestId: order.guestId, runtimeGuestId: order.runtimeGuestId };
  cases.push({ label: 'verified-mission-priority', operation: 'orders-cached', expectedChange: false,
    patch: { orders: [{ ...order, missionRecipePriority: priority }] } });
  cases.push({ label: 'wrong-mission-scope', operation: 'orders-cached', expectedChange: false,
    patch: { orders: [{ ...order, missionRecipePriority: { ...priority, traceId: 'another-order' } }] } });
  const custom = { id: 'offline-custom', mode: 'customer', customerId: order.guestId, customerName: order.guestName,
    foodTag: order.foodTag, foodId: recipe.id, recipeId: recipe.recipeId, recipeName: recipe.name,
    extraIngredientIds: [], enabled: true, pinToTop: true, sortOrder: 0, createdAtUtc: '', updatedAtUtc: '' };
  cases.push({ label: 'custom-recipe-priority', operation: 'orders-cached', expectedChange: false,
    patch: { customRecipes: { version: 2, enabled: true, activeMode: 'customer', modeRevision: 1, recipes: [custom] } } });
  const snapshotPath = join(evidence, 'current-snapshot.json');
  if (existsSync(snapshotPath)) cases.push({ label: 'recorded-real-inventory', operation: 'orders-cached', expectedChange: false,
    patch: { runtime: read(snapshotPath).recommendationState } });
  const assetPath = join(evidence, 'native-koishi-assets.json');
  if (existsSync(assetPath)) {
    const asset = read(assetPath); const tree = asset.objects.find(x => x.tree?.m_Name === 'DLC2_KoishiBossData')?.tree;
    assert.ok(tree, '真实恋资产中缺少精确Boss对象');
    const koishi = data.rareCustomerProfiles.find(x => x.name.includes('恋')); assert.ok(koishi);
    for (const mode of ['koishidata', 'koishiDataNormal', 'koishiDataHard', 'koishiDataLunatic']) {
      const levelToDamage = Object.fromEntries(tree[mode].levelToDamage.map(x => [x.x, x.y]));
      for (const broken of [false, true]) {
        cases.push({ label: `real-koishi-${mode}-${broken ? 'broken' : 'shield'}`, operation: 'orders-cached', expectedChange: true, patch: {
          orders: [{ ...rareOrder(koishi, koishi.positiveTags[0], koishi.beverageTags[0]), specialBusinessRole: 'wacky-koishi-boss', remainingOrderCount: 3 }],
          specialBusiness: { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition', phase: 'Phase 3',
            wackyKoishiShieldBroken: broken, wackyKoishiRulesAvailable: true, wackyKoishiRuleRevision: 1,
            wackyKoishiLevelToDamage: levelToDamage, wackyKoishiFoodPreferenceTags: koishi.positiveTags,
            wackyKoishiFoodHateTags: koishi.negativeTags, wackyKoishiBeveragePreferenceTags: koishi.beverageTags,
            maxValue: tree[mode].phase3TargetScore, targetValue: 0, currentValue: 0, foodTargetTags: [], beverageTargetTags: [] },
        } });
      }
    }
  }
  return cases;
}

if (command === 'prepare-dynamic') {
  const enhanced = read(join(evidence, 'enhanced.json'));
  const cases = enhanced.map((fixture, index) => ({ ...clone(fixture), label: fixture.label.replace('enhanced-reactions', 'complete-dynamic'),
    patch: { ...clone(fixture.patch), runtime: { ...clone(fixture.patch.runtime), ...dynamicContexts[index % dynamicContexts.length] } } }));
  const valid = cases[0];
  for (const [suffix, runtime] of [
    ['unavailable', { ...valid.patch.runtime, popularityTagsAvailable: false }],
    ['corrupt', { ...valid.patch.runtime, popularBeverageTags: [1] }],
    ['missing', { ...valid.patch.runtime, popularHateFoodTags: undefined }],
    ['null-legacy', { ...valid.patch.runtime, popularityTagsAvailable: null }],
  ]) cases.push({ ...clone(valid), label: `complete-dynamic-${suffix}`, patch: { ...clone(valid.patch), runtime } });
  save(join(evidence, 'dynamic.json'), cases); console.log(JSON.stringify({ dynamicCases: cases.length }));
} else if (command === 'prepare-special') {
  const source = read(join(evidence, 'extra.json')).find(x => x.label === 'real-koishi-koishidata-shield'); assert.ok(source);
  const reachable = clone(source); reachable.label = 'real-koishi-reachable-shield';
  reachable.patch.specialBusiness.wackyKoishiFoodPreferenceTags = ['甜', '咸', '生'];
  reachable.patch.specialBusiness.wackyKoishiBeveragePreferenceTags = ['高酒精', '苦'];
  const missing = clone(reachable); missing.label = 'real-koishi-missing-revealed-drink';
  missing.patch.specialBusiness.wackyKoishiBeveragePreferenceTags.push('审计不存在的揭示酒水标签');
  // 真实目录与真实默认等级表不变，只构造“已揭示部分喜好”的可解经营状态，防止护盾验证空集通过。
  save(join(evidence, 'special.json'), [reachable, missing]); console.log(JSON.stringify({ specialCases: 2 }));
} else if (command === 'prepare-impacted') {
  // 仅在保存完整程序集差分证据后使用此套：重跑全部旧Yuyuko场景，并增加真实反应增强画像。
  // 它不会改写原有结果或把中间版本哈希伪装成最终版本。
  const cases = [...read(join(evidence, 'fixtures.json')), ...read(join(evidence, 'extra.json'))]
    .filter(x => x.patch.specialBusiness?.challengeType?.includes('Yuyuko'));
  const data = read(join(evidence, 'enhanced-normalized-catalog.json'));
  const customer = data.rareCustomerProfiles.find(x => x.id === 23); assert.ok(customer);
  for (const challengeType of ['Story_Yuyuko', 'Challenge_Yuyuko']) for (const phase of ['Phase 2', 'Phase 3']) {
    cases.push({ label: `enhanced-yuyuko-${challengeType}-${phase}`, operation: 'orders-cached', expectedChange: true,
      patch: { data, runtime: { ...runtimeFor(data), popularFoodTag: '肉', popularHateFoodTag: '甜', famousShopEnabled: true },
        orders: [{ ...rareOrder(customer, customer.positiveTags.find(x => !x.startsWith('流行')), customer.beverageTags[0]), specialBusinessRole: 'yuyuko-boss-order' }],
        specialBusiness: { active: true, challengeTypeAvailable: true, challengeType, phase, foodTargetTags: [], beverageTargetTags: [] } } });
  }
  save(join(evidence, 'impacted.json'), cases); console.log(JSON.stringify({ impactedCases: cases.length }));
} else if (command === 'prepare-enhanced') {
  const host = new Host(hostArg);
  try {
    const { result: data } = await host.call('normalize', read(join(evidence, 'enhanced-runtime-data.json')));
    save(join(evidence, 'enhanced-normalized-catalog.json'), data);
    const cases = data.rareCustomerProfiles.map(customer => {
      const foodTag = customer.positiveTags.find(x => !x.startsWith('流行'));
      const order = rareOrder(customer, foodTag, customer.beverageTags[0]);
      if (!data.rareCustomers.some(x => x.id === customer.id)) order.specialBusinessRole = 'wacky-ghost-order';
      return { label: `enhanced-reactions-${customer.id}`, operation: 'orders-cached', expectedChange: true,
        patch: { data, orders: [order], runtime: { ...runtimeFor(data), popularFoodTag: '肉', popularHateFoodTag: '甜', famousShopEnabled: true } } };
    });
    save(join(evidence, 'enhanced.json'), cases); console.log(JSON.stringify({ enhancedCases: cases.length }));
  } finally { host.close(); }
} else if (command === 'prepare') {
  const rawText = readFileSync(join(evidence, 'runtime-data.json'));
  const raw = read(join(evidence, 'runtime-data.json'));
  assert.equal(raw.isComplete, true); assert.equal(raw.source, 'game-runtime');
  const host = new Host(hostArg);
  try {
    const { result: data } = await host.call('normalize', raw);
    assert.equal(data.source, 'runtime');
    save(join(evidence, 'normalized-catalog.json'), data);
    const cases = fixtures(data); save(join(evidence, 'fixtures.json'), cases);
    const extra = extraFixtures(data); save(join(evidence, 'extra.json'), extra);
    const counts = Object.fromEntries(['recipes', 'ingredients', 'beverages', 'normalCustomers', 'rareCustomers', 'rareCustomerProfiles'].map(key => [key, data[key].length]));
    const report = { catalogSha256: hash(rawText), normalizedSha256: hash(JSON.stringify(data)), counts,
      rawCounts: Object.fromEntries(['recipes', 'ingredients', 'beverages', 'normalCustomers', 'rareCustomers'].map(key => [key, raw[key].length])),
      source: raw.source, status: raw.status, isComplete: raw.isComplete, caseCount: cases.length,
      declaredDemandCount: cases.filter(x => x.label.startsWith('all-demands-')).reduce((sum, x) => sum + x.patch.orders.length, 0),
      extraCaseCount: extra.length,
      exactProfileDemandCount: extra.filter(x => x.label.startsWith('exact-profile-')).reduce((sum, x) => sum + x.patch.orders.length, 0),
      boundary: '目录是真实生产投影；全解锁、固定库存、订单及特殊阶段是人工构造的离线情景，不是实际经营回放。isComplete不表示枚举所有未投影原生资源。' };
    save(join(evidence, 'catalog-evidence.json'), report); console.log(JSON.stringify(report));
  } finally { host.close(); }
} else if (command === 'run') {
  const data = read(join(evidence, 'normalized-catalog.json')); const cases = read(join(evidence, `${suiteName}.json`));
  const output = join(evidence, runName); mkdirSync(output, { recursive: true });
  assert.ok(!existsSync(join(output, 'metrics.json')) && !existsSync(join(output, 'complete.json')), '运行目录已有证据；请使用新运行名，不能覆盖基线或中间版本。');
  const host = new Host(hostArg); const metrics = []; const started = Date.now();
  try {
    for (const [index, fixture] of cases.entries()) {
      const args = inputFor(fixture, data); const response = await host.call(fixture.operation, args);
      const resultText = JSON.stringify(response.result);
      writeFileSync(join(output, `${index.toString().padStart(4, '0')}.json.gz`), gzipSync(resultText));
      const { result, ...measurement } = response;
      metrics.push({ index, label: fixture.label, operation: fixture.operation, expectedChange: fixture.expectedChange,
        inputSha256: hash(JSON.stringify(args)), outputSha256: hash(resultText), ...measurement,
        recommendationCount: result.recommendations?.length ?? null,
        planCount: result.recommendations?.reduce((sum, item) => sum + item.executionPlans.length, 0) ?? null });
      save(join(output, 'metrics.json'), metrics);
      if (index % 5 === 0 || index === cases.length - 1) console.log(JSON.stringify({ completed: index + 1, total: cases.length, label: fixture.label, elapsedMs: response.elapsedMs, allocatedBytes: response.allocatedBytes }));
    }
    save(join(output, 'complete.json'), { completed: metrics.length, total: cases.length, wallMs: Date.now() - started,
      elapsedMs: metrics.reduce((s, x) => s + x.elapsedMs, 0), allocatedBytes: metrics.reduce((s, x) => s + x.allocatedBytes, 0),
      host: resolve(hostArg), hostSha256: hash(readFileSync(resolve(hostArg))), businessSha256: hash(readFileSync(join(resolve(hostArg, '..'), 'MystiaStewardCompanion.Business.dll'))) });
  } finally { host.close(); }
} else if (command === 'benchmark') {
  const data = read(join(evidence, 'normalized-catalog.json'));
  const primary = read(join(evidence, 'fixtures.json')), extra = read(join(evidence, 'extra.json'));
  const get = label => clone([...primary, ...extra].find(x => x.label === label) ?? assert.fail(`缺少情景${label}`));
  const simple = get(primary[0].label); simple.label = 'single-first-profile'; simple.patch.orders = simple.patch.orders.slice(0, 1);
  const complex = get('all-demands-24'); complex.label = 'single-mokou'; complex.patch.orders = complex.patch.orders.slice(8, 9);
  const selected = [simple, complex, ...['eight-cold', 'ingredient-quantity-1', 'budget-warn-30', 'favorite-pinned',
    'verified-mission-priority', 'exact-yuyuko-Story_Yuyuko-Phase 2', 'real-koishi-koishidata-broken'].map(get)];
  const enhanced = read(join(evidence, 'enhanced-normalized-catalog.json'));
  selected.push({ label: 'eight-complete-dynamic', operation: 'orders-cached', expectedChange: true, patch: {
    data: enhanced, orders: enhanced.rareCustomers.slice(0, 8).map((customer, index) => rareOrder(customer, customer.positiveTags.find(x => !x.startsWith('流行')), customer.beverageTags[0], index)),
    runtime: { ...runtimeFor(enhanced), ...dynamicContexts[1] },
  } });
  const output = join(evidence, suiteName === 'fixtures' ? 'benchmark' : suiteName); mkdirSync(output, { recursive: true });
  assert.ok(!existsSync(join(output, 'measurements.json')) && !existsSync(join(output, 'summary.json')), '基准目录已有证据；请指定新的输出名。');
  const implementations = [{ name: 'baseline', host: hostArg }, { name: 'current', host: runName }];
  const identities = implementations.map(item => ({ ...item, host: resolve(item.host), hostSha256: hash(readFileSync(resolve(item.host))),
    businessSha256: hash(readFileSync(join(resolve(item.host, '..'), 'MystiaStewardCompanion.Business.dll'))) }));
  const results = []; const started = Date.now();
  // 每个情景/实现/轮次独占一个进程；三轮交替先后顺序。冷调用包含JIT，热调用紧随其后。
  // 只改变 >=5 食材数量来检验资源压力等价缓存；低库存场景保持原数量，避免混淆语义。
  for (let trial = 0; trial < 3; trial++) for (const fixture of selected) {
    for (const implementation of trial % 2 ? [...implementations].reverse() : implementations) {
      const host = new Host(implementation.host); let previous = {};
      try {
        for (const temperature of ['cold', 'hot', 'equivalent-quantity']) {
          const args = inputFor(fixture, data);
          if (temperature === 'equivalent-quantity')
            for (const [id, value] of Object.entries(args.runtime.ownedIngredientQty ?? {}))
              if (value >= 5) args.runtime.ownedIngredientQty[id] = value - 1;
          const response = await host.call('orders-cached', args);
          const { result, ...measurement } = response;
          const counters = Object.fromEntries(['cacheHits', 'cacheMisses', 'planPairs', 'planVisited', 'planPruned', 'planMaterialized'].map(key =>
            [key, response[key] == null ? null : response[key] - (previous[key] ?? 0)]));
          results.push({ implementation: implementation.name, trial, label: fixture.label, temperature,
            inputSha256: hash(JSON.stringify(args)), outputSha256: hash(JSON.stringify(result)), ...measurement, delta: counters });
          previous = response;
          save(join(output, 'measurements.json'), results);
        }
      } finally { await host.close(); }
    }
    console.log(JSON.stringify({ trial: trial + 1, label: fixture.label, completedMeasurements: results.length }));
  }
  for (const fixture of selected) for (let trial = 0; trial < 3; trial++) {
    for (const implementation of implementations) {
      const values = results.filter(x => x.label === fixture.label && x.trial === trial && x.implementation === implementation.name);
      assert.equal(new Set(values.map(x => x.outputSha256)).size, 1, `${fixture.label}缓存命中/压力等价变化改变了输出`);
    }
    for (const temperature of ['cold', 'hot', 'equivalent-quantity']) {
      const values = results.filter(x => x.label === fixture.label && x.trial === trial && x.temperature === temperature);
      assert.equal(new Set(values.map(x => x.inputSha256)).size, 1, `${fixture.label}新旧测量输入不一致`);
    }
  }
  const median = list => [...list].sort((a, b) => a - b)[Math.floor(list.length / 2)];
  const summary = selected.flatMap(fixture => ['cold', 'hot', 'equivalent-quantity'].map(temperature => {
    const pair = Object.fromEntries(implementations.map(implementation => {
      const measurements = results.filter(x => x.label === fixture.label && x.temperature === temperature && x.implementation === implementation.name);
      assert.equal(measurements.length, 3);
      return [implementation.name, { elapsedMs: median(measurements.map(x => x.elapsedMs)), allocatedBytes: median(measurements.map(x => x.allocatedBytes)),
        minMs: Math.min(...measurements.map(x => x.elapsedMs)), maxMs: Math.max(...measurements.map(x => x.elapsedMs)), delta: measurements[0].delta }];
    }));
    const versions = implementations.map(implementation => results.find(x => x.label === fixture.label && x.temperature === temperature && x.implementation === implementation.name));
    return { label: fixture.label, temperature, ...pair,
      sameOutput: versions[0].outputSha256 === versions[1].outputSha256,
      catalog: fixture.patch.data ? 'enhanced-native-assets' : 'captured-runtime',
      elapsedReduction: 1 - pair.current.elapsedMs / pair.baseline.elapsedMs,
      allocationReduction: 1 - pair.current.allocatedBytes / pair.baseline.allocatedBytes };
  }));
  const report = { identities, trials: 3, scenarios: selected.length, measurements: results.length, wallMs: Date.now() - started, summary,
    boundary: '同机顺序独立进程离线基准，分配为求解线程累计托管字节，不是峰值内存/游戏FPS。cold含JIT；hot与等价数量使用同一进程缓存。特殊规则变更的结果集可能不同。' };
  save(join(output, 'summary.json'), report); console.log(JSON.stringify(report));
} else {
  const baselineName = suiteName === 'extra' ? 'baseline-extra' : 'baseline';
  const baseline = read(join(evidence, baselineName, 'metrics.json')); const current = read(join(evidence, runName, 'metrics.json'));
  assert.equal(current.length, baseline.length); const changed = []; const ordinary = []; let identical = 0;
  for (let index = 0; index < baseline.length; index++) {
    const left = baseline[index]; const right = current[index]; assert.equal(left.inputSha256, right.inputSha256, `${left.label}输入不同`);
    const oldResult = JSON.parse(gunzipSync(readFileSync(join(evidence, baselineName, `${index.toString().padStart(4, '0')}.json.gz`))));
    const newResult = JSON.parse(gunzipSync(readFileSync(join(evidence, runName, `${index.toString().padStart(4, '0')}.json.gz`))));
    if (left.outputSha256 === right.outputSha256) identical++;
    else if (!left.expectedChange) ordinary.push({ label: left.label, ...compareOrdinary(oldResult, newResult, left.label) });
    else changed.push(left.label);
  }
  const report = { identical, nativeRankingChanges: ordinary, intentionalSpecialChanged: changed, total: baseline.length,
    baselineElapsedMs: baseline.reduce((sum, x) => sum + x.elapsedMs, 0), currentElapsedMs: current.reduce((sum, x) => sum + x.elapsedMs, 0),
    baselineAllocatedBytes: baseline.reduce((sum, x) => sum + x.allocatedBytes, 0), currentAllocatedBytes: current.reduce((sum, x) => sum + x.allocatedBytes, 0),
    boundary: '普通变化逐方案验证原生档位晋升、同档旧顺序与共同JSON；完整TopK另有全pool无剪枝对照。特殊评分变化须另执行native-oracle，不能仅凭允许差异证明正确。' };
  save(join(evidence, `${runName}-comparison.json`), report); console.log(JSON.stringify(report));
}
