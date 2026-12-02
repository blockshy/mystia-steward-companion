import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';

// 真实订单入口回归。用不同的商品/配方编号、重复料和同型不同型号的锅，
// 验证执行投影、展示变体与缓存都使用相同的制作门禁和评价前提。
const ingredients = [
  { id: 1, name: '米', tags: ['饱腹'], level: 1, price: 1 },
  { id: 2, name: '蜜', tags: ['甜'], level: 1, price: 1 },
];
const recipe = { id: 11, recipeId: 101, name: '饭', ingredients: ['米', '米'], ingredientIds: [1, 1],
  positiveTags: ['饱腹'], negativeTags: ['甜'], level: 1, price: 20, cooker: '煮锅' };
const beverage = { id: 21, name: '酒', tags: ['水果'], price: 10, level: 1 };
const guest = { id: 31, name: '顾客', positiveTags: ['饱腹', '甜'], negativeTags: [], beverageTags: ['水果'] };
const slot = id => ({ cookerId: id, controllerIndex: id, controllerIdentity: '0x' + (900 + id).toString(16),
  displayName: '型号' + id, typeIds: [1], typeNames: ['煮锅'], couldOpen: true, challengeLocked: false,
  automationAvailable: true, automationAvailability: 'StrictIdle' });
const basis = {
  orders: [{ guestId: 31, guestName: '顾客', foodTag: '饱腹', beverageTag: '水果', deskCode: 1, fund: 100 }],
  normalOrders: [{ guestId: 31, guestName: '顾客', foodId: 11, beverageId: 21, deskCode: 2, fund: 100 }],
  includeNormalOrderDetails: true, includeNormalExecutionTargets: true,
  data: { ingredients, recipes: [recipe], beverages: [beverage], normalCustomers: [guest], rareCustomers: [guest],
    rareCustomerProfiles: [guest], tagPriorityRules: [], foodTagIdMap: { 5: '传说', 25: '文化底蕴', 80: '饱腹' },
    beverageTagIdMap: { 1: '中酒精' } },
  preferences: { filterMissingCookers: true }, runtime: { availableRecipeIds: [11], availableIngredientIds: [1, 2],
    availableBeverageIds: [21], ownedIngredientQty: { 1: 8, 2: 2 }, ownedBeverageQty: { 21: 3 },
    placedCookerTypeIds: [1], placedCookers: [slot(0), slot(5)], placedCookerSnapshotComplete: true,
    placedCookerControllerCount: 2, placedCookerEmptyControllerCount: 0, placedCookerLockedControllerCount: 0,
    placedCookerReadFailureCount: 0, popularityTagsAvailable: true, popularFoodTags: [], popularHateFoodTags: [],
    popularBeverageTags: [], popularHateBeverageTags: [], nightCookingRules: { status: 'ready', activeTimedBuffIds: [],
      lockedRecipeIds: [], menuRecipeIds: [101], sealedIngredientIds: [], sealedIngredientTagIds: [], extraCookTagIds: [],
      freeCook: false, ingredientCostMultiplier: 1, freeBeverage: false, beverageCostMultiplier: 1 } },
};
const cases = new Map();
function add(name, change) {
  const input = structuredClone(basis);
  change?.(input.runtime.nightCookingRules, input);
  cases.set(name, input);
}
add('初始');
add('文化', (r) => { r.activeTimedBuffIds = [24]; r.extraCookTagIds = [25]; });
add('酒', (r, x) => { r.activeTimedBuffIds = [62]; x.data.beverages[0].tags.push('中酒精'); });
add('封配方', r => { r.lockedRecipeIds = [101]; });
add('编号不同', r => { r.lockedRecipeIds = [11]; });
add('封材料', r => { r.sealedIngredientIds = [1]; });
add('封材料标签', r => { r.sealedIngredientTagIds = [80]; });
add('不在菜单', r => { r.activeTimedBuffIds = [162]; r.menuRecipeIds = [11]; });
add('成品传说', r => { r.activeTimedBuffIds = [152]; r.extraCookTagIds = [5]; });
add('免禁忌', r => { r.activeTimedBuffIds = [110]; });
add('倍耗不足', (r, x) => { r.ingredientCostMultiplier = 3; x.runtime.ownedIngredientQty[1] = 5; });
add('倍耗满足', (r, x) => { r.ingredientCostMultiplier = 3; x.runtime.ownedIngredientQty[1] = 6; });
add('免费菜单', (r, x) => { r.freeCook = true; x.runtime.availableIngredientIds = [2]; x.runtime.ownedIngredientQty[1] = 0; });
add('免费手选', (r, x) => { r.freeCook = true; r.menuRecipeIds = []; x.runtime.availableIngredientIds = [2]; x.runtime.ownedIngredientQty[1] = 0; });
add('仅核能', (_, x) => { x.runtime.placedCookers = [slot(20)]; });
add('禁核能技能', (r, x) => { r.activeTimedBuffIds = [141]; x.runtime.placedCookers = [slot(20)]; });
add('保底与忙闲', (r, x) => { r.activeTimedBuffIds = [24]; r.extraCookTagIds = [25];
  Object.assign(x.runtime.placedCookers[0], { automationAvailable: false, automationAvailability: 'Unavailable' }); });
add('夜雀独占', (_, x) => { x.data.recipes[0].positiveTags = ['饱腹', '甜', '昂贵'];
  x.data.rareCustomers[0].positiveTags = ['饱腹', '甜', '昂贵']; x.orders[0].foodTag = '肉'; });
add('未知', r => { r.status = 'unavailable'; });
add('已上酒', (_, x) => { x.normalOrders[0].hasServedBeverage = true; x.runtime.ownedBeverageQty[21] = 0; });
add('挑战原单', (r, x) => { r.activeTimedBuffIds = [24]; r.extraCookTagIds = [25];
  x.specialBusiness = { active: true, challengeTypeAvailable: true, challengeType: 'Story_Basic' }; });
add('无倍耗字段', r => { delete r.ingredientCostMultiplier; });
add('全局雀歌', (r, x) => { r.activeTimedBuffIds = [127]; x.runtime.placedCookers = [slot(0)]; });
add('单台夜雀', (_, x) => { x.runtime.placedCookers = [slot(5)]; x.data.rareCustomers[0].positiveTags = []; });
add('厨具技能禁用', (r, x) => { r.activeTimedBuffIds = [141]; x.runtime.placedCookers = [slot(5)];
  x.data.rareCustomers[0].positiveTags = []; });
add('魔神复诵', (r, x) => { r.activeTimedBuffIds = [173]; x.runtime.placedCookers = [slot(5000)]; });
// 只有阶段原生独立评分已经取代通用评价时才放行夜雀独锅，仍要检验原点单和等级门槛。
for (const [label, challenge, role] of [
  ['幽幽子剧情', 'Story_Yuyuko', 'yuyuko-boss-order'],
  ['幽幽子重修', 'Challenge_Yuyuko', 'yuyuko-boss-order'],
  ['恋恋破盾', 'Story_WackyCookingCompetition', 'wacky-koishi-boss'],
]) {
  for (const disabled of [false, true]) add(label + Number(disabled), (r, x) => {
    r.activeTimedBuffIds = disabled ? [141] : [];
    x.specialBusiness = { active: true, challengeTypeAvailable: true, challengeType: challenge, phase: 'Phase3',
      wackyKoishiRulesAvailable: true, wackyKoishiShieldBroken: true, wackyKoishiLevelToDamage: { 3: 2 },
      maxValue: 20, currentValue: 2 };
    Object.assign(x.orders[0], { specialBusinessRole: role, remainingOrderCount: 4 });
    x.data.recipes[0].positiveTags.push('甜'); x.data.recipes[0].level = x.data.beverages[0].level = 3;
    x.runtime.placedCookers = [slot(5)];
  });
}
for (const tag of [1, 2]) add('上酒回读' + tag, (r, x) => {
  r.activeTimedBuffIds = [62]; Object.assign(x.orders[0], { hasServedBeverage: true, servedBeverageId: 21, servedBeverageTagIds: [tag] });
  x.data.beverageTagIdMap[2] = '水果'; x.runtime.availableBeverageIds = [22]; x.runtime.ownedBeverageQty = { 22: 1 };
  x.data.beverages.push({ id: 22, name: '架上的酒', tags: ['水果', '中酒精'], level: 2, price: 12 });
});
add('送酒途中', (_, x) => { x.orders[0].hasServedBeverage = true; });
for (const model of [5, null, -1]) add('上菜回读' + model, (r, x) => {
  x.runtime.placedCookers = []; x.runtime.availableIngredientIds = []; x.runtime.ownedIngredientQty = {};
  r.lockedRecipeIds = [101]; x.orders[0].foodTag = '鲜'; x.data.foodTagIdMap[81] = '甜'; x.data.foodTagIdMap[82] = '昂贵';
  x.data.rareCustomers[0].positiveTags = ['饱腹', '甜', '昂贵'];
  Object.assign(x.orders[0], { hasServedFood: true, servedFoodId: 11, servedFoodTagIds: [-30, 80, 81, 82], servedFoodCookerId: model });
});
add('缺成品标签', (_, x) => { Object.assign(x.orders[0], { hasServedFood: true, servedFoodId: 11 }); });
add('等级不足', (_, x) => {
  x.specialBusiness = { active: true, challengeTypeAvailable: true, challengeType: 'Story_Yuyuko', phase: 'Phase3' };
  x.orders[0].specialBusinessRole = 'yuyuko-boss-order'; x.runtime.placedCookers = [slot(5)];
});
for (const stock of [0, 1]) add('暗黑成品' + stock, (r, x) => {
  x.preferences.missionRecipePriorityEnabled = true; r.activeTimedBuffIds = [24, 62]; r.extraCookTagIds = [25];
  x.runtime.storedDarkCuisineCount = stock; x.data.beverages[0].tags.push('中酒精');
  x.data.specialProducts = [{ id: -1, productKind: 'dark-cuisine', name: '黑暗料理', level: 1, price: 5,
    positiveTags: ['黑暗物质'] }];
  Object.assign(x.orders[0], { traceId: 'R1', runtimeGuestId: 3031, missionRecipePriority: {
    traceId: 'R1', deskCode: 1, guestId: 31, runtimeGuestId: 3031, foodId: -1, recipeId: null,
    productKind: 'dark-cuisine', missionGeneration: 1, businessGeneration: 1 } });
  if (stock) { x.runtime.placedCookers = []; x.runtime.availableIngredientIds = []; x.runtime.ownedIngredientQty = {}; }
});
// 同一口味和价格构造超过24种菜，料理台的配方位于旧执行窗口以外。时间增益只有在
// 实际桌面、配方标签和可达评价的锅集合同时成立时才进入排序，旧偏好、原单与禁制仍须生效。
for (const variant of ['未加速', '妖梦', '叠加', '停用', '零权', '反向', '不匹配标签', '条件未知', '全场计次', '封台菜', '全类同速', '低评价']) {
  add('时间' + variant, (r, x) => {
    const board = { ...slot(4), typeIds: [5], typeNames: ['料理台'] };
    x.preferences.recipeVariantLimitPerBase = 1;
    x.runtime.placedCookers = [slot(0), board]; x.runtime.placedCookerTypeIds = [1, 5];
    x.data.recipes = Array.from({ length: 30 }, (_, i) => ({ ...recipe, id: 11 + i, recipeId: 101 + i,
      name: '等价料理' + i, cooker: i === 29 ? '料理台' : '煮锅', baseCookTime: 10 }));
    x.runtime.availableRecipeIds = x.data.recipes.map(item => item.id);
    r.cookTimingAvailable = true; r.quickCook = variant === '全场计次';
    const rule = { cookerTypeId: 5, tagId: variant === '不匹配标签' ? 25 : -100,
      multiplier: .001, conditional: variant === '条件未知' };
    r.cookTimeModifiers = variant === '未加速' ? [] : variant === '叠加' ? [rule, rule] :
      variant === '全类同速' ? [1, 2, 3, 4, 5].map(cookerTypeId => ({ ...rule, cookerTypeId })) : [rule];
    if (variant === '低评价') {
      x.data.recipes.at(-1).positiveTags = ['传说'];
      x.data.rareCustomers[0].negativeTags = ['传说'];
    }
    if (variant === '封台菜') r.lockedRecipeIds = [130];
    if (['停用', '零权', '反向'].includes(variant)) x.preferences.recommendationSortProfile = { preset: 'custom',
      objectives: [{ key: 'cookTime', enabled: variant !== '停用', weight: variant === '零权' ? 0 : 100,
        direction: variant === '反向' ? 'desc' : 'asc' }] };
  });
}
// 全部编号都不在历史型号范围。两种原生资产、同类快慢与续单偏好、关门和客桌门控要分别生效。
// 普客原订单无法换菜，能直接隔离“同一评价选择哪个型号”；稀客还要在可行菜酒间按同一偏好排序。
const nativeSlot = (id, behavior, time, bonus, extra = {}) => ({
  ...slot(id), nativeEffect: { behavior, baseTimeMultiplier: time, baseReorderBonus: bonus, ...extra },
});
const configureNative = (r, x, direction = 'desc') => {
  x.runtime.placedCookers = [nativeSlot(90211, 'DefaultSeries', .7, 0), nativeSlot(90212, 'SuspiciousSeries', 1.1, .30)];
  x.data.recipes[0].baseCookTime = 10;
  for (const order of [x.orders[0], x.normalOrders[0]]) Object.assign(order,
    { hasReorderOverride: false, remainingOrderCount: 3, freeOrderCount: 0, nextQueuedFreeOrder: false });
  Object.assign(r, { cookTimingAvailable: true, quickCook: false, cookTimeModifiers: [],
    reorderAvailable: true, orderCycleRate: 1, reorderModifiers: [] });
  x.preferences.recommendationSortProfile = { preset: 'custom', objectives: [
    { key: 'cookTime', enabled: true, weight: 0, direction: 'asc' },
    { key: 'reorderChance', enabled: true, weight: 100, direction },
  ] };
};
for (const mode of ['续单', '腾桌', '速度', '固定预设续单', '固定预设反向', '禁续', '封顶', '最后一单', '免费续单', '忙闲', '核能', '核能禁用', '同号不回退']) {
  add('资产' + mode, (r, x) => {
    configureNative(r, x, ['腾桌', '固定预设反向'].includes(mode) ? 'asc' : 'desc');
    // 固定预设仍从请求读取两个经营效果。简单料理原先偏好快锅且续单权重为零；
    // 显式关闭耗时评分、调高续单后，正反两个方向应给出不同的同评价首选锅。
    if (mode === '固定预设续单' || mode === '固定预设反向') {
      x.preferences.recommendationSortProfile.preset = 'simple';
      x.preferences.recommendationSortProfile.objectives[0].enabled = false;
    }
    if (mode === '速度') x.preferences.recommendationSortProfile.objectives[0].weight = 100;
    if (mode === '禁续') r.orderCycleRate = 0;
    if (mode === '封顶') r.orderCycleRate = 2;
    if (mode === '忙闲') Object.assign(x.runtime.placedCookers[1], { automationAvailable: false, automationAvailability: 'Unavailable' });
    if (mode === '最后一单' || mode === '免费续单') {
      for (const order of [x.orders[0], x.normalOrders[0]])
        Object.assign(order, mode === '最后一单' ? { remainingOrderCount: 0 } : { freeOrderCount: 1 });
    }
    if (mode.startsWith('核能')) {
      x.runtime.placedCookers = [nativeSlot(90213, 'NuclearSeries', .5, 0)];
      if (mode === '核能禁用') r.activeTimedBuffIds.push(141);
    }
    if (mode === '同号不回退') x.runtime.placedCookers = [nativeSlot(0, 'unknown', 1, 0)];
  });
}
// 同档时先比较玩家选择的耗时、续单权重；归一加权分完全相同才优先低风险。概率取原生行为资产。
for (const [mode, probability, timeWeight] of [['快速', .12, 100], ['平权', .12, 0], ['必黑', 1, 0]]) {
  const x = structuredClone(cases.get('资产速度'));
  const risky = nativeSlot(90213, 'NuclearSeries', .5, 0);
  risky.nativeEffect.fullQteFailureProbability = probability;
  x.runtime.placedCookers = [risky, nativeSlot(90211, 'DefaultSeries', 1, 0)];
  x.preferences.recommendationSortProfile = { preset: 'custom', objectives: [
    { key: 'cookTime', weight: timeWeight, direction: 'asc' }, { key: 'reorderChance', weight: 0 }] };
  cases.set('核能混用' + mode, x);
}
// 只有三位一体的来源厨具支持油锅。当前配方明明是煮锅，原生续单仍按实物全部能力命中。
// 相同的效果重复登记必须叠加；不透明条件既不调用，也不会让另一口可解释的锅失去选择资格。
for (const mode of ['多用锅', '叠加', '条件']) add('登记' + mode, (r, x) => {
  configureNative(r, x);
  x.runtime.placedCookers = [nativeSlot(90211, 'DefaultSeries', .7, 0),
    { ...nativeSlot(90213, 'HecatiaTrinityPotSteamerFryer', 1, 0), typeIds: [1, 3, 4], typeNames: ['煮锅', '油锅', '蒸锅'] }];
  r.activeTimedBuffIds = [90210];
  const modifier = { tagId: 80, cookerTypeId: 3, bonus: .15, conditional: mode === '条件' };
  r.reorderModifiers = mode === '叠加' ? [modifier, modifier] : [modifier];
});
add('续单窗口外', (r, x) => {
  configureNative(r, x);
  x.runtime.placedCookers = [nativeSlot(90211, 'DefaultSeries', 1, 0)];
  x.data.foodTagIdMap[82] = '水产';
  x.data.recipes = Array.from({ length: 32 }, (_, i) => ({ ...recipe, id: 11 + i, recipeId: 101 + i, name: '料理' + i,
    baseCookTime: 10, positiveTags: i === 31 ? ['饱腹', '水产'] : ['饱腹'] }));
  x.runtime.availableRecipeIds = x.data.recipes.map(item => item.id);
  r.reorderModifiers = [{ tagId: 82, cookerTypeId: 0, bonus: .2, conditional: false }];
});
// 未知客人委托会覆写锅具与登记的总增量。缺失这项资料时不得向该桌显示概率。
for (const state of [true, null]) add('客组覆盖' + state, (r, x) => {
  configureNative(r, x);
  x.orders[0].hasReorderOverride = x.normalOrders[0].hasReorderOverride = state;
});
// 下限、标签、方向均来自登记。相同型号可因评价与原生门控不同而被排除，
// 高收益的锅不能在会降低实际评价时进入合格数组。
add('续单不可买评价', (r, x) => {
  configureNative(r, x);
  x.runtime.placedCookers[1] = nativeSlot(90212, 'SparrowSeries', .8, .4);
  x.data.rareCustomers[0].positiveTags = x.data.rareCustomers[0].beverageTags = [];
  x.orders[0].foodTag = '饱腹'; x.orders[0].beverageTag = '水果';
});
for (const kind of ['料理', '酒水', '通配']) add('原生保底' + kind, (r, x) => {
  configureNative(r, x);
  r.activeTimedBuffIds = [90210];
  if (kind === '酒水') x.data.beverageTagIdMap[37] = '水果';
  r.evaluationFloors = [{ tagId: kind === '料理' ? 80 : kind === '酒水' ? 37 : -100,
    beverage: kind === '酒水', minimum: 4 }];
});
add('风神额外加料', (r, x) => {
  configureNative(r, x);
  x.runtime.placedCookers = [nativeSlot(90213, 'PeerlessWindGodSteamer', .80, 0,
    { extraTimeMultiplier: .375, extraReorderBonus: .30 })];
  // 原菜单这道菜排斥“甜”，将新增的中性材料提供给加料路径，且给其它目标零权重。
  x.data.ingredients.push({ id: 9, name: '中性材料', tags: ['水产'], level: 1, price: 1 });
  x.runtime.availableIngredientIds.push(9); x.runtime.ownedIngredientQty[9] = 20;
  for (const key of ['foodPreference', 'beveragePreference', 'negativeRisk', 'extraCount', 'resourcePressure', 'totalCost', 'profit', 'beverageStock'])
    x.preferences.recommendationSortProfile.objectives.push({ key, weight: 0 });
});
// 只改客桌队首，与“剩余免费次数”分开。共享缓存依次看到强制免费、未知、明确终止和再度可续单，
// 两类订单的合格锅顺序与展示加成都必须跟进，不能复用前一行的选锅结果。
for (const [name, patch] of [
  ['队首免费', { nextQueuedFreeOrder: true }],
  ['队首缺读', { nextQueuedFreeOrder: null }],
  ['队首缺读且离桌', { nextQueuedFreeOrder: null, remainingOrderCount: -1 }],
  ['队首免费且客组缺读', { nextQueuedFreeOrder: true, hasReorderOverride: null }],
  ['队首撤销', { nextQueuedFreeOrder: false }],
]) add(name, (r, x) => {
  configureNative(r, x);
  for (const order of [x.orders[0], x.normalOrders[0]]) Object.assign(order, patch);
});
// 梅蒂欣“忧郁之毒”取决于真实附加标签；牛奶例外看商品编号。两杯酒有相同评价，
// 一杯能保留同档可疑锅的收益，另一杯必然离桌，应回到较快的同档锅。
for (const mode of ['配对', '普客牛奶', '固有同名标签', '末单', '队首免单', '零加成', '上桌有毒', '上桌无毒', '已送其他酒', '已送牛奶', '已送酒不明']) {
  add('毒' + mode, (r, x) => {
    configureNative(r, x);
    x.data.foodTagIdMap[4000] = '忧郁之毒';
    // 牛奶置于基础预选窗口以外，仅有一瓶且售价偏高。关闭其它权重，避免价格偏好自行推高它。
    x.data.beverages = [beverage, ...Array.from({ length: 36 }, (_, i) => ({ ...beverage, id: 100 + i, name: '酒' + i })),
      { ...beverage, id: 24, name: '牛奶', price: 18 }];
    x.runtime.availableBeverageIds = x.data.beverages.map(b => b.id);
    x.runtime.ownedBeverageQty = Object.fromEntries(x.data.beverages.map(b => [b.id, b.id === 24 ? 1 : 20]));
    for (const key of ['foodPreference', 'beveragePreference', 'negativeRisk', 'extraCount', 'resourcePressure', 'totalCost', 'profit', 'beverageStock'])
      x.preferences.recommendationSortProfile.objectives.push({ key, weight: 0 });
    if (mode === '固有同名标签') x.data.recipes[0].positiveTags.push('忧郁之毒');
    else r.extraCookTagIds = [4000];
    if (mode === '普客牛奶') x.normalOrders[0].beverageId = 24;
    if (mode === '队首免单' || mode === '末单') for (const order of [x.orders[0], x.normalOrders[0]])
      Object.assign(order, mode === '队首免单' ? { nextQueuedFreeOrder: true } : { remainingOrderCount: 0 });
    if (mode === '零加成') x.runtime.placedCookers[1].nativeEffect.baseReorderBonus = 0;
    if (mode.startsWith('上桌')) {
      const poisoned = mode === '上桌有毒';
      for (const order of [x.orders[0], x.normalOrders[0]]) Object.assign(order, {
        hasServedFood: true, servedFoodId: 11, servedFoodTagIds: [80, 4000], servedFoodCookerId: 90211, servedFoodHasReorderPoison: poisoned });
      if (poisoned) r.extraCookTagIds = []; // 现有的 BUFF 已结束，仍须看那份实物自己的附加标签。
    }
    if (mode.startsWith('已送')) Object.assign(x.normalOrders[0], { hasServedBeverage: true,
      servedBeverageId: mode === '已送其他酒' ? 21 : mode === '已送牛奶' ? 24 : null });
  });
}
add('最低档', (r, x) => {
  configureNative(r, x);
  // 两个不同参数的夜雀锅均执行同一种原生雀歌改判。零喜好时两者都得 0 档；
  // ExBadLeave 即使允许继续也给 MainOrderCycle 传零加量。
  for (const cooker of x.runtime.placedCookers) cooker.nativeEffect.behavior = 'SparrowSeries';
  x.data.rareCustomers[0].positiveTags = x.data.rareCustomers[0].beverageTags = [];
});
// 怪诞首阶段允许替换原单，须先满足三个喜好命中。两杯挑战得分完全相同，
// 优先续单时应改送牛奶并使用可疑锅；一旦牛奶独少一个喜好，必须守住挑战硬分。
for (const same of [true, false]) add('怪诞毒' + same, (r, x) => {
  configureNative(r, x);
  x.data.source = 'runtime';
  x.specialBusiness = { active: true, challengeTypeAvailable: true, challengeType: 'Story_WackyCookingCompetition',
    phase: 'Phase1', foodTargetTags: [], targetTagTimeProgress: 1 };
  Object.assign(x.normalOrders[0], { specialBusinessRole: 'wacky-target-order',
    foodPreferenceTags: ['饱腹', '鲜'], beveragePreferenceTags: ['水果', '低酒精'] });
  x.data.recipes[0].positiveTags = ['饱腹', '鲜']; x.data.foodTagIdMap[4000] = '忧郁之毒'; r.extraCookTagIds = [4000];
  const original = { ...beverage, tags: ['水果', '低酒精'] };
  x.data.beverages = [original, { ...original, id: 24, name: '牛奶', tags: same ? original.tags : ['水果'] }];
  x.runtime.availableBeverageIds = [21, 24]; x.runtime.ownedBeverageQty = { 21: 10, 24: 10 };
});
// 将同一组现场事实按两个独立开关重新求解，覆盖旧协议资产、真实支付与保底/夜雀的评价边界。
// 这里只改变推荐偏好，即使两个模块都关闭，免耗菜单资格、倍耗、禁用技能和风险锅仍以原生事实为准。
for (const source of ['封配方', '倍耗不足', '免费菜单', '免费手选', '仅核能', '禁核能技能', '魔神复诵', '原生保底通配', '单台夜雀', '夜雀独占']) {
  for (const [cooker, buff] of [[true, false], [false, true], [false, false]]) {
    const input = structuredClone(cases.get(source));
    Object.assign(input.preferences, { cookerEffectsModuleEnabled: cooker, buffEffectsModuleEnabled: buff });
    cases.set(`${source}/${Number(cooker)}${Number(buff)}`, input);
  }
}
const requests = [...cases.values()].map(args => JSON.stringify({ operation: 'orders-cached', args }));
const run = spawnSync('dotnet', ['tests/csharp-business-orders/bin/Release/net6.0/CSharpBusinessOrders.dll'], {
  input: requests.join('\n') + '\n', encoding: 'utf8', maxBuffer: 32 * 1024 * 1024, windowsHide: true,
});
assert.equal(run.status, 0, run.stderr || run.error?.message);
const rows = run.stdout.trim().split(/\r?\n/).map(JSON.parse);
const results = Object.fromEntries([...cases.keys()].map((name, i) => {
  assert.equal(rows[i].ok, true, name + ' ' + rows[i].error); return [name, rows[i].result];
}));
const plans = name => results[name].recommendations[0]?.executionPlans ?? [];
const target = name => results[name].normalExecutionTargets[0].target;
for (const mode of ['10', '01', '00']) {
  for (const name of ['封配方', '倍耗不足', '免费手选', '魔神复诵']) {
    assert.equal(plans(name + '/' + mode).length, 0, name + mode);
    assert.equal(target(name + '/' + mode), null, name + mode);
  }
  for (const name of ['免费菜单', '仅核能', '禁核能技能']) {
    assert.ok(plans(name + '/' + mode).length, name + mode);
    assert.ok(target(name + '/' + mode), name + mode);
  }
  // 强制夜雀低分时仍按可达下限承诺；只忽略正向收益、始终保留正确出品和负向评价约束。
  assert.equal(plans('单台夜雀/' + mode)[0].predictedEvaluation, 1);
  const sparrow = plans('夜雀独占/' + mode)[0];
  if (mode === '10') assert.equal(sparrow.predictedEvaluation, 4);
  else assert.ok(sparrow.predictedEvaluation < 4);
  const floor = plans('原生保底通配/' + mode)[0];
  // 普客原菜原酒仅在有确定保底时发布精确档位。
  assert.equal(target('原生保底通配/' + mode).predictedEvaluation, mode === '01' ? 3 : undefined);
  if (mode === '01') assert.equal(floor.predictedEvaluation, 4);
  else assert.ok(floor.predictedEvaluation < 4);
}
for (const name of ['封配方', '封材料', '封材料标签', '不在菜单', '成品传说', '倍耗不足', '免费手选', '未知', '无倍耗字段', '魔神复诵']) {
  assert.equal(plans(name).length, 0, name); assert.equal(target(name), null, name);
}
for (const name of ['初始', '编号不同', '倍耗满足', '免费菜单', '仅核能', '禁核能技能']) {
  assert.ok(plans(name).length, name); assert.ok(target(name), name);
}
for (const name of ['文化', '酒', '保底与忙闲']) {
  const first = plans(name)[0];
  assert.equal(first.predictedEvaluation, 4, name);
  assert.deepEqual(first.eligibleCookerIds, [0, 5], name);
  assert.equal(target(name).predictedEvaluation, 3, name);
  assert.equal(results[name].normalOrderDetailPlans[0].usesSpecialExecution, false, name);
  const variant = results[name].recommendations[0].displayPlans[0].variants[0];
  assert.equal(variant.cookerDisplayName, '型号0'); assert.ok(variant.cookerEvaluationReason);
}
assert.deepEqual(plans('夜雀独占')[0].eligibleCookerIds, [5]);
assert.equal(plans('夜雀独占')[0].predictedEvaluation, 4);
assert.ok(plans('免禁忌').some(p => p.food.extraIngredients.some(i => i.id === 2)));
assert.ok(plans('初始').every(p => p.food.extraIngredients.length === 0));
assert.ok(target('已上酒')); assert.deepEqual(target('禁核能技能').eligibleCookerIds, [20]);
assert.equal(target('挑战原单').predictedEvaluation, undefined);
assert.deepEqual(target('挑战原单').eligibleCookerIds, [0, 5]);
assert.equal(plans('全局雀歌')[0].predictedEvaluation, 2);
assert.equal(plans('单台夜雀')[0].predictedEvaluation, 1);
assert.equal(plans('厨具技能禁用')[0].predictedEvaluation, 2);
for (const name of ['幽幽子剧情0', '幽幽子剧情1', '幽幽子重修1', '恋恋破盾0', '恋恋破盾1'])
  assert.deepEqual(plans(name)[0]?.eligibleCookerIds, [5], name);
for (const name of ['幽幽子重修0', '送酒途中', '缺成品标签', '等级不足']) assert.equal(plans(name).length, 0, name);
for (const tag of [1, 2]) {
  const first = plans('上酒回读' + tag)[0];
  assert.equal(first.beverage.beverage.id, 21); assert.deepEqual(first.beverage.activeTags, [tag === 1 ? '中酒精' : '水果']);
  assert.equal(first.predictedEvaluation, tag === 1 ? 4 : 2);
  assert.equal(results['上酒回读' + tag].recommendations[0].displayPlans[0].beverage.id, 21);
}
for (const model of [5, null, -1]) {
  const plan = plans('上菜回读' + model)[0];
  assert.equal(plan.food.supplySource, 'served'); assert.equal(plan.eligibleCookerIds, undefined);
  assert.equal(plan.predictedEvaluation, model === 5 ? 4 : model === -1 ? 3 : undefined);
  assert.equal(results['上菜回读' + model].recommendations[0].displayPlans[0].variants[0].supplySource, 'served');
}
for (const stock of [0, 1]) {
  const plan = plans('暗黑成品' + stock)[0];
  assert.equal(plan.food.supplySource, stock ? 'stored' : 'cook');
  assert.ok(!plan.food.activeTags.includes('文化底蕴'));
  assert.equal(plan.predictedEvaluation, 4);
  assert.match(plan.cookerEvaluationReason, /猫醉步/);
  if (stock) assert.equal(plan.eligibleCookerIds, undefined);
  else assert.deepEqual(plan.eligibleCookerIds, [0, 5]);
}
for (const name of ['妖梦', '叠加']) {
  const row = results['时间' + name].recommendations[0];
  assert.equal(row.executionPlans[0].food.recipe.id, 40, name + '未选择窗口外的料理台配方');
  assert.deepEqual(row.executionPlans[0].eligibleCookerIds, [4]);
  assert.equal(row.executionPlans[0].estimatedBaseCookSeconds, .01);
  assert.equal(row.displayPlans[0].variants[0].estimatedBaseCookSeconds, .01);
  assert.ok(row.displayPlans.every(plan => plan.variants.every(variant =>
    variant.cookerModelId === plan.variants[0].cookerModelId && variant.estimatedBaseCookSeconds === plan.variants[0].estimatedBaseCookSeconds)),
  '同一标题下的具体做法使用了不同型号或基准耗时');
  assert.equal(row.recipes[0].recipe.id, 40);
  assert.equal(target('时间' + name).foodId, 11, '固定普客原单被加速效果替换');
}
for (const name of ['未加速', '停用', '零权', '反向', '不匹配标签', '条件未知', '全场计次', '封台菜', '全类同速', '低评价'])
  assert.notEqual(plans('时间' + name)[0].food.recipe.id, 40, name + '不应推高料理台配方');
assert.equal(plans('时间全场计次')[0].estimatedBaseCookSeconds, .01, '公共快煮覆盖了全部类型倍率');
for (const mode of ['续单', '腾桌', '速度', '固定预设续单', '固定预设反向', '禁续', '封顶', '最后一单', '免费续单', '忙闲']) {
  const first = ['续单', '固定预设续单', '忙闲'].includes(mode) ? 90212 : 90211;
  const ids = first === 90212 ? [90212, 90211] : [90211, 90212];
  const chance = first === 90212 ? .30 : 0;
  const projected = [plans('资产' + mode)[0], target('资产' + mode),
    results['资产' + mode].normalOrderDetailPlans[0].displayPlans[0].variants[0]];
  for (const value of projected) {
    assert.deepEqual(value.eligibleCookerIds, ids, mode);
    assert.ok(Math.abs(value.reorderChanceContribution - chance) < 1e-6, mode);
    assert.ok(Math.abs(value.estimatedBaseCookSeconds - (first === 90212 ? 11 : 7)) < 1e-6, mode);
  }
}
// 随机出黑可由现有的完工校验与有界回退处理；无法识别的原生行为仍不可按编号猜测。
assert.equal(plans('资产同号不回退').length, 0);
assert.equal(target('资产同号不回退'), null);
assert.deepEqual(plans('资产核能')[0].eligibleCookerIds, [90213]);
assert.match(plans('资产核能')[0].cookerEvaluationReason, /5%/);
assert.doesNotMatch(plans('资产核能禁用')[0].cookerEvaluationReason ?? '', /出黑|黑暗料理/);
assert.deepEqual(plans('资产核能禁用')[0].eligibleCookerIds, [90213]);
for (const [mode, ids] of [['快速', [90213, 90211]], ['平权', [90211, 90213]], ['必黑', [90211]]]) {
  assert.deepEqual(plans('核能混用' + mode)[0].eligibleCookerIds, ids, mode);
  assert.deepEqual(target('核能混用' + mode).eligibleCookerIds, ids, mode);
}
for (const value of [target('核能混用快速'), plans('核能混用快速')[0]]) {
  assert.match(value.cookerEvaluationReason, /首选核能厨具.*12%/);
  assert.match(value.cookerEvaluationReason, /开启自动收菜后/);
}
for (const value of [target('核能混用平权'), plans('核能混用平权')[0]]) {
  assert.match(value.cookerEvaluationReason, /首选忙碌时可能改用核能厨具.*12%/);
}
assert.doesNotMatch(target('核能混用必黑').cookerEvaluationReason ?? '', /核能/);
for (const [mode, expected] of [['多用锅', .15], ['叠加', .30], ['条件', 0]]) {
  const first = plans('登记' + mode)[0];
  assert.equal(first.eligibleCookerIds[0], mode === '条件' ? 90211 : 90213);
  assert.ok(Math.abs(first.reorderChanceContribution - expected) < 1e-6, mode);
}
assert.equal(plans('续单窗口外')[0].food.recipe.id, 42, '仅受续单登记影响的窗口外料理应能列首位');
for (const state of [true, null]) for (const value of [plans('客组覆盖' + state)[0], target('客组覆盖' + state)]) {
  assert.equal(value.eligibleCookerIds[0], 90211);
  assert.equal(value.reorderChanceContribution, undefined);
}
assert.deepEqual(plans('续单不可买评价')[0].eligibleCookerIds, [90211]);
for (const kind of ['料理', '酒水', '通配']) {
  assert.equal(plans('原生保底' + kind)[0].predictedEvaluation, 4, kind);
  assert.equal(target('原生保底' + kind).predictedEvaluation, 3, kind);
}
assert.deepEqual(plans('风神额外加料')[0].food.extraIngredients.map(i => i.id), [9]);
assert.ok(Math.abs(plans('风神额外加料')[0].reorderChanceContribution - .30) < 1e-6);
for (const name of ['队首免费', '队首缺读', '队首缺读且离桌', '队首免费且客组缺读', '队首撤销']) {
  for (const row of [plans(name)[0], target(name)]) {
    assert.equal(row.eligibleCookerIds[0], name === '队首撤销' ? 90212 : 90211, name);
    if (name === '队首缺读') assert.equal(row.reorderChanceContribution, undefined, name);
    else assert.ok(Math.abs(row.reorderChanceContribution - (name === '队首撤销' ? .30 : 0)) < 1e-6, name);
  }
}
for (const mode of ['配对', '普客牛奶', '零加成', '队首免单', '上桌有毒']) {
  const first = plans('毒' + mode)[0];
  assert.equal(first.beverage.beverage.id, 24, mode + '应保留原生续单机会（包括窗口外牛奶）');
  if (mode === '配对') {
    assert.equal(first.eligibleCookerIds[0], 90212);
    const other = plans('毒配对').find(p => p.beverage.beverage.id !== 24);
    assert.equal(other.eligibleCookerIds[0], 90211);
    assert.equal(other.reorderChanceContribution, 0);
  }
}
for (const mode of ['配对', '已送其他酒', '队首免单', '末单']) {
  assert.equal(target('毒' + mode).eligibleCookerIds[0], 90211, mode);
  assert.equal(target('毒' + mode).reorderChanceContribution, 0, mode);
}
for (const mode of ['普客牛奶', '已送牛奶', '固有同名标签']) {
  assert.equal(target('毒' + mode).eligibleCookerIds[0], 90212, mode);
  assert.ok(target('毒' + mode).reorderChanceContribution > .29, mode);
}
assert.equal(target('毒已送酒不明').reorderChanceContribution, undefined);
assert.equal(target('毒上桌有毒').reorderChanceContribution, 0);
assert.equal(target('毒上桌无毒').reorderChanceContribution, undefined);
assert.notEqual(plans('毒上桌无毒')[0].beverage.beverage.id, 24);
assert.equal(plans('最低档')[0].predictedEvaluation, 0);
assert.deepEqual(plans('最低档')[0].eligibleCookerIds, [90211, 90212]);
assert.equal(plans('最低档')[0].reorderChanceContribution, 0);
for (const same of [true, false]) {
  const challenge = target('怪诞毒' + same);
  assert.equal(challenge?.beverageId, same ? 24 : 21, '首阶段硬分与续单偏好顺序');
  assert.equal(challenge.eligibleCookerIds[0], same ? 90212 : 90211);
  assert.ok(Math.abs(challenge.reorderChanceContribution - (same ? .30 : 0)) < 1e-6);
}
console.log('经营规则、厨具型号与普通/稀客计划回归通过，共 ' + cases.size + ' 组。');
