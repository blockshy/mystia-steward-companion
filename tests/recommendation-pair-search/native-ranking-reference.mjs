import assert from 'node:assert/strict';

// 此适配器只供离线测试：保留冻结 TypeScript 的候选、完整方案、八目标归一化及最终并列排序。
// 仅以独立 JavaScript 表达本轮已核实的原生评分/优先级变更，不读取 C# 输出来生成 expected。
// 原生标签基础规则对应 GuestGroupController.Evaluate；特殊改判必须显式选择，不能混为通用公式。
const list = value => value instanceof Set ? [...value] : Array.isArray(value) ? value : [];
const number = value => typeof value === 'number' && Number.isFinite(value) ? value : 0;
const nonnegative = value => typeof value === 'number' && Number.isFinite(value) ? Math.max(0, Math.trunc(value)) : null;
const price = plan => number(plan.estimatedPrice);
const has = (values, value) => list(values).includes(value);

/** 原生基础评价：本侧点单只加一次；其余独特标签喜好优先，之后按命中的点单数设档位边界。 */
export function nativeEvaluation(plan) {
  const demand = plan.demand ?? {}; const customer = demand.customer ?? {};
  let basics = 0, positive = 0, negative = 0;
  for (const [candidate, required, flag, likes, hates, likeKey] of [
    [plan.food, demand.requiredFoodTag, 'meetsRequiredFood', customer.positiveTags, customer.negativeTags, 'matchedPositiveTags'],
    [plan.beverage, demand.requiredBeverageTag, 'meetsRequiredBeverage', customer.beverageTags, customer.beverageNegativeTags, 'matchedTags'],
  ]) {
    if (!candidate) continue;
    if (candidate[flag] === true) basics++;
    const good = new Set(list(likes ?? candidate[likeKey]));
    const bad = new Set(list(hates ?? candidate.matchedNegativeTags));
    const tags = new Set(list(candidate.activeTags ?? [...list(candidate[likeKey]), ...list(candidate.matchedNegativeTags)]));
    tags.delete(required ?? '');
    for (const tag of tags) {
      if (good.has(tag)) positive++;
      else if (bad.has(tag)) negative++;
    }
  }
  const raw = basics + positive - negative;
  const evaluation = basics === 2 ? Math.max(2, Math.min(4, raw)) : Math.max(0, Math.min(basics === 1 ? 3 : 1, raw));
  return { basics, positive, negative, raw, evaluation };
}

/** Null=5 是剧情等级不足时的原生枚举，不能按“数值大于满意”误认为可推进。 */
export const storyScore = level => level >= 8 ? 4 : level >= 5 ? 3 : level >= 2 ? 2 : 5;

/** 独立验证本场等级表及预算策略。缺失/损坏表返回未知，绝不以价格、喜好或等级和代替伤害。 */
export function koishiMetrics(plan, planning = {}) {
  const table = planning.levelToDamage;
  const food = plan.food ?? {}; const beverage = plan.beverage ?? {};
  const levels = [food.recipe?.level, beverage.beverage?.level];
  const entries = table && !Array.isArray(table) && typeof table === 'object' ? Object.entries(table) : [];
  const valid = entries.length > 0 && entries.length <= 64 && entries.every(([key, value]) =>
    /^(0|[1-9][0-9]*)$/.test(key) && Number(key) <= 2147483647 && Number.isInteger(value) && value >= 0 && value <= 100000)
    && levels.every(level => Number.isInteger(level) && level >= 0 && Object.hasOwn(table, String(level)));
  if (!valid) return { known: false, feed: 0, rank: -Infinity };
  const feed = levels.reduce((sum, level) => sum + table[level], 0);
  const budget = nonnegative(planning.remainingBudget), target = nonnegative(planning.remainingScore), count = nonnegative(planning.remainingOrderCount);
  const cost = price(plan);
  const minimum = target > 0 && count != null ? Math.max(1, Math.ceil(target / (count + 1))) : null;
  let rank = budget == null ? 0 : cost <= budget ? 1e9 : -(cost - budget) * 10000;
  rank += minimum == null ? 0 : feed >= minimum ? 2e9 : -(minimum - feed) * 5e8;
  if (target > 0 && budget != null && feed > 0) {
    if (cost > budget) rank -= (cost - budget) * 1e6;
    else {
      const sustainable = feed >= target || cost * target <= budget * feed && !(count > 0 && budget - cost < 120);
      rank += (sustainable ? 3e9 : 0) + (feed >= target ? 1e9 : 0) + Math.round(feed * 1e6 / Math.max(1, cost));
    }
  }
  rank += feed * 1e7 - Math.ceil(number(food.resourcePressure) * 10) - cost - list(food.extraIngredients).length;
  return { known: true, feed, rank };
}

/** 完整旧方案先排序提供不变的八目标后缀；新前缀由原生事实计算。此处不剪枝、不截断。 */
export function sortNativePlans(plans, { legacySort, profile, sortContext = {}, missionTest = () => false, rule = null, planning = null }) {
  assert.equal(typeof legacySort, 'function', '必须提供冻结的完整排序入口');
  const fallback = legacySort(plans, profile, {});
  assert.equal(fallback.length, plans.length, '冻结入口不得先截断候选');
  const order = new Map(fallback.map((plan, index) => [plan, index]));
  assert.equal(order.size, plans.length, '完整方案集合不应重复引用同一对象');
  const mode = rule?.yuyukoProgressEvaluationMode ?? sortContext.specialYuyukoProgressEvaluationMode;
  const overridden = sortContext.specialPreferDamageLevel || sortContext.specialKoishiShieldRule || rule?.koishiShieldRule || mode === 'story-level-sum';
  const values = new Map(plans.map(plan => {
    const food = plan.food ?? {}, beverage = plan.beverage ?? {};
    const e = nativeEvaluation(plan);
    const blocked = plan.bucket === 'blocked';
    let pin = 0;
    if (!blocked) {
      if (sortContext.specialPreferDamageLevel) pin = 10000;
      if (missionTest(plan, sortContext)) pin = Math.max(pin, 50);
      if (food.customRecipePinned) pin = Math.max(pin, 40);
      const recipeKey = `${number(food.recipe?.id)}:${list(food.extraIngredients).map(x => x.id).sort((a, b) => a - b).join(',')}`;
      if (sortContext.pinFavoriteRecipe && has(sortContext.favoriteRecipeKeys, recipeKey)
        || sortContext.pinFavoriteBeverage && has(sortContext.favoriteBeverageIds, beverage.beverage?.id)) pin = Math.max(pin, 20);
    }
    const special = list(food.activeTags).filter(tag => has(sortContext.specialTargetFoodTags, tag)).length
      + list(beverage.activeTags).filter(tag => has(sortContext.specialTargetBeverageTags, tag)).length;
    const koishi = koishiMetrics(plan, planning ?? { levelToDamage: sortContext.specialKoishiLevelToDamage,
      remainingBudget: plan.budget?.remainingBudget, remainingScore: sortContext.specialKoishiRemainingScore,
      remainingOrderCount: sortContext.specialKoishiRemainingOrderCount });
    return [plan, { e, pin, special, koishi }];
  }));
  const bucket = { complete: 4, tradeoff: 3, preference: 2, blocked: 1 };
  const compareNumber = (a, b) => a === b ? 0 : a < b ? -1 : 1;
  return [...plans].sort((left, right) => {
    const l = values.get(left), r = values.get(right);
    const lf = left.food ?? {}, rf = right.food ?? {};
    // 订单服务的特殊阶段前缀由调用者在完整集合上追加；此函数覆盖公共排序本身。
    const prefix = [r.pin - l.pin,
      Number(right.bucket !== 'blocked' && Boolean(rf.customRecipePinned)) - Number(left.bucket !== 'blocked' && Boolean(lf.customRecipePinned)),
      left.bucket !== 'blocked' && right.bucket !== 'blocked' && lf.customRecipePinned && rf.customRecipePinned
        ? number(lf.customRecipeSortOrder ?? Number.MAX_SAFE_INTEGER) - number(rf.customRecipeSortOrder ?? Number.MAX_SAFE_INTEGER) : 0,
      (bucket[right.bucket] ?? 0) - (bucket[left.bucket] ?? 0), list(left.warnings).length - list(right.warnings).length,
      r.special - l.special,
      sortContext.specialPreferDamageLevel ? compareNumber(r.koishi.rank, l.koishi.rank) : 0,
      overridden ? 0 : r.e.evaluation - l.e.evaluation,
      sortContext.specialPreferHighFoodLevel ? number(rf.recipe?.level) - number(lf.recipe?.level) : 0,
      sortContext.specialPreferHighBeverageLevel ? number(right.beverage?.beverage?.level) - number(left.beverage?.beverage?.level) : 0];
    return prefix.find(value => value !== 0) ?? order.get(left) - order.get(right);
  });
}
