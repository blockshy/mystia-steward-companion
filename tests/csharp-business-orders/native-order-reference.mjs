import assert from 'node:assert/strict';
import { sortNativePlans, nativeEvaluation, koishiMetrics } from '../recommendation-pair-search/native-ranking-reference.mjs';

// 冻结 TS 保留完整候选搜索、笛卡尔积值树、归一化范围、主方案投影和诊断。
// 此插件仅在 Vite 内存中替换本轮明确改变语义的函数入口，不写入 reference-client，
// 也不读取 C# 实际输出来拼接 expected。每个入口必须恰好匹配一次，否则立即失败。
export const orderReferenceFunctions = {
  'recommendation-engine/rare-orders.ts': ['sortRareOrderPlans'],
  'companion/domain/special-business/customer-profile.ts': ['resolveExactSpecialBusinessCustomer'],
  'companion/domain/special-business/normal-targets/shared.ts': ['buildSyntheticCustomer'],
  'companion/domain/service-recommendations.ts': [
    'buildSpecialBusinessSortContext', 'isSpecialBusinessFoodNegativeSafeCandidate',
    'filterSpecialBusinessExecutionPlans', 'isSpecialBusinessSafeExecutionPlan',
    'getFoodCandidatePinRank', 'getBeverageCandidatePinRank',
    'sortSpecialBusinessExecutionPlans', 'withSpecialBusinessPlanReasons',
  ],
};

export function nativeReferencePlugin(additional = {}) {
  const files = { ...orderReferenceFunctions };
  for (const [path, names] of Object.entries(additional)) files[path] = [...new Set([...(files[path] ?? []), ...names])];
  return { name: 'independent-native-rule-oracle', enforce: 'pre', transform(source, id) {
    const path = id.replaceAll('\\', '/');
    const key = Object.keys(files).find(value => path.endsWith(`/tests/reference-client/src/${value}`));
    if (!key) return null;
    let text = source;
    for (const name of files[key]) {
      const expression = new RegExp(`^(export )?function ${name}\\(`, 'gm');
      const matches = [...text.matchAll(expression)];
      assert.equal(matches.length, 1, `${key}:${name} 冻结入口结构发生变化，需重新人工核对适配边界`);
      text = text.replace(expression, `function __frozen_${name}(`);
      const exported = matches[0][1] ? 'export ' : '';
      text += `\n${exported}const ${name} = (...args: any[]) => { const hooks = globalThis.__mystiaNativeReference; const hook = hooks?.[${JSON.stringify(`${key}#${name}`)}] ?? hooks?.[${JSON.stringify(name)}]; return hook ? hook(__frozen_${name}, ...args) : __frozen_${name}(...args); };\n`;
    }
    return { code: text, map: null };
  } };
}

const list = value => value instanceof Set ? [...value] : value ?? [];
const stock = value => value === -1 ? 99 : Math.min(value ?? 0, 99);
const damageRank = (candidate, context, food) => {
  const item = candidate[food ? 'recipe' : 'beverage'];
  const probe = { food: { recipe: item }, beverage: { beverage: item } };
  const damage = koishiMetrics(probe, { levelToDamage: context.specialKoishiLevelToDamage });
  if (!damage.known) return 0;
  return 10000 + damage.feed * 50000 + item.level * 100 - Math.min(item.price, 999)
    + (food ? -Math.ceil(candidate.resourcePressure * 10) - candidate.extraIngredients.length : stock(candidate.ownedQuantity));
};

/** 只安装订单组合的新语义；原生特殊关卡的独立适配器可再往同一 hook 表注册函数。 */
export function installOrderReference({ engine, registry }) {
  const hooks = globalThis.__mystiaNativeReference = {};
  // 新增的酒水厌恶是原生画像事实；特殊身份的字段重建不能只复制旧三组标签。
  // 源没有该字段时仍保持冻结协议形状，不能凭空补空数组使旧数据差分失去意义。
  hooks.resolveExactSpecialBusinessCustomer = (frozen, data, id) => {
    const result = frozen(data, id);
    const source = data.rareCustomerProfiles.find(customer => customer.id === id);
    return result && source && Object.hasOwn(source, 'beverageNegativeTags')
      ? { ...result, beverageNegativeTags: structuredClone(source.beverageNegativeTags) } : result;
  };
  hooks.buildSyntheticCustomer = (frozen, order, data, options) => {
    const result = frozen(order, data, options);
    const role = String(order.specialBusinessRole ?? '').trim();
    const source = role && role !== 'wacky-target-order' && order.guestId != null
      ? data.rareCustomers.find(customer => customer.id === order.guestId) : null;
    return source && Object.hasOwn(source, 'beverageNegativeTags')
      ? { ...result, beverageNegativeTags: structuredClone(source.beverageNegativeTags) } : result;
  };
  hooks.sortRareOrderPlans = (frozen, plans, profile, sortContext = {}) => sortNativePlans(plans,
    { legacySort: frozen, profile, sortContext, missionTest: engine.isMissionRecipeExecutionPlan });
  hooks.buildSpecialBusinessSortContext = (frozen, base, special, role, ...rest) => {
    const result = frozen(base, special, role, ...rest);
    const rule = registry.buildSpecialBusinessOrderRule(special, role);
    if (rule.koishiShieldRule) result.specialKoishiShieldRule = true;
    if (rule.preferKoishiDamage) result.specialKoishiLevelToDamage = special?.wackyKoishiLevelToDamage;
    return result;
  };
  hooks.isSpecialBusinessFoodNegativeSafeCandidate = (frozen, food, rule, required) => {
    if (rule.preferYuyukoPositiveSpell || rule.yuyukoProgressEvaluationMode === 'retake-tag-order') {
      return !food.matchedNegativeTags.some(tag => tag !== required && !food.matchedPositiveTags.includes(tag));
    }
    if (rule.yuyukoProgressEvaluationMode === 'story-level-sum' || !rule.requiresHighEvaluation) return true;
    return !food.matchedNegativeTags.some(tag => tag !== required && !food.matchedPositiveTags.includes(tag));
  };
  hooks.isSpecialBusinessSafeExecutionPlan = (frozen, plan, rule) => {
    if (!plan.food || !plan.beverage || plan.bucket === 'blocked' || rule.blockingReason) return false;
    // 不变的原订单/目标/材料约束仍交由冻结入口验证，移除的仅是旧评价分支。
    const simple = { ...rule, requiresHighEvaluation: false, preferYuyukoPositiveSpell: false, yuyukoProgressEvaluationMode: 'none' };
    if (!frozen(plan, simple)) return false;
    if (rule.koishiShieldRule) {
      const foods = new Set(list(plan.food.activeTags)); const drinks = new Set(list(plan.beverage.activeTags));
      const good = list(rule.koishiFoodPreferenceTags), bad = list(rule.koishiFoodHateTags);
      if (good.filter(tag => foods.has(tag)).length - bad.filter(tag => foods.has(tag)).length < good.length - 1
        || !list(rule.koishiBeveragePreferenceTags).every(tag => drinks.has(tag))) return false;
    }
    if (rule.preferKoishiDamage && !koishiMetrics(plan, { levelToDamage: rule.koishiLevelToDamage }).known) return false;
    if (rule.koishiShieldRule || rule.preferKoishiDamage) return true;
    const evaluation = nativeEvaluation(plan);
    if (rule.yuyukoProgressEvaluationMode === 'story-level-sum') {
      return evaluation.basics === 2 && plan.food.recipe.level + plan.beverage.beverage.level >= 5;
    }
    if (rule.yuyukoProgressEvaluationMode === 'retake-tag-order') return evaluation.basics === 2 && evaluation.negative === 0 && evaluation.evaluation >= 3;
    if (rule.preferYuyukoPositiveSpell) return evaluation.basics === 2 && evaluation.negative === 0 && evaluation.evaluation >= 4;
    return !rule.requiresHighEvaluation || evaluation.negative === 0 && evaluation.positive >= rule.highEvaluationMinPreferenceMatches && evaluation.evaluation >= 4;
  };
  hooks.filterSpecialBusinessExecutionPlans = (frozen, plans, rule) => {
    // 仅新增的盾规则需要补足冻结入口的早退条件，其余调用仍经原函数及上面的安全判定。
    if (!rule.koishiShieldRule && !rule.preferKoishiDamage) return frozen(plans, rule);
    return frozen(plans, { ...rule, requiresHighEvaluation: true });
  };
  for (const [name, food] of [['getFoodCandidatePinRank', true], ['getBeverageCandidatePinRank', false]]) {
    hooks[name] = (frozen, candidate, context) => !context.specialPreferDamageLevel ? frozen(candidate, context)
      : Math.max(frozen(candidate, { ...context, specialPreferDamageLevel: false }), damageRank(candidate, context, food));
  }
  hooks.sortSpecialBusinessExecutionPlans = (frozen, plans, rule, special, order, budget) => {
    if (!rule.preferKoishiDamage) return frozen(plans, rule, special, order, budget);
    const max = special?.maxValue, target = special?.targetValue, current = special?.currentValue ?? 0;
    const remainingScore = max > 0 ? Math.max(0, max - (target ?? current)) : target > 0 ? Math.max(0, target - current) : null;
    const planning = { levelToDamage: special?.wackyKoishiLevelToDamage,
      remainingBudget: budget?.remainingBudget ?? order.fund ?? null, remainingScore, remainingOrderCount: order.remainingOrderCount };
    const rank = new Map(plans.map(plan => [plan, koishiMetrics(plan, planning).rank]));
    return [...plans].sort((a, b) => (rank.get(a) === rank.get(b) ? 0 : rank.get(a) < rank.get(b) ? 1 : -1) || a.estimatedPrice - b.estimatedPrice);
  };
  hooks.withSpecialBusinessPlanReasons = (frozen, plans, rule) => {
    if (!rule.preferKoishiDamage) return frozen(plans, rule);
    return plans.map(plan => {
      if (!plan.food || !plan.beverage || plan.bucket === 'blocked') return plan;
      const metrics = koishiMetrics(plan, { levelToDamage: rule.koishiLevelToDamage });
      const budget = plan.budget;
      const text = !budget ? '预算未读取' : budget.remainingBudget == null ? `预算未知，预计花费 ${budget.estimatedPrice}`
        : budget.overBudget > 0 ? `预计花费 ${budget.estimatedPrice}，超预算 ${budget.overBudget} / 剩余 ${budget.remainingBudget}`
          : `预计花费 ${budget.estimatedPrice} / 剩余预算 ${budget.remainingBudget}`;
      const level = plan.food.recipe.level + plan.beverage.beverage.level;
      const reason = metrics.known ? `古明地恋破防：保持原订单，按当前等级映射投食 ${metrics.feed} 分，等级合计 ${level}，评价参考 ${level >= 8 ? 4 : level >= 5 ? 3 : 2}，${text}`
        : '古明地恋破防：当前等级计分映射未完整读取，等待规则刷新。';
      return { ...plan, reasons: [reason, ...plan.reasons.filter(value => value !== reason)] };
    });
  };
  return hooks;
}
