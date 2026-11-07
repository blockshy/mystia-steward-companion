import { nativeEvaluation, storyScore, koishiMetrics } from '../recommendation-pair-search/native-ranking-reference.mjs';

// 独立离线 expected：只替换已由原生证据修正的评价/策略入口，候选生成、材料搜索、协议目标
// 以及其余挑战继续使用冻结 TypeScript。此文件不读取 C# actual，也不改写冻结源码文件。
const base = 'companion/domain/special-business/';
export const specialReferenceFunctions = {
  [`${base}rules/wacky.ts`]: ['buildWackyCookingCompetitionOrderRule'],
  [`${base}yuyuko-positive-spell.ts`]: ['evaluateYuyukoTagOrderPair', 'getYuyukoPositiveSpellNegativeTags'],
  [`${base}yuyuko-challenge.ts`]: ['evaluateYuyukoNormalOrderPair', 'evaluateYuyukoRareOrderPair', 'scoreYuyukoPair', 'estimateYuyukoStoryLevelEvaluationScore', 'formatYuyukoEvaluationScore', 'buildYuyukoReasonCore', 'buildYuyukoProgressBlockDetails'],
  [`${base}normal-targets/yuyuko.ts`]: ['isYuyukoNormalProgressPair', 'isYuyukoRefreshEvaluationPair', 'scoreYuyukoExactNormalPair', 'formatYuyukoEvaluationScore'],
  [`${base}normal-targets/wacky.ts`]: ['selectWackyNormalTarget'],
};
const arr = x => Array.isArray(x) ? x : [];
const num = x => typeof x === 'number' && Number.isFinite(x) ? x : 0;
const unique = xs => [...new Set(arr(xs).map(x => String(x).trim()).filter(Boolean))];
const without = (xs, tag) => unique(xs).filter(x => x !== String(tag ?? '').trim());
const stock = (x, cap = 99) => x === -1 ? cap : Math.min(num(x), cap);
const level = (f, b) => Math.max(0, num(f?.recipe?.level)) + Math.max(0, num(b?.beverage?.level));
const cost = (f, b) => Math.max(0, num(f?.recipe?.price)) + Math.max(0, num(b?.beverage?.price));
const count = (x, key) => arr(x?.[key]).length;
const nullableInt = x => typeof x === 'number' && Number.isFinite(x) ? Math.max(0, Math.trunc(x)) : null;
const label = score => score === 5 ? '未判定（Null）' : score >= 4 ? '完美（ExGood）' : score >= 3 ? '满意（Good）' : score >= 2 ? '普通（Normal）' : '未形成可推进评价';
const empty = (message = '') => ({ target: null, message });

function negatives(c, d, food) {
  if (!c) return [];
  const customer = d?.customer ?? {};
  const liked = new Set(arr(customer[food ? 'positiveTags' : 'beverageTags'] ?? c[food ? 'matchedPositiveTags' : 'matchedTags']));
  const hated = new Set(arr(customer[food ? 'negativeTags' : 'beverageNegativeTags'] ?? c.matchedNegativeTags));
  return [...new Set(arr(c.activeTags ?? c.matchedNegativeTags))].filter(tag => tag !== (d?.[food ? 'requiredFoodTag' : 'requiredBeverageTag'] ?? '') && !liked.has(tag) && hated.has(tag));
}

/** 原生点单基础、标签扣分与最终档位；保留既有解释字段的顺序。 */
export function evaluateYuyukoTag(food, beverage, demand) {
  const e = nativeEvaluation({ food, beverage, demand });
  return { baseDemandScore: e.basics, extraPreferenceScore: e.positive, evaluationScore: e.evaluation,
    foodExtraPreferenceTags: without(food?.matchedPositiveTags, demand?.requiredFoodTag),
    beverageExtraPreferenceTags: without(beverage?.matchedTags, demand?.requiredBeverageTag),
    negativeTags: [...negatives(food, demand, true), ...negatives(beverage, demand, false)] };
}

export function evaluateYuyukoNormal(challenge, food, beverage, prefs) {
  const result = { mode: 'unsupported', evaluationScore: 0, levelSum: level(food, beverage), effectiveModifierTags: [], positiveModifierTags: [], negativeModifierTags: [] };
  if (challenge === 'Story_Yuyuko') return { ...result, mode: 'story-level-sum', evaluationScore: food && beverage ? storyScore(result.levelSum) : 0 };
  if (challenge !== 'Challenge_Yuyuko') return result;
  result.mode = prefs ? 'retake-food-modifiers' : 'unsupported';
  if (!food || !beverage || !prefs) return result;
  const basis = new Set(arr(food.recipe?.positiveTags));
  result.effectiveModifierTags = unique([food.recipe?.cooker ?? '', ...arr(food.activeTags)]).filter(tag => !basis.has(tag));
  result.positiveModifierTags = result.effectiveModifierTags.filter(tag => arr(prefs.positiveTags).includes(tag));
  result.negativeModifierTags = result.effectiveModifierTags.filter(tag => arr(prefs.negativeTags).includes(tag));
  // NormalOrder：两 ID 匹配已由精确目录保证，非 null Modifier 的任一新增喜好只升为 Good。
  result.evaluationScore = result.positiveModifierTags.length ? 3 : 2;
  return result;
}

export function evaluateYuyukoRare(mode, food, beverage, demand) {
  const e = evaluateYuyukoTag(food, beverage, demand);
  const result = { ...e, mode, levelSum: level(food, beverage), canProgress: false };
  if (mode === 'story-level-sum') {
    Object.assign(result, { evaluationScore: food && beverage ? storyScore(result.levelSum) : 0,
      extraPreferenceScore: 0, foodExtraPreferenceTags: [], beverageExtraPreferenceTags: [], negativeTags: [] });
    result.canProgress = result.baseDemandScore === 2 && result.evaluationScore >= 3 && result.evaluationScore <= 4;
  } else if (mode === 'retake-tag-order') {
    result.canProgress = Boolean(food && beverage) && result.baseDemandScore === 2 && result.negativeTags.length === 0 && result.evaluationScore >= 3;
  } else Object.assign(result, { evaluationScore: 0, extraPreferenceScore: 0, foodExtraPreferenceTags: [], beverageExtraPreferenceTags: [], negativeTags: [] });
  return result;
}

function normalRank(challenge, prefs, f, b) {
  const e = evaluateYuyukoNormal(challenge, f, b, prefs);
  return (e.evaluationScore === 5 ? 0 : e.evaluationScore) * 1e7
    + (e.mode === 'story-level-sum' ? e.levelSum * 1e6 : e.positiveModifierTags.length * 1e5 - e.negativeModifierTags.length * 1e6)
    + Math.min(cost(f, b), 999) * 10 + stock(b.ownedQuantity) - Math.ceil(num(f.resourcePressure) * 100) - count(f, 'extraIngredients');
}

function validTable(table) {
  const first = Object.keys(table ?? {})[0];
  if (first == null) return false;
  return koishiMetrics({ food: { recipe: { level: Number(first) } }, beverage: { beverage: { level: Number(first) } }, estimatedPrice: 0 }, { levelToDamage: table }).known;
}
const ruleUnavailable = '古明地恋本体的当前护盾、线索或等级计分映射尚未完整读取，等待本轮规则刷新。';

export function installSpecialReference(hooks, loaded) {
  const set = (file, name, impl) => { hooks[`${base}${file}#${name}`] = impl; };
  set('yuyuko-positive-spell.ts', 'evaluateYuyukoTagOrderPair', (_old, ...args) => evaluateYuyukoTag(...args));
  set('yuyuko-positive-spell.ts', 'getYuyukoPositiveSpellNegativeTags', (_old, f, required) => without(f?.matchedNegativeTags, required).filter(tag => !arr(f?.matchedPositiveTags).includes(tag)));
  set('yuyuko-challenge.ts', 'evaluateYuyukoNormalOrderPair', (_old, ...args) => evaluateYuyukoNormal(...args));
  set('yuyuko-challenge.ts', 'evaluateYuyukoRareOrderPair', (_old, ...args) => evaluateYuyukoRare(...args));
  set('yuyuko-challenge.ts', 'estimateYuyukoStoryLevelEvaluationScore', (_old, value) => storyScore(value));
  for (const file of ['yuyuko-challenge.ts', 'normal-targets/yuyuko.ts']) set(file, 'formatYuyukoEvaluationScore', (_old, score) => label(score));
  set('yuyuko-challenge.ts', 'scoreYuyukoPair', (_old, mode, f, b, demand) => {
    const e = evaluateYuyukoRare(mode, f, b, demand);
    return Number(e.canProgress) * 1e9 + Number(e.evaluationScore === 4) * 1e8 + (e.evaluationScore <= 4 ? e.evaluationScore : 0) * 1e7
      + (mode === 'story-level-sum' ? e.levelSum : e.extraPreferenceScore) * 1e6 + e.baseDemandScore * 1e5
      + Math.min(cost(f, b), 999) * 10 + stock(b.ownedQuantity) - e.negativeTags.length * 1e8 - Math.ceil(num(f.resourcePressure) * 100) - count(f, 'extraIngredients');
  });
  set('yuyuko-challenge.ts', 'buildYuyukoReasonCore', (_old, plan, mode, prefix) => {
    const e = evaluateYuyukoRare(mode, plan.food, plan.beverage, plan.demand);
    const text = e.evaluationScore >= 3 ? label(e.evaluationScore) : '未达稳定推进评价';
    if (mode === 'story-level-sum') return `${prefix}剧情版：预计 ${text}，推进阈值等级合计 >= 5，料理 Lv.${plan.food?.recipe?.level ?? 0}，酒水 Lv.${plan.beverage?.beverage?.level ?? 0}，等级合计 ${e.levelSum}`;
    const tags = [...e.foodExtraPreferenceTags, ...e.beverageExtraPreferenceTags];
    return `${prefix}重修版：预计 ${text}，点单基础 ${e.baseDemandScore}，额外喜好 ${e.extraPreferenceScore}${tags.length ? `（${tags.join('、')}）` : ''}，${e.negativeTags.length ? `当前稀客厌恶 ${e.negativeTags.join('、')}` : '无当前稀客厌恶 Tag'}`;
  });
  set('yuyuko-challenge.ts', 'buildYuyukoProgressBlockDetails', (_old, plan, mode) => {
    const e = evaluateYuyukoRare(mode, plan.food, plan.beverage, plan.demand), parts = [];
    if (!plan.food) parts.push('缺少料理候选');
    else {
      if (!plan.food.meetsRequiredFood) parts.push(`料理未满足点单 ${plan.demand.requiredFoodTag || '未知'}`);
      if (e.negativeTags.length) parts.push(`包含当前稀客厌恶 Tag ${e.negativeTags.join('、')}`);
    }
    if (!plan.beverage) parts.push('缺少酒水候选');
    else if (!plan.beverage.meetsRequiredBeverage) parts.push(`酒水未满足点单 ${plan.demand.requiredBeverageTag || '未知'}`);
    if (plan.food && plan.beverage && (e.evaluationScore < 3 || e.evaluationScore > 4)) {
      const evidence = mode === 'story-level-sum' ? `等级合计 ${e.levelSum}` : `点单基础 ${e.baseDemandScore}，额外喜好 ${e.extraPreferenceScore}`;
      parts.push(`预计${label(e.evaluationScore)}，未达满意（Good）/完美（ExGood）（${evidence}）`);
    }
    parts.push(...arr(plan.conditionResults).filter(x => x.status === 'fail' && x.severity === 'hard').map(x => x.detail));
    if (!parts.length && plan.bucket === 'blocked') parts.push('组合被推荐引擎标记为不可执行');
    return unique(parts);
  });
  for (const [name, progress] of [['isYuyukoNormalProgressPair', true], ['isYuyukoRefreshEvaluationPair', false]]) set('normal-targets/yuyuko.ts', name, (_old, c, p, f, b) => {
    const e = evaluateYuyukoNormal(c, f, b, p);
    return e.mode !== 'unsupported' && e.negativeModifierTags.length === 0 && (progress ? e.evaluationScore >= 3 && e.evaluationScore <= 4 : e.evaluationScore === 2);
  });
  set('normal-targets/yuyuko.ts', 'scoreYuyukoExactNormalPair', (_old, ...args) => normalRank(...args));
  set('rules/wacky.ts', 'buildWackyCookingCompetitionOrderRule', (old, s, role) => {
    if (!s?.active || s.challengeType !== loaded.rulesShared.WACKY_CHALLENGE_TYPE || String(role ?? '').trim() !== loaded.rulesShared.KOISHI_BOSS_ROLE || !loaded.rulesShared.isPhaseThreeContext(s.phase)) return old(s, role);
    const result = old({ ...s, active: false }, role);
    if (s.wackyKoishiShieldBroken == null || !s.wackyKoishiRulesAvailable || !validTable(s.wackyKoishiLevelToDamage)) return { ...result, blockingReason: ruleUnavailable };
    const broken = s.wackyKoishiShieldBroken === true;
    return { ...result, requiresBaseOrderMatch: broken, requiresHighEvaluation: false, koishiShieldRule: !broken,
      koishiLevelToDamage: structuredClone(s.wackyKoishiLevelToDamage), koishiFoodPreferenceTags: structuredClone(s.wackyKoishiFoodPreferenceTags ?? null),
      koishiFoodHateTags: structuredClone(s.wackyKoishiFoodHateTags ?? null), koishiBeveragePreferenceTags: structuredClone(s.wackyKoishiBeveragePreferenceTags ?? null),
      preferHighFoodLevel: true, preferHighBeverageLevel: true, preferKoishiDamage: broken,
      reason: broken ? '怪诞料理三阶段古明地恋本体已破防，需要先满足原订单料理和酒水要求，再按破防期预计伤害优先选择。'
        : '古明地恋本体护盾需要料理喜好减厌恶至少达到揭示喜好数减一，并满足全部揭示酒水 Tag。' };
  });
  set('normal-targets/wacky.ts', 'selectWackyNormalTarget', (_old, ...args) => selectWacky(loaded, ...args));
}

// 普客特殊选择重新表达已确认的三阶段规则。基础候选/最多48×32的原有限范围和目标序列化由冻结入口保留。
function selectWacky(loaded, order, s, runtime, preferences, data, rejected) {
  const { normalShared: h, rulesShared: r, engine } = loaded;
  const context = h.buildNormalTargetRuntimeContext(runtime, preferences, data); if (!context) return empty();
  const tags = unique(s.foodTargetTags); const first = xs => arr(xs).find(x => String(x).trim()) ?? '';
  const phase2 = r.isPhaseTwoContext(s.phase), phase3 = r.isPhaseThreeContext(s.phase);
  const body = phase3 && String(order.specialBusinessRole ?? '').trim() === r.KOISHI_BOSS_ROLE;
  const foods = demand => engine.buildRareFoodCandidates(data, demand, context);
  const drinks = demand => engine.buildRareBeverageCandidates(data, demand, context);
  const target = (pair, reason, options) => ({ target: h.buildExecutionTarget(order, pair.food, pair.beverage, reason, options), message: '' });
  const preferenceDrink = b => count(b, 'matchedTags') * 300 + num(b.beverage.level) * 20 + num(b.beverage.price) + stock(b.ownedQuantity, 20);
  const matchesTarget = f => tags.some(tag => arr(f.activeTags).includes(tag));
  const candidateAllowed = f => {
    if (tags.length && !matchesTarget(f)) return false;
    const key = tags.length ? `${[...tags].sort((a, b) => a.localeCompare(b, 'zh-Hans-CN')).join('&')}|food:${f.recipe.id}|recipe:${f.recipe.recipeId >= 0 ? f.recipe.recipeId : f.recipe.id}|extra:${arr(f.extraIngredients).map(x => x.id).filter(x => Number.isFinite(x) && x >= 0).map(Math.trunc).sort((a, b) => a - b).join(',')}` : '';
    return !key || !arr(rejected).includes(key);
  };
  if (body) {
    if (s.wackyKoishiShieldBroken == null || !s.wackyKoishiRulesAvailable || !validTable(s.wackyKoishiLevelToDamage)) return empty(ruleUnavailable);
    if (s.wackyKoishiShieldBroken !== true) {
      const likes = unique(s.wackyKoishiFoodPreferenceTags), hates = unique(s.wackyKoishiFoodHateTags), bev = unique(s.wackyKoishiBeveragePreferenceTags);
      if (!likes.length || !bev.length) return empty(`怪诞料理三阶段古明地恋本体需要先读取场上揭示的正面料理 Tag 和酒水 Tag，暂不自动提交，避免继续触发差评。\n已读取：正面料理 ${likes.length ? likes.join('、') : '无'}；厌恶料理 ${hates.length ? hates.join('、') : '无'}；酒水 ${bev.length ? bev.join('、') : '无'}。`);
      const customer = { ...h.buildSyntheticCustomer(order, data, { preferRareCustomer: false, fallbackFoodTags: [] }), name: order.guestName || '怪诞料理大赛 · 古明地恋本体', positiveTags: likes, negativeTags: hates, beverageTags: bev };
      // 护盾本体使用当前揭示线索，不能将标准稀客目录的酒水厌恶混入本场独立规则。
      delete customer.beverageNegativeTags;
      const demand = h.buildSyntheticDemand(customer, first(likes), first(bev));
      const scoreFood = f => count(f, 'matchedPositiveTags') * 4000 - count(f, 'matchedNegativeTags') * 20000 + num(f.recipe.level) * 120 + num(f.recipe.price) + count(f, 'extraIngredients') * 40 - num(f.resourcePressure);
      const scoreBeverage = b => count(b, 'matchedTags') * 3500 + num(b.beverage.level) * 100 + num(b.beverage.price) + stock(b.ownedQuantity, 20);
      const pair = h.selectBestPair({ foodCandidates: foods(demand).filter(f => h.hasNoHardFailuresExcept(f, 'food.required-tag') && count(f, 'matchedPositiveTags') - count(f, 'matchedNegativeTags') >= likes.length - 1),
        beverageCandidates: drinks(demand).filter(b => h.hasNoHardFailuresExcept(b, 'beverage.required-tag') && bev.every(tag => arr(b.activeTags).includes(tag))),
        scoreFood, scoreBeverage, scorePair: (f, b) => count(f, 'matchedPositiveTags') * 6000 + count(b, 'matchedTags') * 5000 + scoreFood(f) + scoreBeverage(b) });
      if (!pair) return empty('古明地恋本体当前没有满足料理净喜好及全部酒水线索的合法破盾组合。');
      return target(pair, `古明地恋本体：料理净喜好达到揭示阈值，酒水完整覆盖 ${bev.join('、')}。`);
    }
    return brokenTarget();
  }
  if (tags.length && typeof s.targetTagTimeProgress === 'number' && s.targetTagTimeProgress < r.WACKY_TARGET_TAG_COOKING_MIN_PROGRESS)
    return empty(`怪诞料理 Tag 倒计时剩余约 ${Math.max(0, Math.round(s.targetTagTimeProgress * 100))}%，等待刷新后再开锅，避免出锅时目标 Tag 已变化。`);
  if (phase2) return empty('怪诞第二阶段普客要求最高评价；普通精确订单基础最高为满意，当前未采集足以确认升档的后置效果，暂停自动提交。');
  if (phase3) return exactTarget();
  const customer = h.buildSyntheticCustomer(order, data, { preferRareCustomer: false, fallbackFoodTags: [] });
  const demand = h.buildSyntheticDemand(customer, first(customer.positiveTags) || first(tags), first(customer.beverageTags), { enforcement: tags.length ? 'require' : 'none', match: 'any', tags });
  const scoreFood = f => (matchesTarget(f) ? 10000 : 0) + count(f, 'matchedPositiveTags') * 600 - count(f, 'matchedNegativeTags') * 5000 + num(f.recipe.level) * 40 + num(f.recipe.price) - num(f.resourcePressure);
  const phaseOneScore = (f, b) => Math.min(3, unique(f.matchedPositiveTags).filter(tag => tag !== '流行喜爱').length + unique(b.matchedTags).length);
  const pair = h.selectBestPair({ foodCandidates: foods(demand).filter(h.hasNoHardFailures).filter(f => !tags.length || candidateAllowed(f)), beverageCandidates: drinks(demand).filter(h.hasNoHardFailures),
    scoreFood, scoreBeverage: preferenceDrink, scorePair: (f, b) => phaseOneScore(f, b) * 1e6 + (matchesTarget(f) ? 20000 : 0) + scoreFood(f) + preferenceDrink(b) });
  if (!pair) return empty(tags.length ? `当前怪诞料理目标 Tag 为 ${tags.join('、')}，没有可制作且未被实机判定失败的普客替代料理。` : '当前没有可用于怪诞料理大赛高评价的普客替代料理/酒水组合。');
  if (phaseOneScore(pair.food, pair.beverage) < 3) return empty('怪诞料理大赛第一阶段需要至少 3 个有效喜好 Tag 命中（料理不计流行喜爱），当前普客没有稳定推进组合。');
  const matched = count(pair.food, 'matchedPositiveTags') + count(pair.beverage, 'matchedTags');
  return target(pair, tags.length ? `怪诞目标 Tag：${tags.join('、')}，高评价命中 ${matched} 个喜好 Tag` : `怪诞高评价命中 ${matched} 个喜好 Tag`, { specialTargetFoodTags: tags });

  function exactTarget() {
    const recipe = h.findOrderRecipe(order, data); if (!recipe) return empty(`怪诞料理大赛无法找到原订单料理 ${order.foodName || `#${order.foodId}`} 的配方数据。`);
    const beverage = data.beverages.find(b => b.id === order.beverageId); if (!beverage) return empty(`怪诞料理大赛无法找到原订单酒水 ${order.beverageName || `#${order.beverageId}`} 的数据。`);
    const customer = h.buildSyntheticCustomer(order, data, { preferRareCustomer: true, fallbackFoodTags: recipe.positiveTags });
    const demand = h.buildSyntheticDemand(customer, first(customer.positiveTags) || first(recipe.positiveTags) || first(tags), first(customer.beverageTags) || first(beverage.tags), { enforcement: tags.length ? 'require' : 'none', match: 'any', tags });
    const evalFood = f => arr(f.activeTags).some(tag => !arr(recipe.positiveTags).includes(tag) && arr(customer.positiveTags).includes(tag)) ? 3 : 2;
    const foodRank = (f, includeTarget) => (includeTarget && matchesTarget(f) ? 10000 : 0) + evalFood(f) * 1000 + num(f.recipe.level) * 40 + num(f.recipe.price) - num(f.resourcePressure);
    const pair = h.selectBestPair({ foodCandidates: foods(demand).filter(f => h.hasNoHardFailuresExcept(f, 'food.required-tag') && f.recipe.id === recipe.id && !count(f, 'matchedNegativeTags') && candidateAllowed(f)), beverageCandidates: drinks(demand).filter(b => h.hasNoHardFailuresExcept(b, 'beverage.required-tag') && b.beverage.id === beverage.id),
      scoreFood: f => foodRank(f, true), scoreBeverage: preferenceDrink, scorePair: (f, b) => evalFood(f) * 2000 + foodRank(f, false) + preferenceDrink(b) });
    if (!pair) return empty(`怪诞料理大赛需要按原订单制作 ${recipe.name} / ${beverage.name}${tags.length ? `并满足当前怪诞 Tag ${tags.join('、')}` : ''}，当前没有安全的高评价加料方案。`);
    if (!tags.length) return empty('怪诞第三阶段随从目标 Tag 尚未完整读取，暂停自动提交。');
    return target(pair, `怪诞第三阶段随从：保持原订单，基础评价至少普通，满足目标 Tag ${tags.join('、')} 后由挑战回调改判最高评价。`, { specialTargetFoodTags: tags });
  }
  function brokenTarget() {
    const recipe = h.findOrderRecipe(order, data); if (!recipe) return empty(`怪诞料理三阶段古明地恋本体已破防，但无法找到原订单料理 ${order.foodName || `#${order.foodId}`} 的配方数据。`);
    const beverage = data.beverages.find(b => b.id === order.beverageId); if (!beverage) return empty(`怪诞料理三阶段古明地恋本体已破防，但无法找到原订单酒水 ${order.beverageName || `#${order.beverageId}`} 的数据。`);
    const customer = h.buildSyntheticCustomer(order, data, { preferRareCustomer: true, fallbackFoodTags: recipe.positiveTags });
    const demand = h.buildSyntheticDemand(customer, first(customer.positiveTags) || first(recipe.positiveTags), first(customer.beverageTags) || first(beverage.tags));
    const budget = nullableInt(order.fund), countRemaining = nullableInt(order.remainingOrderCount);
    const max = nullableInt(s.maxValue), achieved = nullableInt(s.targetValue) ?? nullableInt(s.currentValue) ?? 0;
    const remaining = max > 0 ? Math.max(0, max - achieved) : nullableInt(s.targetValue) > 0 ? Math.max(0, nullableInt(s.targetValue) - (nullableInt(s.currentValue) ?? 0)) : null;
    const planning = { levelToDamage: s.wackyKoishiLevelToDamage, remainingBudget: budget, remainingOrderCount: countRemaining, remainingScore: remaining };
    const metric = (f, b) => koishiMetrics({ food: f, beverage: b, estimatedPrice: cost(f, b) }, planning);
    const pair = h.selectBestPair({ foodCandidates: foods(demand).filter(f => h.hasNoHardFailuresExcept(f, 'food.required-tag') && f.recipe.id === recipe.id), beverageCandidates: drinks(demand).filter(b => h.hasNoHardFailuresExcept(b, 'beverage.required-tag') && b.beverage.id === beverage.id),
      scoreFood: f => count(f, 'matchedPositiveTags') * 10000 + num(f.recipe.level) * 500 - num(f.resourcePressure), scoreBeverage: b => count(b, 'matchedTags') * 10000 + num(b.beverage.level) * 500 - num(b.beverage.price) + stock(b.ownedQuantity, 20), scorePair: (f, b) => metric(f, b).rank });
    if (!pair || !metric(pair.food, pair.beverage).known) return empty('古明地恋本体已破防，但当前映射未覆盖原订单等级或没有合法制作方案。');
    const feed = metric(pair.food, pair.beverage).feed, price = cost(pair.food, pair.beverage), levels = level(pair.food, pair.beverage), evaluation = levels >= 8 ? 4 : levels >= 5 ? 3 : 2;
    const scoreText = `等级合计 ${levels}，评价参考 ${evaluation}，当前等级映射投食 ${feed} 分${remaining == null ? '' : ` / 还需 ${remaining}`}`;
    const budgetText = budget == null ? `预算未知，预计花费 ${price}` : `预计花费 ${price} / 当前预算 ${budget}`;
    const minimum = remaining > 0 && countRemaining != null ? Math.max(1, Math.ceil(remaining / (countRemaining + 1))) : null;
    const attempts = minimum == null ? '' : `，剩余提交 ${countRemaining + 1} 次，本轮至少 ${minimum} 分`;
    const sustainable = !(budget != null && price > budget) && (feed >= remaining || price * remaining <= budget * feed && !(countRemaining > 0 && budget - price < 120));
    const risk = remaining != null && budget != null && feed > 0 && !sustainable ? '，该组合偏贵，仅在没有更省预算方案时使用' : '';
    return target(pair, `古明地恋破防：保持原订单 ${recipe.name} / ${beverage.name}，按预算内总分规划，料理 Lv.${pair.food.recipe.level} / 酒水 Lv.${pair.beverage.beverage.level}，${scoreText}，${budgetText}${attempts}${risk}`);
  }
}
