import assert from 'node:assert/strict';
import { createServer } from 'vite';

const vite = await createServer({
  configFile: 'apps/companion/vite.config.ts',
  server: { middlewareMode: true },
  appType: 'custom',
  logLevel: 'silent',
});

let requestModule;
let resultModule;
let cookersModule;
let preferencesModule;
try {
  [requestModule, resultModule, cookersModule, preferencesModule] = await Promise.all([
    vite.ssrLoadModule('/src/companion/bridge/v1-request.ts'),
    vite.ssrLoadModule('/src/companion/bridge/v1-result.ts'),
    vite.ssrLoadModule('/src/companion/domain/cookers.ts'),
    vite.ssrLoadModule('/src/companion/preferences.ts'),
  ]);
  await run({ requestModule, resultModule, cookersModule, preferencesModule });
} finally {
  await vite.close();
}

async function run({ requestModule, resultModule, cookersModule, preferencesModule }) {
  const {
    buildWebRecommendationRequest,
    buildWebRequestId,
    resolveBeverageTagId,
    resolveFoodTagId,
  } = requestModule;
  const {
    evaluateWebRecommendationResult,
    parseInboundRecommendationMessage,
  } = resultModule;
  const { buildRuntimeSets } = cookersModule;
  const { normalizeCompanionPreferences, readSharedCompanionPreferences } = preferencesModule;
  const WEB_RECOMMENDATION_STRATEGY = requestModule.WEB_RECOMMENDATION_STRATEGY;
  const data = {
    source: 'runtime',
    status: 'test',
    recipes: [{
      id: 33,
      recipeId: 39,
      name: '桃花羹',
      description: '',
      ingredients: ['蜂蜜'],
      positiveTags: ['甜'],
      negativeTags: [],
      cooker: '煮锅',
      baseCookTime: 6,
      dlc: 0,
      level: 1,
      price: 40,
      from: {},
    }],
    ingredients: [
      { id: 21, name: '蜂蜜', description: '', type: '', tags: ['甜'], dlc: 0, level: 1, price: 5, from: {} },
      { id: 24, name: '桃子', description: '', type: '', tags: ['果味'], dlc: 0, level: 1, price: 6, from: {} },
    ],
    beverages: [
      { id: 17, name: '教父', description: '', tags: ['高酒精'], dlc: 0, level: 1, price: 60, from: {} },
    ],
    normalCustomers: [],
    rareCustomers: [],
    rareCustomerProfiles: [],
    foodTagIdMap: { '-3': '昂贵', '0': '肉', '19': '招牌' },
    beverageTagIdMap: { '2': '高酒精' },
    tagPriorityRules: [],
  };
  const customer = {
    id: 9,
    name: '比那名居天子',
    description: '',
    dlc: 0,
    places: ['博丽神社'],
    price: [200, 400],
    enduranceLimit: 1,
    positiveTags: ['昂贵'],
    negativeTags: [],
    beverageTags: ['高酒精'],
    collection: false,
    evaluation: {},
    spellCards: { positive: [], negative: [] },
  };
  const runtime = {
    availableRecipeIds: [33],
    availableBeverageIds: [17],
    availableIngredientIds: [21, 24],
    ownedIngredientQty: { 21: 5, 24: 5 },
    ownedBeverageQty: { 17: 5 },
    placedCookerTypeIds: [1],
    placedCookers: [],
    placedCookerSnapshotComplete: true,
    placedCookerControllerCount: 1,
    placedCookerEmptyControllerCount: 1,
    placedCookerLockedControllerCount: 0,
    placedCookerReadFailureCount: 0,
    placedCookerStatus: 'test',
    popularFoodTag: null,
    popularHateFoodTag: null,
    famousShopEnabled: false,
  };
  const preferences = normalizeCompanionPreferences({});

  // ---- Tag resolution: runtime map first, then frozen dynamic IDs; unknown tags fail. ----
  assert.equal(resolveFoodTagId(data, '昂贵'), -3);
  assert.equal(resolveFoodTagId(data, '大份'), -1);
  assert.equal(resolveFoodTagId(data, '流行喜爱'), -20);
  assert.equal(resolveFoodTagId(data, '招牌'), 19);
  assert.equal(resolveFoodTagId(data, '不存在的 Tag'), null);
  assert.equal(resolveBeverageTagId(data, '高酒精'), 2);
  assert.equal(resolveBeverageTagId(data, '昂贵'), null, 'Food tags must not leak into beverage tags');

  // ---- Request ID stays within the V1 pattern. ----
  assert.match(buildWebRequestId(1), /^[A-Za-z0-9._:-]{1,128}$/u);
  assert.match(buildWebRequestId(2), /^[A-Za-z0-9._:-]{1,128}$/u);

  // ---- Full meal request: no selection, material_cost_first, sorted availability. ----
  const built = buildWebRecommendationRequest({
    requestId: 'audit-1',
    customer,
    foodTag: '昂贵',
    beverageTag: '高酒精',
    runtime,
    data,
    preferences,
  });
  assert.equal(built.ok, true);
  const request = built.request;
  assert.equal(WEB_RECOMMENDATION_STRATEGY, 'material_cost_first');
  assert.deepEqual(request.payload.order, { food_tag_id: -3, beverage_tag_id: 2 });
  assert.equal(request.payload.options.recommendation_strategy, 'material_cost_first');
  assert.equal(request.payload.options.mystia_cooker, false);
  assert.equal('selection' in request.payload, false, 'Full-meal mode must not send a selection');
  assert.deepEqual(request.payload.options.availability.foods.include, [33]);
  assert.deepEqual(request.payload.options.availability.beverages.include, [17]);
  assert.deepEqual(request.payload.options.availability.ingredients.include, [21, 24]);
  assert.equal('popular_trend' in request.payload.options, false, 'No trend tag when runtime trend is absent');

  // ---- Exclusions are removed from the availability whitelist. ----
  const excludedPreferences = normalizeCompanionPreferences({
    recommendationExclusions: { excludedIngredientIds: [21], excludedBeverageIds: [17] },
  });
  const excludedBuilt = buildWebRecommendationRequest({
    requestId: 'audit-2',
    customer,
    foodTag: '昂贵',
    beverageTag: '高酒精',
    runtime,
    data,
    preferences: excludedPreferences,
  });
  assert.equal(excludedBuilt.ok, false, 'No ingredient/beverage left must fail closed with a reason');
  assert.match(excludedBuilt.reason, /酒水|食材|料理/u);

  // ---- Dynamic order tags require an expressible trend; refuse instead of guessing. ----
  const popularOrder = buildWebRecommendationRequest({
    requestId: 'audit-3',
    customer: { ...customer, positiveTags: ['流行喜爱'] },
    foodTag: '流行喜爱',
    beverageTag: '高酒精',
    runtime,
    data,
    preferences,
  });
  assert.equal(popularOrder.ok, false);
  assert.match(popularOrder.reason, /流行喜爱/u);

  const popularTrendOrder = buildWebRecommendationRequest({
    requestId: 'audit-4',
    customer: { ...customer, positiveTags: ['流行喜爱'] },
    foodTag: '流行喜爱',
    beverageTag: '高酒精',
    runtime: { ...runtime, popularFoodTag: '肉' },
    data,
    preferences,
  });
  assert.equal(popularTrendOrder.ok, true);
  assert.deepEqual(popularTrendOrder.request.payload.options.popular_trend, { food_tag_id: 0, negative: false });

  for (const negative of [false, true]) {
    const trend = buildWebRecommendationRequest({
      requestId: `trend-${negative}`, customer, foodTag: '昂贵', beverageTag: '高酒精',
      runtime: { ...runtime, popularFoodTag: negative ? null : '肉', popularHateFoodTag: negative ? '肉' : null },
      data, preferences,
    });
    assert.equal(trend.ok, true);
    assert.deepEqual(trend.request.payload.options.popular_trend, { food_tag_id: 0, negative },
      'An ordinary order must still include the active trend');
  }
  for (const foodTag of ['昂贵', '流行喜爱']) {
    const dual = buildWebRecommendationRequest({
      requestId: 'dual-trend', customer, foodTag, beverageTag: '高酒精',
      runtime: { ...runtime, popularFoodTag: '肉', popularHateFoodTag: '招牌' }, data, preferences,
    });
    assert.equal(dual.ok, false, 'Two trends must not silently become one');
    assert.match(dual.reason, /只能表达一个趋势/u);
  }

  // ---- Inbound message parsing. ----
  const parsedResult = parseInboundRecommendationMessage({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{
      beverage_id: 17,
      price: 100,
      rating: 'exgood',
      food: { recipe_id: 39, extra_ingredient_ids: [21] },
      future_optional_field: true,
    }],
  });
  assert.equal(parsedResult.ok, true);
  assert.equal(parsedResult.message.meals.length, 1);

  const parsedError = parseInboundRecommendationMessage({
    type: 'recommendation.error',
    request_id: 'audit-1',
    code: 'busy',
    details: { path: 'payload', reason: 'in-flight-limit' },
  });
  assert.equal(parsedError.ok, true);
  assert.equal(parsedError.message.code, 'busy');

  for (const invalid of [
    { type: 'recommendation.result', request_id: 'audit-1' },
    { type: 'recommendation.result', request_id: 'audit-1', meals: [{ beverage_id: 17, price: -1, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }] },
    { type: 'recommendation.result', request_id: 'audit-1', meals: [{ beverage_id: 17, price: 1, rating: 'legendary', food: { recipe_id: 39, extra_ingredient_ids: [] } }] },
    { type: 'recommendation.result', request_id: 'audit-1', meals: [{ beverage_id: 17, price: 1, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [1.5] } }] },
    { type: 'recommendation.result', request_id: 'bad id with spaces', meals: [] },
    { type: 'recommendation.unknown', request_id: 'audit-1' },
    'not-an-object',
  ]) {
    assert.equal(parseInboundRecommendationMessage(invalid).ok, false);
  }

  // ---- Evaluation: recipe_id resolves the Food owner; stock, exclusions and duplicates. ----
  const runtimeSets = buildRuntimeSets(runtime, data);
  assert.ok(runtimeSets);
  const context = { data, runtime, runtimeSets, preferences };

  const usable = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'exgood', food: { recipe_id: 39, extra_ingredient_ids: [24] } }],
  }, context);
  assert.equal(usable.length, 1);
  assert.equal(usable[0].recipe?.name, '桃花羹');
  assert.equal(usable[0].beverage?.name, '教父');
  assert.equal(usable[0].availability, 'usable');
  assert.deepEqual(usable[0].extras, [{ id: 24, name: '桃子', count: 1 }]);
  assert.equal(usable[0].ratingLabel, '完美');
  assert.equal(usable[0].automationBlocked, false);

  const duplicated = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'good', food: { recipe_id: 39, extra_ingredient_ids: [24, 24] } }],
  }, context);
  assert.deepEqual(duplicated[0].extras, [{ id: 24, name: '桃子', count: 2 }], 'Multiplicity must be preserved');
  assert.equal(duplicated[0].automationBlocked, true);
  assert.equal(duplicated[0].availability, 'manual-only');
  assert.match(duplicated[0].issues.join('|'), /重复加料/u);

  const unknownRecipe = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 999, extra_ingredient_ids: [] } }],
  }, context);
  assert.equal(unknownRecipe[0].availability, 'unavailable');
  assert.match(unknownRecipe[0].issues.join('|'), /不在当前运行时目录/u);

  const unknownBeverage = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 999, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, context);
  assert.equal(unknownBeverage[0].availability, 'unavailable');
  assert.match(unknownBeverage[0].issues.join('|'), /酒水 ID 999/u);

  const outOfStockRuntime = { ...runtime, availableIngredientIds: [24], availableRecipeIds: [33] };
  const outOfStock = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, { ...context, runtime: outOfStockRuntime, runtimeSets: buildRuntimeSets(outOfStockRuntime, data) });
  assert.equal(outOfStock[0].availability, 'unavailable');
  assert.match(outOfStock[0].issues.join('|'), /蜂蜜/u);

  const lockedFoodRuntime = { ...runtime, availableRecipeIds: [] };
  const lockedFood = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, { ...context, runtime: lockedFoodRuntime, runtimeSets: buildRuntimeSets(lockedFoodRuntime, data) });
  assert.equal(lockedFood[0].availability, 'unavailable');
  assert.match(lockedFood[0].issues.join('|'), /未解锁/u);

  const excludedMeal = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [24] } }],
  }, {
    ...context,
    preferences: normalizeCompanionPreferences({
      recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [17] },
    }),
  });
  assert.equal(excludedMeal[0].availability, 'unavailable');
  assert.match(excludedMeal[0].issues.join('|'), /排除/u);

  // ---- Quantities: base + extra of the same ID must fit the owned count; -1 is infinite. ----
  const shortRuntime = { ...runtime, ownedIngredientQty: { 21: 1, 24: 5 } };
  const shortIngredient = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [21] } }],
  }, { ...context, runtime: shortRuntime, runtimeSets: buildRuntimeSets(shortRuntime, data) });
  assert.equal(shortIngredient[0].availability, 'unavailable');
  assert.match(shortIngredient[0].issues.join('|'), /蜂蜜.*库存不足/u);

  const infiniteRuntime = { ...runtime, ownedIngredientQty: { 21: -1, 24: -1 } };
  const infiniteIngredient = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [21, 24, 24] } }],
  }, { ...context, runtime: infiniteRuntime, runtimeSets: buildRuntimeSets(infiniteRuntime, data) });
  assert.equal(infiniteIngredient[0].availability, 'manual-only', 'Infinite stock passes quantity but duplicate extra stays manual-only');
  assert.doesNotMatch(infiniteIngredient[0].issues.join('|'), /库存不足/u);

  // Duplicate base ingredients consume two slots of the same stock.
  const duplicatedBaseData = {
    ...data,
    recipes: [{
      ...data.recipes[0],
      ingredients: ['蜂蜜', '蜂蜜'],
    }],
  };
  const duplicatedBaseRuntime = { ...runtime, ownedIngredientQty: { 21: 1, 24: 5 } };
  const duplicatedBase = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, {
    data: duplicatedBaseData,
    runtime: duplicatedBaseRuntime,
    runtimeSets: buildRuntimeSets(duplicatedBaseRuntime, duplicatedBaseData),
    preferences,
  });
  assert.equal(duplicatedBase[0].availability, 'unavailable');
  assert.deepEqual(duplicatedBase[0].baseIngredients, [{ id: 21, name: '蜂蜜', count: 2 }]);
  assert.match(duplicatedBase[0].issues.join('|'), /蜂蜜.*库存不足/u);

  // Beverage needs at least one unit unless infinite.
  const emptyBeverageRuntime = {
    ...runtime,
    availableBeverageIds: [17],
    ownedBeverageQty: { 17: 0 },
  };
  const emptyBeverage = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, { ...context, runtime: emptyBeverageRuntime, runtimeSets: buildRuntimeSets(emptyBeverageRuntime, data) });
  assert.equal(emptyBeverage[0].availability, 'unavailable');
  assert.match(emptyBeverage[0].issues.join('|'), /库存不足/u);

  // Cooker: missing complete snapshot cannot be claimed as usable.
  const noCookerRuntime = {
    ...runtime,
    placedCookerTypeIds: [],
    placedCookerSnapshotComplete: false,
    placedCookerControllerCount: 0,
    placedCookerEmptyControllerCount: 0,
  };
  const noCookerSnapshot = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, { ...context, runtime: noCookerRuntime, runtimeSets: buildRuntimeSets(noCookerRuntime, data) });
  assert.equal(noCookerSnapshot[0].availability, 'unverified');
  assert.equal(noCookerSnapshot[0].cookerUnverified, true);
  assert.match(noCookerSnapshot[0].issues.join('|'), /厨具.*状态未知/u);

  const missingCookerRuntime = { ...runtime, placedCookerTypeIds: [2], placedCookerSnapshotComplete: true };
  const missingCooker = evaluateWebRecommendationResult({
    type: 'recommendation.result',
    request_id: 'audit-1',
    meals: [{ beverage_id: 17, price: 100, rating: 'norm', food: { recipe_id: 39, extra_ingredient_ids: [] } }],
  }, { ...context, runtime: missingCookerRuntime, runtimeSets: buildRuntimeSets(missingCookerRuntime, data) });
  assert.equal(missingCooker[0].availability, 'unavailable');
  assert.match(missingCooker[0].issues.join('|'), /厨具.*未摆放/u);

  // ---- The bridge preference stays local: not part of the shared device profile. ----
  assert.equal(normalizeCompanionPreferences({}).recommendationSource, 'builtin');
  assert.equal(normalizeCompanionPreferences({ recommendationSource: 'web' }).recommendationSource, 'web');
  assert.equal(normalizeCompanionPreferences({ recommendationSource: 'unexpected' }).recommendationSource, 'builtin');
  const shared = readSharedCompanionPreferences(normalizeCompanionPreferences({ recommendationSource: 'web' }));
  assert.equal('recommendationSource' in shared, false, 'recommendationSource must not enter the device authority profile');

  console.log('bridge-mapping-audit: ok');
}