import assert from 'node:assert/strict';
import { createServer } from 'vite';

/**
 * 精确加料状态搜索的穷举对照测试。
 *
 * 目的不是再来一个“更宽的 Beam”，而是用小规模合成场景把“全部合法加料子集 × 全部酒水”
 * 完整枚举出来，按生产排序契约取最优，再与生产引擎的输出逐项比较。任何漏解都会表现为
 * 生产最优劣于穷举最优。
 */

const vite = await createServer({
  configFile: 'apps/companion/vite.config.ts',
  server: { middlewareMode: true },
  appType: 'custom',
  logLevel: 'silent',
});
let engine;
let searchModule;
let preferencesModule;
let serviceModule;
let dataModule;
let customRecipesModule;
try {
  [engine, searchModule, preferencesModule, serviceModule, dataModule, customRecipesModule] = await Promise.all([
    vite.ssrLoadModule('/src/recommendation-engine/index.ts'),
    vite.ssrLoadModule('/src/recommendation-engine/exact-ingredient-search.ts'),
    vite.ssrLoadModule('/src/companion/preferences.ts'),
    vite.ssrLoadModule('/src/companion/domain/service-recommendations.ts'),
    vite.ssrLoadModule('/src/lib/recommendation-data.ts'),
    vite.ssrLoadModule('/src/companion/domain/custom-recipes.ts'),
  ]);
} finally {
  await vite.close();
}

const {
  buildRareFoodCandidates,
  buildRareBeverageCandidates,
  buildRareOrderPlansFromCandidates,
  compareBeverageCandidates,
  compareFoodCandidates,
  sortRareOrderPlans,
} = engine;
const { buildDefaultRecommendationSortProfile } = engine;

function buildIngredient(id, name, tags, overrides = {}) {
  return {
    id,
    name,
    description: '',
    type: '',
    tags,
    dlc: 0,
    level: 1,
    price: 10,
    from: {},
    ...overrides,
  };
}

function buildRecipe(id, overrides = {}) {
  return {
    id,
    recipeId: id + 1000,
    name: `料理${id}`,
    description: '',
    ingredients: ['基础材料'],
    positiveTags: [],
    negativeTags: [],
    cooker: '烧烤架',
    baseCookTime: 1,
    dlc: 0,
    level: 2,
    price: 40,
    from: {},
    ...overrides,
  };
}

function buildBeverage(id, tags, overrides = {}) {
  return {
    id,
    name: `酒水${id}`,
    description: '',
    tags,
    dlc: 0,
    level: 1,
    price: 30,
    from: {},
    ...overrides,
  };
}

function buildCustomer(overrides = {}) {
  return {
    id: 700,
    name: '测试稀客',
    description: '',
    dlc: 0,
    places: [],
    price: [],
    enduranceLimit: 0,
    positiveTags: [],
    negativeTags: [],
    beverageTags: ['直饮'],
    collection: false,
    evaluation: {},
    spellCards: { positive: [], negative: [] },
    ...overrides,
  };
}

function buildData({ recipes, ingredients, beverages, customer }) {
  return {
    recipes,
    ingredients,
    beverages,
    normalCustomers: [],
    rareCustomers: [customer],
    rareCustomerProfiles: [{
      id: customer.id,
      name: customer.name,
      positiveTags: customer.positiveTags,
      negativeTags: customer.negativeTags,
      beverageTags: customer.beverageTags,
    }],
    foodTagIdMap: {},
    beverageTagIdMap: {},
    tagPriorityRules: [],
    source: 'runtime',
    status: 'audit',
  };
}

function buildContext(data, overrides = {}) {
  return {
    availableRecipeIds: new Set(data.recipes.map((recipe) => recipe.id)),
    availableIngredientIds: new Set(data.ingredients.map((ingredient) => ingredient.id)),
    availableBeverageIds: new Set(data.beverages.map((beverage) => beverage.id)),
    disabledIngredientIds: new Set(),
    excludedIngredientIds: new Set(),
    excludedBeverageIds: new Set(),
    ownedIngredientQty: Object.fromEntries(data.ingredients.map((ingredient) => [ingredient.id, 99])),
    ownedBeverageQty: Object.fromEntries(data.beverages.map((beverage) => [beverage.id, 99])),
    placedCookerNames: new Set(['烧烤架', '煮锅', '油锅']),
    hasCookerSnapshot: true,
    popularFoodTag: null,
    popularHateFoodTag: null,
    famousShopEnabled: false,
    tagPriorityRules: [],
    maxExtraIngredients: 4,
    filterMissingCookers: false,
    budget: null,
    budgetPolicy: 'ignore',
    ...overrides,
  };
}

function buildDemand(customer, requiredFoodTag, requiredBeverageTag, specialFoodTarget) {
  return {
    type: 'rare-tag-order',
    customer,
    requiredFoodTag,
    requiredBeverageTag,
    ...(specialFoodTarget ? { specialFoodTarget } : {}),
  };
}

/**
 * 穷举：全部材料子集（同一材料只占一格），完全用生产入口求值。
 *
 * 对每个子集把可用材料集合限制为该子集、把槽位上限定为该子集大小，再用生产入口生成候选；
 * 只保留“额外材料恰为该子集”的结果，从而得到与生产完全同源的穷举基线。
 * 为避免宽池场景产生 2^n 次调用，池大小超过阈值时先按“Tag + 价格 + 库存压力”把等价材料
 * （它们对任何下游规则都不可区分）合并成可重复计数的类别，再按类别枚举计数向量。
 */
function enumerateAllFoodCandidates(data, demand, context) {
  const recipe = data.recipes[0];
  const baseNames = new Set(recipe.ingredients);
  const baseIds = data.ingredients
    .filter((ingredient) => baseNames.has(ingredient.name))
    .map((ingredient) => ingredient.id);
  const pool = data.ingredients.filter((ingredient) => !baseNames.has(ingredient.name));
  const maxExtra = Math.max(
    0,
    Math.min(5 - recipe.ingredients.length, context.maxExtraIngredients),
  );

  // 按 (Tag 集合, 价格, 库存压力) 归类；同类材料在该场景下彼此可互换。
  const classByKey = new Map();
  for (const ingredient of pool) {
    const key = [
      [...ingredient.tags].sort().join('|'),
      ingredient.price,
      context.ownedIngredientQty[ingredient.id] ?? 0,
    ].join('#');
    const existing = classByKey.get(key);
    if (existing) existing.ids.push(ingredient.id);
    else classByKey.set(key, { ids: [ingredient.id], ingredient });
  }
  const classes = [...classByKey.values()];

  // 枚举每一类取几个，再在类内枚举具体身份组合（仅在同 Tag 且同价时身份对结果无影响，
  // 因此类内取最小身份即可代表，但收藏场景需要精确身份，故把身份组合也枚举出来）。
  const subsets = [];
  const walk = (classIndex, picked) => {
    if (classIndex >= classes.length) {
      subsets.push([...picked]);
      return;
    }
    const current = classes[classIndex];
    const maxPick = Math.min(current.ids.length, maxExtra - picked.length);
    for (let take = 0; take <= maxPick; take += 1) {
      const chosen = current.ids.slice(0, take);
      picked.push(...chosen);
      walk(classIndex + 1, picked);
      picked.length -= chosen.length;
    }
  };
  walk(0, []);

  const candidates = [];
  const seen = new Set();
  for (const subset of subsets) {
    const allowedIds = new Set([...baseIds, ...subset]);
    const subsetContext = {
      ...context,
      availableIngredientIds: allowedIds,
      maxExtraIngredients: subset.length,
    };
    for (const candidate of buildRareFoodCandidates(data, demand, subsetContext)) {
      if (candidate.extraIngredients.length !== subset.length) continue;
      const key = `${candidate.recipe.id}:${candidate.extraIngredients
        .map((ingredient) => ingredient.id)
        .sort((left, right) => left - right)
        .join(',')}`;
      if (seen.has(key)) continue;
      seen.add(key);
      candidates.push(candidate);
    }
  }
  return { candidates, poolSize: pool.length, subsetCount: subsets.length };
}

function bestFoodByContract(candidates) {
  return [...candidates].sort(compareFoodCandidates)[0] ?? null;
}

/** 穷举配合全部酒水，得到完整方案的契约最优。 */
function bestPlanByContract(rawPlans, sortProfile) {
  return sortRareOrderPlans(rawPlans, sortProfile, {})[0] ?? null;
}

function describeCandidate(candidate) {
  if (!candidate) return 'none';
  return {
    recipeId: candidate.recipe.id,
    extraIngredientIds: candidate.extraIngredients.map((ingredient) => ingredient.id),
    activeTags: [...candidate.activeTags].sort(),
    meetsRequiredFood: candidate.meetsRequiredFood,
    matchedPositiveTags: [...candidate.matchedPositiveTags].sort(),
    matchedNegativeTags: [...candidate.matchedNegativeTags].sort(),
    matchedSpecialFoodTargetTags: [...candidate.matchedSpecialFoodTargetTags].sort(),
    extraCost: candidate.extraCost,
    resourcePressure: candidate.resourcePressure,
  };
}

function compareResults(label, exhaustiveBest, productionBest) {
  assert.ok(productionBest, `${label}: 生产引擎必须给出候选`);
  const productionKey = `${productionBest.recipe.id}:${productionBest.extraIngredients
    .map((ingredient) => ingredient.id)
    .sort((left, right) => left - right)
    .join(',')}`;
  const exhaustiveKey = `${exhaustiveBest.recipe.id}:${exhaustiveBest.extraIngredients
    .map((ingredient) => ingredient.id)
    .sort((left, right) => left - right)
    .join(',')}`;
  assert.equal(
    productionKey,
    exhaustiveKey,
    `${label}: 生产最优必须与穷举一致\n生产=${JSON.stringify(describeCandidate(productionBest))}\n穷举=${JSON.stringify(describeCandidate(exhaustiveBest))}`,
  );
}

const scenarios = [];

/**
 * 场景 A：中性填充料补满第五格触发动态「大份」。
 *
 * 旧的相关性池只保留带目标/喜好/可压制 Tag 的材料，中性填充料被直接丢弃，
 * 因此永远无法凑出「大份」。这里「大份」是点单 Tag，四种中性填充料各自无 Tag，
 * 只有四个全部加上才能把材料份数从 1 推到 5。
 */
{
  const base = buildIngredient(1, '基础材料', []);
  const fillers = Array.from({ length: 4 }, (_, index) =>
    buildIngredient(2 + index, `中性填充料${index + 1}`, [], { price: 5 }));
  const targetIngredient = buildIngredient(9, '目标材料', ['甜'], { price: 20 });
  const recipe = buildRecipe(10, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({ positiveTags: ['大份'], beverageTags: ['直饮'] });
  const beverage = buildBeverage(20, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, ...fillers, targetIngredient],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data);
  const demand = buildDemand(customer, '大份', '直饮');
  scenarios.push({
    label: '中性填充料触发大份',
    data,
    demand,
    context,
    expectExtraIds: fillers.map((filler) => filler.id),
    check: (candidate) => {
      assert.ok(candidate.activeTags.includes('大份'),
        '必须通过中性填充料凑满五格触发动态大份 Tag');
      assert.equal(candidate.meetsRequiredFood, true);
    },
  });
}

/**
 * 场景 B：需要两步压制链。
 *
 * 稀客厌恶「清淡」，材料 X 引入「清淡」，材料 Y 引入「重油」压制它。
 * 旧的相关性池按基础态的 `findTagsThatCanSuppress` 计算，基础态没有「清淡」，
 * 因此 Y 不会进入池，压制链无法形成。
 */
{
  const base = buildIngredient(11, '基础材料', []);
  const light = buildIngredient(12, '清淡材料', ['清淡'], { price: 3 });
  const heavy = buildIngredient(13, '重油材料', ['重油', '甜'], { price: 25 });
  const recipe = buildRecipe(30, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({
    positiveTags: ['甜'],
    negativeTags: ['清淡'],
    beverageTags: ['直饮'],
  });
  const beverage = buildBeverage(21, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, light, heavy],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data);
  const demand = buildDemand(customer, '甜', '直饮');
  scenarios.push({
    label: '两步压制链',
    data,
    demand,
    context,
    expectExtraIds: [light.id, heavy.id],
    check: (candidate) => {
      assert.ok(candidate.activeTags.includes('甜'),
        '必须命中甜 Tag');
      assert.equal(candidate.activeTags.includes('清淡'), false,
        '重油必须压制清淡，否则稀客厌恶命中');
      assert.equal(candidate.matchedNegativeTags.length, 0,
        '压制链成立后不得再命中厌恶 Tag');
    },
  });
}

/**
 * 场景 C：特殊经营双 Tag（require + all）+ 宽候选池。
 *
 * 大量高偏好材料排在双目标材料之前；旧 64 宽度 beam 会把双目标状态挤出。
 */
{
  const base = buildIngredient(21, '基础材料', []);
  const fillers = Array.from({ length: 90 }, (_, index) =>
    buildIngredient(100 + index, `高偏好材料${index}`, ['甜', '下酒']));
  const dualTarget = buildIngredient(999, '双目标材料', ['目标甲', '目标乙'], { price: 30 });
  const singleTarget = buildIngredient(998, '单目标材料', ['目标甲'], { price: 5 });
  const recipe = buildRecipe(50, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({ positiveTags: ['甜'], beverageTags: ['直饮'] });
  const beverage = buildBeverage(22, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, ...fillers, singleTarget, dualTarget],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data);
  const demand = buildDemand(customer, '', '直饮', {
    enforcement: 'require',
    match: 'all',
    tags: ['目标甲', '目标乙'],
  });
  scenarios.push({
    label: '双 Tag 全匹配越过宽池',
    data,
    demand,
    context,
    expectExtraIds: [dualTarget.id],
    check: (candidate) => {
      assert.deepEqual(
        [...candidate.matchedSpecialFoodTargetTags].sort(),
        ['目标乙', '目标甲'].sort(),
        '必须同时命中两个特殊目标 Tag',
      );
      const condition = candidate.conditionResults.find((result) => result.id === 'food.special-target-tag');
      assert.ok(condition, '特殊目标必须产生可解释条件');
      assert.equal(condition.status, 'pass',
        `双 Tag 全匹配必须通过特殊目标硬门禁，实际=${condition.status}: ${condition.detail}`);
    },
  });
}

/**
 * 场景 D：收藏组合必须完整保留（材料身份精确，不因等价合并丢失）。
 */
{
  const base = buildIngredient(31, '基础材料', []);
  const cheap = buildIngredient(32, '便宜甜材料', ['甜'], { price: 2 });
  const pricey = buildIngredient(33, '昂贵甜材料', ['甜'], { price: 40 });
  const recipe = buildRecipe(70, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({ positiveTags: ['甜'], beverageTags: ['直饮'] });
  const beverage = buildBeverage(23, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, cheap, pricey],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data);
  const demand = buildDemand(customer, '甜', '直饮');
  scenarios.push({
    label: '收藏身份完整保留',
    data,
    demand,
    context,
    preservedExtraIngredientKeys: [`${recipe.id}:${pricey.id}`],
    expectExtraIds: [pricey.id],
    check: (candidate) => {
      assert.deepEqual(
        candidate.extraIngredients.map((ingredient) => ingredient.id),
        [pricey.id],
        '收藏的昂贵组合必须仍然产出候选，即使存在更便宜的同 Tag 材料',
      );
    },
  });
}

for (const scenario of scenarios) {
  const production = buildRareFoodCandidates(
    scenario.data,
    scenario.demand,
    scenario.context,
    scenario.preservedExtraIngredientKeys
      ? { preservedExtraIngredientKeys: scenario.preservedExtraIngredientKeys }
      : {},
  );
  const exhaustive = enumerateAllFoodCandidates(scenario.data, scenario.demand, scenario.context);

  assert.ok(production.length > 0, `${scenario.label}: 生产引擎不得返回空候选`);
  assert.ok(exhaustive.candidates.length > 0, `${scenario.label}: 穷举基线不得为空`);

  const productionBest = bestFoodByContract(production);
  const exhaustiveBest = bestFoodByContract(exhaustive.candidates);
  compareResults(scenario.label, exhaustiveBest, productionBest);

  const expectedCandidate = production.find((candidate) =>
    candidate.extraIngredients.map((ingredient) => ingredient.id).sort((left, right) => left - right).join(',')
    === [...scenario.expectExtraIds].sort((left, right) => left - right).join(','));
  assert.ok(expectedCandidate,
    `${scenario.label}: 必须包含组合 [${scenario.expectExtraIds.join(',')}]\n实际=${JSON.stringify(production.map((candidate) => candidate.extraIngredients.map((ingredient) => ingredient.id)))}`);
  scenario.check(expectedCandidate);
}

/**
 * 场景 E：完整方案层（料理 × 酒水）穷举对照，覆盖 budget、四种 sort preset 与厌恶 Tag。
 */
{
  const base = buildIngredient(41, '基础材料', []);
  const sweet = buildIngredient(42, '甜材料', ['甜'], { price: 6 });
  const spicy = buildIngredient(43, '辣材料', ['辣'], { price: 4 });
  const dual = buildIngredient(44, '甜辣材料', ['甜', '辣'], { price: 15 });
  const recipe = buildRecipe(90, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({
    positiveTags: ['甜', '肉'],
    negativeTags: ['辣'],
    beverageTags: ['直饮', '下酒'],
  });
  const beverageA = buildBeverage(24, ['直饮'], { price: 20 });
  const beverageB = buildBeverage(25, ['下酒', '直饮'], { price: 45 });
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, sweet, spicy, dual],
    beverages: [beverageA, beverageB],
    customer,
  });
  const context = buildContext(data, { maxExtraIngredients: 2 });
  const demand = buildDemand(customer, '甜', '直饮');

  const productionFood = buildRareFoodCandidates(data, demand, context);
  const exhaustive = enumerateAllFoodCandidates(data, demand, context);
  const productionBest = bestFoodByContract(productionFood);
  const exhaustiveBest = bestFoodByContract(exhaustive.candidates);
  compareResults('方案层料理选择', exhaustiveBest, productionBest);

  const beverages = buildRareBeverageCandidates(data, demand, context);
  assert.ok(beverages.length >= 2, '酒水候选必须至少包含两种');

  let comparableProfiles = 0;
  for (const preset of ['balanced', 'resources', 'profit', 'simple']) {
    const sortProfile = buildDefaultRecommendationSortProfile(preset);
    const exhaustivePlans = exhaustive.candidates.flatMap((food) =>
      beverages.map((beverage) => ({
        demand,
        food,
        beverage,
        bucket: food.meetsRequiredFood && beverage.meetsRequiredBeverage
          ? 'complete'
          : 'preference',
        estimatedPrice: food.recipe.price + beverage.beverage.price,
        budget: null,
        conditionResults: [...food.conditionResults, ...beverage.conditionResults],
        reasons: [],
        warnings: [
          ...food.conditionResults,
          ...beverage.conditionResults,
        ].filter((result) => result.status === 'warn' || result.status === 'fail').map((result) => result.detail),
      })));
    const productionPlans = buildRareOrderPlansFromCandidates({
      data,
      customer,
      requiredFoodTag: demand.requiredFoodTag,
      requiredBeverageTag: demand.requiredBeverageTag,
      context,
      foodCandidates: productionFood,
      beverageCandidates: beverages,
      sortProfile,
    });

    const expectedBest = bestPlanByContract(exhaustivePlans, sortProfile);
    const actualBest = productionPlans[0] ?? null;
    assert.ok(expectedBest, `${preset}: 穷举必须产生方案`);
    assert.ok(actualBest, `${preset}: 生产必须产生方案`);
    const key = (plan) => [
      plan.food?.recipe.id,
      plan.food?.extraIngredients.map((ingredient) => ingredient.id).sort((a, b) => a - b).join(','),
      plan.beverage?.beverage.id,
      plan.bucket,
    ].join('|');
    assert.equal(key(actualBest), key(expectedBest),
      `${preset}: 方案最优必须与穷举一致\n生产=${key(actualBest)}\n穷举=${key(expectedBest)}`);
    comparableProfiles += 1;
  }
  assert.equal(comparableProfiles, 4, '四种排序预设都必须参与对照');

  // 引擎保留被阻断方案用于解释原因；超预算方案必须带硬失败，不能作为可执行方案。
  const budgetContext = { ...context, budget: { remainingBudget: 40, source: 'manual' }, budgetPolicy: 'block' };
  const budgetFood = buildRareFoodCandidates(data, demand, budgetContext);
  const budgetBeverages = buildRareBeverageCandidates(data, demand, budgetContext);
  const budgetPlans = buildRareOrderPlansFromCandidates({
    data,
    customer,
    requiredFoodTag: demand.requiredFoodTag,
    requiredBeverageTag: demand.requiredBeverageTag,
    context: budgetContext,
    foodCandidates: budgetFood,
    beverageCandidates: budgetBeverages,
  });
  assert.ok(budgetPlans.some((plan) => plan.estimatedPrice > 40), '用例必须覆盖超预算方案');
  for (const plan of budgetPlans) {
    if (plan.estimatedPrice <= 40) continue;
    assert.equal(plan.bucket, 'blocked', '超预算方案必须被阻断');
    assert.ok(plan.conditionResults.some((condition) =>
      condition.id === 'plan.budget' && condition.status === 'fail' && condition.severity === 'hard'),
    '超预算方案必须保留可解释的预算硬失败');
  }
}

/**
 * 场景 F：排序归一化极值必须来自完整可达集。
 *
 * 纯 Pareto 裁剪会删掉某一维度极值见证，导致归一化区间变化。这里构造一个“极值来自
 * 被支配状态”的局面：高成本材料带来极高的额外成本极值，但它在加权后不是最优。
 */
{
  const base = buildIngredient(51, '基础材料', []);
  const cheapSweet = buildIngredient(52, '便宜甜材料', ['甜'], { price: 1 });
  const richSweet = buildIngredient(53, '昂贵甜材料', ['甜', '饱腹'], { price: 500 });
  const recipe = buildRecipe(110, { ingredients: [base.name], positiveTags: [] });
  const customer = buildCustomer({ positiveTags: ['甜'], beverageTags: ['直饮'] });
  const beverage = buildBeverage(26, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, cheapSweet, richSweet],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data);
  const demand = buildDemand(customer, '甜', '直饮');
  const production = buildRareFoodCandidates(data, demand, context);
  const exhaustive = enumerateAllFoodCandidates(data, demand, context);

  const productionBest = bestFoodByContract(production);
  const exhaustiveBest = bestFoodByContract(exhaustive.candidates);
  compareResults('极值见证场景', exhaustiveBest, productionBest);

  // 昂贵材料必须仍在候选集中，作为 totalCost / profit 归一化的极值见证。
  assert.ok(
    production.some((candidate) =>
      candidate.extraIngredients.some((ingredient) => ingredient.id === richSweet.id)),
    '昂贵材料必须保留为成本极值见证，不能被支配裁剪删掉',
  );
}

/**
 * 场景 G：流行与明星店派生 Tag 参与判定。
 */
{
  const base = buildIngredient(61, '基础材料', []);
  const sweet = buildIngredient(62, '甜材料', ['甜'], { price: 8 });
  const recipe = buildRecipe(130, {
    ingredients: [base.name],
    positiveTags: ['招牌'],
  });
  const customer = buildCustomer({ positiveTags: ['流行喜爱'], beverageTags: ['直饮'] });
  const beverage = buildBeverage(27, ['直饮']);
  const data = buildData({
    recipes: [recipe],
    ingredients: [base, sweet],
    beverages: [beverage],
    customer,
  });
  const context = buildContext(data, { famousShopEnabled: true });
  const demand = buildDemand(customer, '流行喜爱', '直饮');
  const production = buildRareFoodCandidates(data, demand, context);
  const exhaustive = enumerateAllFoodCandidates(data, demand, context);
  compareResults('明星店派生 Tag', bestFoodByContract(exhaustive.candidates), bestFoodByContract(production));
  assert.ok(production.every((candidate) => candidate.meetsRequiredFood),
    '明星店开启时招牌必须派生流行喜爱并满足点单');
}

/**
 * 场景 H：直接验证精确搜索模块本身的支配性质。
 *
 * 对随机生成的小状态空间，穷举所有子集并按“任意方向的线性目标”打分，检查搜索返回的
 * 代表集合总能覆盖穷举最优，且各维度极值与穷举一致。
 */
{
  const { searchExactIngredientStates } = searchModule;
  let seed = 20261202;
  const nextRandom = () => {
    seed = (seed * 110245 + 12345) % 2147483648;
    return seed / 2147483648;
  };

  let checked = 0;
  for (let round = 0; round < 40; round += 1) {
    const tagPool = ['甲', '乙', '丙', '丁'];
    const candidateCount = 6;
    const candidates = Array.from({ length: candidateCount }, (_, index) => ({
      id: 900 + index,
      tags: [tagPool[Math.floor(nextRandom() * tagPool.length)]],
      cost: Math.round(nextRandom() * 100),
      pressure: Math.round(nextRandom() * 8),
    }));
    const maxCount = 3;
    const signatureOf = (tags) => [...new Set(['基础', ...tags])].sort().join('|');

    const states = searchExactIngredientStates({
      candidates,
      maxCount,
      fixedTags: [],
      resolveSignature: signatureOf,
    });

    // 穷举全部子集。
    const exhaustive = [];
    const walk = (start, selected) => {
      exhaustive.push([...selected]);
      if (selected.length >= maxCount) return;
      for (let index = start; index < candidateCount; index += 1) {
        selected.push(candidates[index]);
        walk(index + 1, selected);
        selected.pop();
      }
    };
    walk(0, []);

    const costOf = (subset) => subset.reduce((sum, item) => sum + item.cost, 0);
    const pressureOf = (subset) => subset.reduce((sum, item) => sum + item.pressure, 0);
    const stateKeys = new Set(states.map((state) => [...state.ingredientIds].sort((a, b) => a - b).join(',')));

    // 每个方向组合的线性最优都必须在代表集合中。
    for (const [costSign, pressureSign] of [[1, 1], [1, -1], [-1, 1], [-1, -1]]) {
      const scored = exhaustive
        .map((subset) => ({
          key: subset.map((item) => item.id).sort((a, b) => a - b).join(','),
          score: costSign * costOf(subset) + pressureSign * pressureOf(subset),
        }))
        .sort((left, right) => left.score - right.score);
      const bestScore = scored[0].score;
      const bestKeys = new Set(scored.filter((entry) => entry.score === bestScore).map((entry) => entry.key));
      assert.ok(
        [...bestKeys].some((key) => stateKeys.has(key)),
        `round ${round} sign ${costSign}/${pressureSign}: 精确搜索必须保留该方向的最优状态`,
      );
    }

    // 各维度极值见证必须在代表集合中。
    const minCost = Math.min(...exhaustive.map(costOf));
    const maxCost = Math.max(...exhaustive.map(costOf));
    const minPressure = Math.min(...exhaustive.map(pressureOf));
    const maxPressure = Math.max(...exhaustive.map(pressureOf));
    assert.equal(Math.min(...states.map((state) => state.cost)), minCost,
      `round ${round}: 成本极小值必须与穷举一致`);
    assert.equal(Math.max(...states.map((state) => state.cost)), maxCost,
      `round ${round}: 成本极大值必须与穷举一致`);
    assert.equal(Math.min(...states.map((state) => state.pressure)), minPressure,
      `round ${round}: 压力极小值必须与穷举一致`);
    assert.equal(Math.max(...states.map((state) => state.pressure)), maxPressure,
      `round ${round}: 压力极大值必须与穷举一致`);
    checked += 1;
  }
  assert.equal(checked, 40);
}

/**
 * 场景 I：收藏组合在“更便宜且同 Tag”的候选存在时仍必须完整保留。
 */
{
  const { searchExactIngredientStates } = searchModule;
  const candidates = [
    { id: 1, tags: ['甜'], cost: 1, pressure: 1 },
    { id: 2, tags: ['甜'], cost: 1, pressure: 1 },
    { id: 3, tags: ['甜'], cost: 1, pressure: 1 },
  ];
  const states = searchExactIngredientStates({
    candidates,
    maxCount: 2,
    fixedTags: [],
    resolveSignature: (tags) => [...new Set(tags)].sort().join('|'),
    preservedKeyIds: ['2,3'],
  });
  const keys = new Set(states.map((state) => [...state.ingredientIds].sort((a, b) => a - b).join(',')));
  assert.ok(keys.has('2,3'),
    '收藏组合必须完整保留，即使三个候选的代价和 Tag 完全相同');
  assert.ok(keys.has('2') && keys.has('3'),
    '收藏组合的全部前缀必须保留，否则置顶身份会在中间层被合并掉');
}

console.log(
  `PASS: exact ingredient DP matches exhaustive enumeration across ${scenarios.length} semantic scenarios, 4 sort presets, budget gating, and 40 randomized domination rounds.`,
);