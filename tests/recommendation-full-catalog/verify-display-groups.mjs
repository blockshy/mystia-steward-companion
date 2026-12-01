import assert from 'node:assert/strict';
import { expectedBeverageTags, expectedFoodTags } from './dynamic-native-oracle.mjs';
import { checkNormalStage, normalOrderKey } from './verify-normal-alternatives.mjs';
import { nativeEvaluation, storyScore } from '../recommendation-pair-search/native-ranking-reference.mjs';

// 新输出只携带紧凑的原料和菜酒标识。按原目录、该订单和库存复原检查实物，
// 同一个稀客的不同点单须分别验证。固定普客仅展示原单，不据此声称当前有库存可制作。
const ids = items => items.map(item => item.id);
const unique = (items, key) => assert.equal(new Set(items.map(key)).size, items.length, '展示身份重复');
const tier = (items, limit) => assert.ok(Array.isArray(items) && items.length > 0 && items.length <= limit, '超过展示上限');
const foodKey = v => JSON.stringify([v.recipeId, v.productKind, v.supplySource, v.productionId, v.productionRecipeId, ids(v.extraIngredients)]);
const officialIdentity = (food, drink) => JSON.stringify([food.recipe.id, food.recipe.recipeId, food.productKind ?? null,
  food.supplySource ?? null, food.productionRecipe?.id ?? null, ids(food.extraIngredients), drink.beverage.id]);

function checkStock(runtime, policy, recipe, extras, beverage, variant) {
  const excluded = policy.recommendationExclusions ?? {};
  assert.ok(!(excluded.excludedBeverageIds ?? []).includes(beverage.id));
  const available = (map, id, count) => map[id] === -1 || Number.isInteger(map[id]) && map[id] >= count;
  assert.ok(runtime.availableBeverageIds.includes(beverage.id) && available(runtime.ownedBeverageQty, beverage.id, 1), '酒水库存不足');
  if (variant.supplySource === 'stored') {
    assert.ok(runtime.storedDarkCuisineCount > 0, '保温箱没有已确认成品');
    return;
  }
  assert.ok(runtime.availableRecipeIds.includes(recipe.id), '未解锁配方');
  if (policy.filterMissingCookers) {
    assert.ok(runtime.placedCookers.some(c => !c.challengeLocked && (c.typeNames ?? []).includes(recipe.cooker)), '厨具未放置或停用');
  }
  for (const extra of extras) assert.ok(!extra.tags.some(tag => recipe.negativeTags.includes(tag)), '加料触发配方黑暗料理条件');
  const ingredients = [...recipe.ingredientIds, ...ids(extras)];
  assert.ok(ingredients.length <= 5, '超出五个食材槽');
  for (const id of new Set(ingredients)) {
    assert.ok(!(excluded.excludedIngredientIds ?? []).includes(id), '使用已排除食材');
    assert.ok(runtime.availableIngredientIds.includes(id) &&
      available(runtime.ownedIngredientQty, id, ingredients.filter(x => x === id).length), '基础材料与重复加料库存不足');
  }
}

// 独立复核稀客明确出现在这组实录/构造输入中的阶段规则。普通经营允许喜好备选，
// 不把未命中双侧点单一概当作非法，并单独复核来源、预算、阶段目标和库存。
function checkRareStage(args, row, food, drink, bucket) {
  const order = row.order, special = args.specialBusiness;
  const customer = row.customer;
  const plan = { food, beverage: drink, demand: { customer, requiredFoodTag: order.foodTag, requiredBeverageTag: order.beverageTag } };
  const native = nativeEvaluation(plan);
  if (bucket === 'complete' || bucket === 'tradeoff') assert.equal(native.basics, 2, '完整/权衡方案必须满足两侧点单');
  if (!special?.active) return;
  const role = order.specialBusinessRole, phase = String(special.phase).replace(/\s+/g, '').toLowerCase();
  const second = /phase2|阶段二|阶段2/.test(phase), third = /phase3|阶段三|阶段3/.test(phase);
  if (special.challengeType === 'Story_WackyCookingCompetition' && role !== 'wacky-koishi-boss') {
    const targets = special.foodTargetTags ?? [];
    if (targets.length) assert.ok(targets.some(t => food.activeTags.includes(t)), '怪诞料理悬赏');
    if (third) assert.ok(native.basics === 2 && native.evaluation === 4 && native.positive >= 2 && native.negative === 0);
  }
  if (special.challengeType === 'Story_WackyCookingCompetition' && second) {
    assert.equal(native.basics, 2, '怪诞二阶段双侧点单');
    const targets = special.foodTargetTags ?? [];
    if (targets.length) assert.ok(targets.some(t => food.activeTags.includes(t)), '怪诞二阶段悬赏');
    const positives = new Set(customer.positiveTags), beverageLikes = new Set(customer.beverageTags);
    const foodNeg = food.activeTags.filter(t => t !== order.foodTag && !positives.has(t) && customer.negativeTags.includes(t));
    const boozeNeg = drink.activeTags.filter(t => t !== order.beverageTag && !beverageLikes.has(t) && customer.beverageNegativeTags?.includes(t));
    assert.equal(boozeNeg.length, 0);
    assert.ok(native.evaluation === 4 && native.positive >= 2 && (native.negative === 0 ||
      foodNeg.length === 1 && targets.length === 1 && foodNeg[0] === targets[0]), '怪诞高评价或已验证的强制厌恶窄例外');
  }
  if (special.challengeType === 'Story_WackyCookingCompetition' && third && role === 'wacky-koishi-boss') {
    assert.ok(special.wackyKoishiRulesAvailable && special.wackyKoishiLevelToDamage);
    if (special.wackyKoishiShieldBroken) {
      assert.equal(native.basics, 2);
      for (const level of [food.recipe.level, drink.beverage.level]) assert.ok(Number.isFinite(special.wackyKoishiLevelToDamage?.[level]));
    } else {
      const likes = special.wackyKoishiFoodPreferenceTags, hates = special.wackyKoishiFoodHateTags;
      assert.ok(likes.filter(t => food.activeTags.includes(t)).length - hates.filter(t => food.activeTags.includes(t)).length >= new Set(likes).size - 1);
      assert.ok(special.wackyKoishiBeveragePreferenceTags.every(t => drink.activeTags.includes(t)));
    }
  }
  if ((special.challengeType === 'Story_Yuyuko' || special.challengeType === 'Challenge_Yuyuko') && role === 'yuyuko-boss-order') {
    if (second || third) assert.equal(native.basics, 2);
    if (second) assert.ok(native.negative === 0 && native.evaluation === 4);
    if (third && special.challengeType === 'Challenge_Yuyuko') assert.ok(native.negative === 0 && native.evaluation >= 3);
    if (special.challengeType === 'Story_Yuyuko' && third) assert.ok([3, 4].includes(storyScore(food.recipe.level + drink.beverage.level)));
  }
  if (['Story_Mizuchi', 'Story_Mizuchi_1', 'Story_Mizuchi_2', 'Story_Mizuchi_3'].includes(special.challengeType)) {
    assert.equal(native.basics, 2);
    const extraId = special.challengeType === 'Story_Mizuchi' ? 5002 : 5005;
    assert.ok(role.endsWith('possessed-order') || role.endsWith('ordinary-order'));
    assert.equal(ids(food.extraIngredients).filter(id => id === extraId).length, role.endsWith('possessed-order') ? 1 : 0);
  }
  if (special.challengeType === 'Story_BloodPondHell' && role === 'yuuma-boss-order') {
    assert.equal(native.basics, 2);
    assert.equal(new Set(special.foodTargetTags).size, 2);
    assert.ok(special.foodTargetTags.every(t => food.activeTags.includes(t)));
  }
}

/** 核验每种已展示做法的全部酒水；旧有前八十份完整稀客方案另外用于逐项比对共同结果。 */
export function verifyDisplayGroups(result, args, expanded = false) {
  const stats = { rareOrders: 0, normalOrders: 0, rarePairs: 0, normalPairs: 0, fixed: 0, stockFallback: 0, inFullPlans: 0, primary: 0, emptyRare: 0,
    dishes: 0, variants: 0, maxDishes: 0, maxVariants: 0, maxDrinks: 0 };
  for (const [rare, rows] of [[true, result.recommendations ?? []], [false, result.normalOrderDetailPlans ?? []]]) {
    for (const row of rows) {
      // 新方案可超出旧树的 3×3×3 窗口。把每份实际做法独立交给下方的游戏规则验证，
      // 不能只拿前三级兼容字段推断第 4–8 套也合法。
      const groups = expanded ? verifyOrderDisplayPlans(row) : row.displayGroups ?? [];
      const plans = row.executionPlans ?? [], limit = expanded ? 8 : 3;
      if (!groups.length) {
        if (rare) {
          if (plans.length) {
            const { food, beverage } = plans[0], recipe = food.productionRecipe ?? food.recipe;
            // 数量与可用编号矛盾或重复份数不足时，旧主选仍回传以维持既有诊断；
            // 新分组必须撤回。不能仅因分组为空就把任意有内容的稀客都视作通过。
            const stock = args.runtime.ownedIngredientQty, drinks = args.runtime.ownedBeverageQty;
            const lacks = (map, id, count) => map?.[id] !== -1 && !(Number.isInteger(map?.[id]) && map[id] >= count);
            const needed = [...recipe.ingredientIds, ...ids(food.extraIngredients)];
            assert.ok(lacks(drinks, beverage.beverage.id, 1) || (food.supplySource === 'stored'
              ? !(args.runtime.storedDarkCuisineCount > 0)
              : needed.some(id => lacks(stock, id, needed.filter(x => x === id).length))),
            '库存充足且首选有效的稀客订单缺少显示分组');
            stats.stockFallback++;
          } else stats.emptyRare++;
        }
        continue;
      }
      tier(groups, limit); if (!expanded) unique(groups, g => g.foodId);
      stats.maxDishes = Math.max(stats.maxDishes, groups.length);
      stats[rare ? 'rareOrders' : 'normalOrders']++;
      const primary = rare ? plans[0] : result.normalExecutionTargets?.find(x => x.orderKey === normalOrderKey(row.order))?.target;
      const fixed = !rare && !row.usesSpecialExecution;
      if (fixed) { assert.ok(!args.specialBusiness?.active); stats.fixed++; }
      const official = new Map(plans.map(p => [officialIdentity(p.food, p.beverage), p]));
      const data = args.data, runtime = args.runtime, preferences = args.preferences;
      const circumstances = { ...runtime, tagPriorityRules: data.tagPriorityRules };
      for (const [i, group] of groups.entries()) {
        tier(group.variants, limit); unique(group.variants, foodKey); stats.dishes++;
        stats.maxVariants = Math.max(stats.maxVariants, group.variants.length);
        for (const [j, variant] of group.variants.entries()) {
          tier(variant.beverages, limit); unique(variant.beverages, d => d.id); stats.variants++;
          stats.maxDrinks = Math.max(stats.maxDrinks, variant.beverages.length);
          const recipe = data.recipes.find(x => x.id === group.foodId && x.recipeId === variant.recipeId);
          const base = variant.productionId == null ? recipe : data.recipes.find(x =>
            x.id === variant.productionId && x.recipeId === variant.productionRecipeId);
          assert.ok(recipe && base, '目录缺少实际料理/制作基底');
          assert.equal(group.name, recipe.name);
          assert.deepEqual(variant.baseIngredients?.map(e => e.name), base.ingredients);
          assert.deepEqual(variant.baseIngredients?.map(e => e.id), base.ingredientIds);
          assert.equal(variant.cooker, base.cooker);
          const extras = variant.extraIngredients.map(x => {
            const entry = data.ingredients.find(v => v.id === x.id); assert.equal(entry?.name, x.name); return entry;
          });
          const food = { recipe, extraIngredients: extras, productKind: variant.productKind, supplySource: variant.supplySource,
            productionRecipe: variant.productionId == null ? undefined : base,
            activeTags: expectedFoodTags({ ...circumstances, recipe, extraIngredients: extras }).activeTags };
          food.meetsRequiredFood = food.activeTags.includes(row.order.foodTag);
          for (const [k, d] of variant.beverages.entries()) {
            const isPrimary = i + j + k === 0;
            assert.equal(d.primary, isPrimary, '只有原首选可标首选');
            if (isPrimary) stats.primary++;
            const beverage = data.beverages.find(x => x.id === d.id);
            assert.equal(beverage?.name, d.name, '酒水身份名称');
            assert.equal(d.estimatedPrice, recipe.price + beverage.price); assert.ok(d.reason?.trim());
            assert.ok(['complete', 'tradeoff', 'preference'].includes(d.bucket));
            const drink = { beverage, activeTags: expectedBeverageTags({ ...circumstances, beverage }).activeTags };
            drink.meetsRequiredBeverage = drink.activeTags.includes(row.order.beverageTag);
            if (fixed) {
              // 原单本来就按指定菜酒，不受稀客筛选策略改变。新增紧凑投影仍需逐份确认库存。
              const need = [...base.ingredientIds, ...ids(extras)];
              for (const id of need) assert.ok(runtime.ownedIngredientQty[id] === -1 || runtime.ownedIngredientQty[id] >= need.filter(x => x === id).length);
              assert.ok(runtime.ownedBeverageQty[d.id] === -1 || runtime.ownedBeverageQty[d.id] >= 1);
            } else checkStock(runtime, preferences, base, extras, beverage, variant);
            const budget = rare ? row.budget?.remainingBudget : row.order.fund;
            // 展示超额只针对本单已知的付款额度。金额从原目录重算，并与当前实际采用的
            // 预算策略对照；免单、明确不付款、忽略或缺少额度时禁止用零冒充超额。
            const policy = (rare ? row.budget?.policy : undefined) ?? preferences.recommendationBudgetPolicy ?? 'block';
            const willPay = rare ? row.budget?.willPayMoney : row.order.willPayMoney;
            const difference = d.estimatedPrice - Math.max(0, Math.trunc(budget));
            const expectedOverrun = policy !== 'ignore' && !row.order.isFreeOrder && willPay !== false
              && Number.isFinite(budget) && difference > 0 ? difference : undefined;
            assert.equal(d.overBudget, expectedOverrun, '超额提示须属于同一桌的真实搭配');
            if (!fixed && (preferences.recommendationBudgetPolicy ?? 'block') === 'block' && !row.order.isFreeOrder && Number.isFinite(budget))
              assert.ok(d.estimatedPrice <= Math.max(0, budget), '阻断预算策略启用时超支');
            if (rare) {
              const key = officialIdentity(food, drink), full = official.get(key);
              if (isPrimary) assert.equal(key, officialIdentity(primary.food, primary.beverage));
              if (full) { assert.equal(d.bucket, full.bucket); stats.inFullPlans++; }
              checkRareStage(args, row, food, drink, d.bucket); stats.rarePairs++;
            } else {
              if (isPrimary) {
                assert.equal(group.foodId, row.executionFood.foodId); assert.equal(d.id, row.executionBeverage.beverageId);
                assert.deepEqual(ids(extras), row.executionFood.extraIngredientIds);
              }
              if (fixed) {
                assert.equal(groups.length * group.variants.length * variant.beverages.length, 1);
                assert.equal(group.foodId, row.order.foodId); assert.equal(d.id, row.order.beverageId);
              } else {
                assert.ok(primary);
                checkNormalStage(args.specialBusiness, row.order, {
                  executionFood: { ...food, foodId: recipe.id, cookerName: base.cooker },
                  executionBeverage: { ...drink, beverageId: beverage.id },
                }, primary, data);
              }
              stats.normalPairs++;
            }
          }
        }
      }
    }
  }
  if (!expanded) stats.expanded = verifyDisplayGroups(result, args, true);
  return stats;
}

const pick = (item, keys) => Object.fromEntries(keys.filter(key => Object.hasOwn(item, key)).map(key => [key, item[key]]));
const methodFields = ['recipeId','baseIngredients','extraIngredients','productKind','supplySource','productionId',
  'productionRecipeId','productionName','cooker','cookerId'];
const headerFields = ['foodId','name','beverage','estimatedPrice','bucket','overBudget'];

/** 以固定菜酒和完整制作来源检查每套标题及各配方归属，再将它们交给相同的独立游戏规则核验。 */
export function verifyOrderDisplayPlans(row) {
  const plans = row.displayPlans ?? [], legacy = row.displayGroups ?? [];
  assert.equal(plans.length === 0, legacy.length === 0, '固定方案与库存、执行首项的准入必须一致');
  const headers = new Set(), dishes = new Set();
  let repeats = false;
  return plans.map((plan, i) => {
    assert.ok(!Object.hasOwn(plan, 'primary') && !Object.hasOwn(plan, 'beverages'));
    tier(plan.variants, 8);
    const source = method => JSON.stringify([method.recipeId,method.cooker,method.cookerId,method.productKind,
      method.supplySource,method.productionId,method.productionRecipeId,method.productionName]);
    const base = source(plan.variants[0]);
    const key = JSON.stringify([plan.foodId,plan.beverage.id,plan.estimatedPrice,plan.bucket,base]);
    assert.ok(!headers.has(key), '固定方案重复'); headers.add(key);
    if (dishes.has(plan.foodId)) repeats = true;
    else { assert.ok(!repeats, '不同主菜应优先展示'); dishes.add(plan.foodId); }
    if (!i) {
      assert.equal(plan.foodId, legacy[0].foodId);
      const lead = legacy[0].variants[0];
      assert.deepEqual(pick(lead,methodFields),pick(plan.variants[0],methodFields));
      assert.equal(plan.beverage.id,lead.beverages[0].id);
    }
    return {foodId:plan.foodId,name:plan.name,variants:plan.variants.map((method, j) => {
      assert.equal(source(method),base,'同一套方案的制作来源必须一致');
      assert.ok(!Object.hasOwn(method,'beverages'));
      return {...method,beverages:[{...plan.beverage,...pick(plan,['estimatedPrice','bucket','overBudget']),
        reason:method.reason,primary:i === 0 && j === 0}]};
    })};
  });
}

/** 摘要只需完整方案的标题和制作字段，不传旧的整套配对树、首选标记或详细评分理由。 */
export function verifyFocusDisplayGroups(result, summary) {
  if (!summary) return;
  for (const field of ['recommendations','normalOrderDetailPlans']) {
    const display = result[field], focused = summary[field];
    assert.equal(focused.length, display.length);
    for (const [i, row] of display.entries()) {
      const view = focused[i];
      assert.ok(!Object.hasOwn(view,'displayPair') && !Object.hasOwn(view,'displayGroups'), '游戏摘要不重复传输旧配对树');
      const expected = row.displayPlans?.length ? row.displayPlans.map(plan => ({
        ...pick(plan,headerFields), variants:plan.variants.map(method => pick(method,methodFields)),
      })) : undefined;
      assert.deepEqual(view.displayPlans,expected,'摘要须保留方案顺序和每份配方的实际材料、来源及价格');
    }
  }
}
