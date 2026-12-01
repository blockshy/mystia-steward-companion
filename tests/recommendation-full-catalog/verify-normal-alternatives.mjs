import assert from 'node:assert/strict';
import { expectedBeverageTags, expectedFoodTags } from './dynamic-native-oracle.mjs';

// 用完整目录、订单和库存独立复原实际材料、标签和特殊阶段条件。测试不调用选取器，
// 也不把“首选通过规则”当作其余九套同样通过的证据。排序及首选另与基线逐项比较。
const unique = values => [...new Set(values)];
const sortedTags = values => unique(values).sort();
const matches = (tags, wanted) => unique(wanted).filter(tag => tags.includes(tag)).length;
const identity = (food, drink) => JSON.stringify([
  food.foodId, food.recipeId, food.extraIngredientIds, drink.beverageId,
]);

/** 绑定生命周期的订单可能只含跟踪号；旧快照还支持只读的未绑定展示键。 */
export function normalOrderKey(order) {
  const id = order.orderKey || order.traceId;
  if (id && order.orderLifecycleSequence > 0) return id + '|lifecycle:' + order.orderLifecycleSequence;
  return ['unbound', order.firstSeenAtUtc ?? '', order.deskCode ?? 0, order.runtimeGuestId ?? 'unknown-runtime-guest',
    order.guestName ?? '', order.foodId ?? 0, order.beverageId ?? 0].join('|');
}

export function checkNormalStage(special, order, plan, primary, data) {
  const food = plan.executionFood, drink = plan.executionBeverage;
  const tags = food.activeTags, drinkTags = drink.activeTags, wanted = special.foodTargetTags ?? [];
  const type = special.challengeType;
  const phase = String(special.phase ?? '').replace(/\s/g, '').toLowerCase();
  const second = /phase2|阶段2|阶段二|second/.test(phase), third = /phase3|阶段3|阶段三|third/.test(phase);
  if (type === 'Story_WackyCookingCompetition' && !second && !third) {
    const normal = data.normalCustomers.find(x => x.id === order.guestId);
    const rare = order.specialBusinessRole && order.specialBusinessRole !== 'wacky-target-order'
      ? data.rareCustomers.find(x => x.id === order.guestId) : null;
    const likes = [...(order.foodPreferenceTags ?? []), ...(normal?.positiveTags ?? []), ...(rare?.positiveTags ?? [])];
    const drinks = [...(order.beveragePreferenceTags ?? []), ...(normal?.beverageTags ?? []), ...(rare?.beverageTags ?? [])];
    assert.ok(matches(tags, likes.filter(tag => tag !== '流行喜爱')) + matches(drinkTags, drinks) >= 3, '怪诞一阶段喜好门槛');
    assert.ok(!wanted.length || matches(tags, wanted) > 0, '怪诞一阶段悬赏');
    return;
  }
  assert.ok(!(second && type === 'Story_WackyCookingCompetition'), '怪诞二阶段普客不得有备选');
  if (type === 'Story_WackyCookingCompetition' && order.specialBusinessRole === 'wacky-koishi-boss'
      && special.wackyKoishiShieldBroken === false) {
    const likes = special.wackyKoishiFoodPreferenceTags;
    assert.ok(likes.length && matches(tags, likes) - matches(tags, special.wackyKoishiFoodHateTags) >= unique(likes).length - 1, '未破盾料理净喜好');
    assert.ok(special.wackyKoishiBeveragePreferenceTags.length && special.wackyKoishiBeveragePreferenceTags.every(tag => drinkTags.includes(tag)), '未破盾酒水线索');
    return;
  }
  assert.equal(food.foodId, order.foodId, '当前阶段要求精确匹配原点料理');
  assert.equal(drink.beverageId, order.beverageId, '当前阶段要求精确匹配原点酒水');
  if (type === 'Story_WackyCookingCompetition') {
    assert.ok(third);
    if (order.specialBusinessRole === 'wacky-koishi-boss') {
      assert.equal(special.wackyKoishiShieldBroken, true);
      for (const level of [food.recipe.level, drink.beverage.level]) {
        assert.ok(Number.isFinite(special.wackyKoishiLevelToDamage?.[level]), '破盾后料理及酒水等级均有现场映射');
      }
    } else assert.ok(matches(tags, wanted) > 0, '怪诞分身须命中当前悬赏');
  } else if (type === 'Challenge_Yuyuko' || type === 'Story_Yuyuko') {
    assert.ok(third);
    let score;
    if (type === 'Story_Yuyuko') {
      const sum = food.recipe.level + drink.beverage.level;
      score = sum >= 8 ? 4 : sum >= 5 ? 3 : sum >= 2 ? 2 : 5;
    } else {
      const customer = data.rareCustomerProfiles.find(x => x.id === 23);
      const extra = unique([food.cookerName, ...tags]).filter(tag => !food.recipe.positiveTags.includes(tag));
      assert.equal(matches(extra, customer.negativeTags), 0, '幽幽子修饰不含厌恶');
      score = matches(extra, customer.positiveTags) > 0 ? 3 : 2;
    }
    assert.ok(primary.executionMode === 'progress' ? score === 3 || score === 4 : primary.executionMode === 'refresh' && score === 2, '幽幽子的进度/清理层须与首选一致');
  } else if (type === 'Story_BloodPondHell') {
    assert.equal(order.runtimeGuestId, 1003);
    assert.equal(order.specialBusinessRole, 'yuuma-boss-order');
    assert.equal(unique(wanted).length, 2);
    assert.equal(wanted.every(tag => tags.includes(tag)), !primary.allowYuumaControlledProgression, '严格命中与受控推进不可混合');
  } else assert.fail('未知特殊经营产生普客备选：' + type);
}

/** 对一次完整 Worker 输出检查全部新增备选，返回用于覆盖率报告的数量。 */
export function verifyNormalAlternatives(result, args) {
  const { data, runtime, preferences, specialBusiness: special } = args;
  let counted = 0;
  for (const row of result.normalOrderDetailPlans ?? []) {
    const plans = row.alternativePlans ?? [];
    assert.ok(Array.isArray(plans) && plans.length <= 9, '含首选最多十套');
    if (!plans.length) continue;
    assert.ok(special?.active && special.challengeTypeAvailable && row.usesSpecialExecution, '固定点单、无解或状态不完整不能有备选');
    const order = row.order;
    const primary = result.normalExecutionTargets.find(x => x.orderKey === normalOrderKey(order))?.target;
    assert.ok(primary, '备选与首选必须属于同一订单生命周期');
    const seen = new Set([identity(row.executionFood, row.executionBeverage)]);
    for (const plan of plans) {
      const food = plan.executionFood, drink = plan.executionBeverage;
      const key = identity(food, drink);
      assert.ok(!seen.has(key), '同一菜、同一顺序的加料和同一酒水不能重复');
      seen.add(key);
      const recipe = data.recipes.find(x => x.id === food.foodId && x.recipeId === food.recipeId);
      const beverage = data.beverages.find(x => x.id === drink.beverageId);
      assert.ok(recipe && beverage && recipe.name === food.name && beverage.name === drink.name, '展示名称和游戏身份须一致');
      const extras = food.extraIngredientIds.map(id => data.ingredients.find(x => x.id === id));
      assert.ok(extras.every(Boolean));
      assert.deepEqual(food.extraIngredients.map(x => x.id), food.extraIngredientIds);
      assert.ok(recipe.ingredients.length + extras.length <= 5, '总食材五槽上限');
      assert.ok(runtime.availableRecipeIds.includes(recipe.id) && runtime.availableBeverageIds.includes(beverage.id));
      const stock = runtime.ownedBeverageQty[beverage.id];
      assert.ok(stock === -1 || stock >= 1, '备选酒水库存不足');
      const ingredients = [...recipe.ingredientIds, ...food.extraIngredientIds];
      const excluded = preferences.recommendationExclusions ?? {};
      assert.ok(!(excluded.excludedBeverageIds ?? []).includes(beverage.id), '不能使用已排除的酒水');
      for (const id of unique(ingredients)) {
        assert.ok(!(excluded.excludedIngredientIds ?? []).includes(id), '不能使用已排除的基础食材或加料');
        const need = ingredients.filter(other => other === id).length, qty = runtime.ownedIngredientQty[id];
        assert.ok(runtime.availableIngredientIds.includes(id) && (qty === -1 || qty >= need), '基础食材及重复加料库存不足');
      }
      const circumstances = { ...runtime, tagPriorityRules: data.tagPriorityRules };
      const actualFood = expectedFoodTags({ ...circumstances, recipe, extraIngredients: extras });
      const actualDrink = expectedBeverageTags({ ...circumstances, beverage });
      assert.deepEqual(sortedTags(food.activeTags), sortedTags(actualFood.activeTags), '料理实物标签');
      assert.deepEqual(sortedTags(drink.activeTags), sortedTags(actualDrink.activeTags), '酒水实物标签');
      assert.ok(typeof plan.executionReason === 'string' && plan.executionReason.trim().length > 0);
      assert.equal(plan.estimatedPrice, recipe.price + beverage.price, '显示价格与对应组合一致');
      if ((preferences.recommendationBudgetPolicy ?? 'block') === 'block' && !order.isFreeOrder && Number.isFinite(order.fund)) {
        assert.ok(plan.estimatedPrice <= Math.max(0, order.fund), '阻断预算策略不展示超支备选');
      }
      checkNormalStage(special, order, plan, primary, data);
      counted++;
    }
  }
  return counted;
}
