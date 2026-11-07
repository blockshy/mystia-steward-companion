import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { resolve, join } from 'node:path';
import { gunzipSync } from 'node:zlib';
import { createHash } from 'node:crypto';

// 独立原生规则 oracle：期望值依据已核对的 Native 控制流重新建模，不调用任何生产评分辅助函数。
// 证据：GuestGroupController.Evaluate RVA 0x4C36B0 的 Except/if-else-if/保底与上限；
// GuestsManager.EvaluateOrder RVA 0x4CE1C0 的 0..4 档位归并；恋回调 RVA 0x75D310 的查表和护盾条件。
// 不涵盖雀之歌、厨具、符卡改判等后置事件，也不声称执行了实际游戏评价。
const [evidenceArg, hostArg, outputName = 'current'] = process.argv.slice(2);
const evidence = resolve(evidenceArg); const host = resolve(hostArg);
const data = JSON.parse(readFileSync(join(evidence, 'normalized-catalog.json'), 'utf8'));
const cases = []; const expected = []; const coverage = {};
function add(operation, args, value, category) {
  cases.push({ operation, args }); expected.push(value); coverage[category] = (coverage[category] ?? 0) + 1;
}
const unique = values => [...new Set(values)];
function nativeScore(args) {
  const customer = args.demand.customer; let basics = 0; let positives = 0; let negatives = 0;
  const sides = [
    [args.food, 'meetsRequiredFood', args.demand.requiredFoodTag, customer.positiveTags, customer.negativeTags],
    [args.beverage, 'meetsRequiredBeverage', args.demand.requiredBeverageTag, customer.beverageTags, customer.beverageNegativeTags ?? []],
  ];
  for (const [side, flag, requested, likes, hates] of sides) {
    if (!side) continue;
    basics += side[flag] ? 1 : 0;
    // Enumerable.Except 同时删除请求标签和重复元素；同一标签位于喜恶两集合时先判喜欢。
    for (const tag of unique(side.activeTags).filter(tag => tag !== requested)) {
      if (likes.includes(tag)) positives++; else if (hates.includes(tag)) negatives++;
    }
  }
  const raw = basics + positives - negatives;
  let nativeReturn;
  if (basics === 2) nativeReturn = Math.max(2, raw);
  else if (basics === 1) nativeReturn = Math.min(3, Math.max(0, raw));
  else nativeReturn = Math.min(1, Math.max(0, raw));
  const evaluation = nativeReturn >= 4 ? 4 : nativeReturn >= 3 ? 3 : nativeReturn >= 2 ? 2 : nativeReturn > 0 ? 1 : 0;
  return { BaseDemandScore: basics, ExtraPreferenceScore: positives, NegativeCount: negatives, RawScore: raw, EvaluationScore: evaluation };
}
function pair(customer, recipe, beverage) {
  const foodRequest = customer.positiveTags[0]; const beverageRequest = customer.beverageTags[0];
  const foodTags = recipe.positiveTags; const beverageTags = beverage.tags;
  return { demand: { customer, requiredFoodTag: foodRequest, requiredBeverageTag: beverageRequest },
    food: { recipe, activeTags: foodTags, meetsRequiredFood: foodTags.includes(foodRequest),
      matchedPositiveTags: foodTags.filter(x => customer.positiveTags.includes(x)), matchedNegativeTags: foodTags.filter(x => customer.negativeTags.includes(x)) },
    beverage: { beverage, activeTags: beverageTags, meetsRequiredBeverage: beverageTags.includes(beverageRequest),
      matchedTags: beverageTags.filter(x => customer.beverageTags.includes(x)), matchedNegativeTags: [] } };
}
// 全部70个原生画像、163个真实配方、46个真实酒水均参与。双侧采用确定性轮转配对；
// 这是完整目录的规则覆盖，不宣称穷举70×163×46个配对，更不混同加料搜索的全状态空间。
for (const customer of data.rareCustomerProfiles) {
  for (const [index, recipe] of data.recipes.entries()) {
    const args = pair(customer, recipe, data.beverages[index % data.beverages.length]);
    add('native', args, nativeScore(args), 'real-profile-recipe');
  }
  for (const [index, beverage] of data.beverages.entries()) {
    const args = pair(customer, data.recipes[index % data.recipes.length], beverage);
    add('native', args, nativeScore(args), 'real-profile-beverage');
  }
}
// 增强目录单列，避免把评分输入变化混入旧新同输入性能对照。先确认生产normalizer确实保留
// 真实资产联结得到的流行反应和酒水厌恶，再独立计算含这些有效标签的评价。
const enhanced = JSON.parse(readFileSync(join(evidence, 'enhanced-runtime-data.json'), 'utf8'));
const normalizedRun = spawnSync('dotnet', [host], { input: JSON.stringify({ operation: 'normalize', args: enhanced }) + '\n',
  encoding: 'utf8', windowsHide: true, maxBuffer: 16 * 1024 * 1024, timeout: 60000 });
assert.equal(normalizedRun.status, 0, normalizedRun.stderr); const normalizedResponse = JSON.parse(normalizedRun.stdout);
assert.equal(normalizedResponse.ok, true, normalizedResponse.error);
for (const customer of enhanced.rareCustomers) {
  const normalized = normalizedResponse.result.rareCustomerProfiles.find(x => x.id === customer.id);
  assert.ok(normalized, `增强画像${customer.id}丢失`);
  for (const field of ['positiveTags', 'negativeTags', 'beverageNegativeTags']) assert.deepStrictEqual(normalized[field], customer[field] ?? [], `${customer.id}.${field}未完整透传`);
  for (const foodMarkers of [[], ['流行喜爱'], ['流行厌恶'], ['流行喜爱', '流行厌恶']])
    for (const beverageMarkers of [[], ['流行喜爱'], ['流行厌恶'], ['流行喜爱', '流行厌恶']]) {
      const foodTag = customer.positiveTags.find(x => !x.startsWith('流行'));
      const beverageTag = customer.beverageTags[0];
      const args = { demand: { customer, requiredFoodTag: foodTag, requiredBeverageTag: beverageTag },
        food: { activeTags: [foodTag, ...foodMarkers], meetsRequiredFood: true },
        beverage: { activeTags: [beverageTag, ...beverageMarkers], meetsRequiredBeverage: true } };
      add('native', args, nativeScore(args), 'real-asset-reaction');
    }
}
// 末尾修复的独立回归：幽幽子标签说明和可推进门禁必须读取实际客人酒水厌恶。
// 故意让候选 matchedNegativeTags 为空，确保旧的单侧命中数组实现不能碰巧通过。
const actualYuyuko = enhanced.rareCustomers.find(x => x.id === 23); assert.ok(actualYuyuko);
const actualBeverageHate = enhanced.rareCustomers.find(x => x.beverageNegativeTags?.length); assert.ok(actualBeverageHate);
for (const customer of [actualYuyuko, actualBeverageHate])
  for (const foodMarkers of [[], ['流行喜爱'], ['流行厌恶'], ['流行喜爱', '流行厌恶']])
  for (const beverageMarkers of [[], ['流行喜爱'], ['流行厌恶'], ['流行喜爱', '流行厌恶']]) {
    const requiredFoodTag = customer.positiveTags.find(x => !x.startsWith('流行'));
    const requiredBeverageTag = customer.beverageTags[0];
    const foodTags = unique([...customer.positiveTags.filter(x => !x.startsWith('流行')).slice(0, 3), ...foodMarkers]);
    const beverageTags = unique([requiredBeverageTag, ...beverageMarkers]);
    const food = { recipe: { level: 3 }, activeTags: foodTags, meetsRequiredFood: true,
      matchedPositiveTags: foodTags.filter(x => customer.positiveTags.includes(x)), matchedNegativeTags: [] };
    const beverage = { beverage: { level: 2 }, activeTags: beverageTags, meetsRequiredBeverage: true,
      matchedTags: beverageTags.filter(x => customer.beverageTags.includes(x)), matchedNegativeTags: [] };
    const demand = { customer, requiredFoodTag, requiredBeverageTag };
    const score = nativeScore({ food, beverage, demand });
    const negatives = foodTags.filter(x => x !== requiredFoodTag && !customer.positiveTags.includes(x) && customer.negativeTags.includes(x))
      .concat(beverageTags.filter(x => x !== requiredBeverageTag && !customer.beverageTags.includes(x) && (customer.beverageNegativeTags ?? []).includes(x)));
    for (const mode of ['retake-tag-order', 'story-level-sum', 'unsupported']) {
      const tagMode = mode === 'retake-tag-order', storyMode = mode === 'story-level-sum';
      add('yuyuko', { mode, food, beverage, demand }, {
        baseDemandScore: 2, extraPreferenceScore: tagMode ? score.ExtraPreferenceScore : 0,
        evaluationScore: tagMode ? score.EvaluationScore : storyMode ? 3 : 0,
        foodExtraPreferenceTags: tagMode ? food.matchedPositiveTags.filter(x => x !== requiredFoodTag) : [],
        beverageExtraPreferenceTags: tagMode ? beverage.matchedTags.filter(x => x !== requiredBeverageTag) : [],
        negativeTags: tagMode ? negatives : [], canProgress: storyMode || tagMode && negatives.length === 0 && score.EvaluationScore >= 3,
        mode, levelSum: 5,
      }, 'real-asset-yuyuko-negative-projection');
    }
  }
// 在真实目录之外明确增加数值边界：双满足保底、单/双不满足上限、请求标签不重复加分、
// 重复有效标签、喜欢与厌恶重叠以及高分归并。独立期望会识别旧公式的边界错误。
for (const foodMatch of [false, true]) for (const beverageMatch of [false, true])
  for (let positive = 0; positive <= 5; positive++) for (let negative = 0; negative <= 5; negative++) {
    const likes = Array.from({ length: positive }, (_, i) => `like${i}`);
    const hates = Array.from({ length: negative }, (_, i) => `hate${i}`);
    const args = { demand: { requiredFoodTag: 'request', requiredBeverageTag: 'drink',
      customer: { positiveTags: ['request', 'overlap', ...likes], negativeTags: ['request', 'overlap', ...hates], beverageTags: ['drink', 'extra'], beverageNegativeTags: ['extra'] } },
      food: { activeTags: ['request', 'overlap', ...likes, ...hates, ...likes], meetsRequiredFood: foodMatch },
      beverage: { activeTags: ['drink', 'extra', 'extra'], meetsRequiredBeverage: beverageMatch } };
    add('native', args, nativeScore(args), 'native-branch-boundaries');
  }
for (const foodIdMatches of [false, true]) for (const beverageIdMatches of [false, true]) for (const hasModifier of [false, true])
  for (const effectiveTags of [[], ['basis'], ['basis', 'new'], ['new', 'other', 'new']]) {
    const args = { foodIdMatches, beverageIdMatches, hasModifier, originalTags: ['basis'], effectiveTags, preferences: ['basis', 'new', 'other'] };
    const expectedValue = !foodIdMatches || !beverageIdMatches ? 0 : hasModifier && effectiveTags.some(x => x !== 'basis' && args.preferences.includes(x)) ? 3 : 2;
    add('normal', args, expectedValue, 'normal-id-modifier');
  }

// 非线性映射是专门构造的测试输入，不是游戏当前实际数值。它可区分查表求和、等级求和和价格猜分。
const mapping = { 0: 7, 1: 11, 2: 29, 3: 41, 4: 83, 5: 127 };
const asset = JSON.parse(readFileSync(join(evidence, 'native-koishi-assets.json'), 'utf8'));
const bossTree = asset.objects.find(x => x.tree?.m_Name === 'DLC2_KoishiBossData')?.tree;
assert.ok(bossTree, '必须提供本机真实Addressables提取的恋Boss规则');
for (const mode of ['koishidata', 'koishiDataNormal', 'koishiDataHard', 'koishiDataLunatic']) {
  const actualMapping = Object.fromEntries(bossTree[mode].levelToDamage.map(x => [x.x, x.y]));
  // 这里使用资产中的实际值，逐一覆盖当前完整目录内出现的所有等级组合。
  for (const foodLevel of unique(data.recipes.map(x => x.level))) for (const beverageLevel of unique(data.beverages.map(x => x.level))) {
    const known = Object.hasOwn(actualMapping, foodLevel) && Object.hasOwn(actualMapping, beverageLevel);
    add('mapping', { mapping: actualMapping, foodLevel, beverageLevel },
      { known, score: known ? actualMapping[foodLevel] + actualMapping[beverageLevel] : 0 }, 'real-asset-koishi-mapping');
  }
}
for (let foodLevel = 0; foodLevel <= 5; foodLevel++) for (let beverageLevel = 0; beverageLevel <= 5; beverageLevel++) {
  add('mapping', { mapping, foodLevel, beverageLevel }, { known: true, score: mapping[foodLevel] + mapping[beverageLevel] }, 'koishi-mapping');
  add('koishi-evaluation', { foodLevel, beverageLevel, foodPrice: 99999, beveragePrice: 99999, preferenceMatches: 100, negativeMatches: 100 },
    foodLevel + beverageLevel >= 8 ? 4 : foodLevel + beverageLevel >= 5 ? 3 : 2, 'koishi-level-threshold');
}
for (const invalid of [null, {}, [], { 0: -1, 1: 5 }, { 0: 1.5, 1: 5 }, { '00': 7, 1: 5 }, { 0: '7', 1: 5 }, { 0: 100001, 1: 5 }, { 0: 7 }, Object.fromEntries(Array.from({ length: 65 }, (_, index) => [index, index]))])
  add('mapping', { mapping: invalid, foodLevel: 0, beverageLevel: 1 }, { known: false, score: 0 }, 'koishi-invalid-mapping');
for (const foodLevel of [null, -1, 1.5, 99]) add('mapping', { mapping, foodLevel, beverageLevel: 1 }, { known: false, score: 0 }, 'koishi-invalid-level');
add('mapping', { mapping: { 0: 0, 1: 0 }, foodLevel: 0, beverageLevel: 1 }, { known: true, score: 0 }, 'koishi-zero-is-known');

for (let foodMask = 0; foodMask < 32; foodMask++) for (let beverageMask = 0; beverageMask < 4; beverageMask++) {
  const foodTags = ['like1', 'like2', 'like3', 'hate1', 'hate2'].filter((_, index) => foodMask & (1 << index));
  const beverageTags = ['drink1', 'drink2'].filter((_, index) => beverageMask & (1 << index));
  const rule = { koishiFoodPreferenceTags: ['like1', 'like2', 'like3'], koishiFoodHateTags: ['hate1', 'hate2'], koishiBeveragePreferenceTags: ['drink1', 'drink2'] };
  const likes = foodTags.filter(x => x.startsWith('like')).length; const hates = foodTags.filter(x => x.startsWith('hate')).length;
  add('shield', { food: { activeTags: foodTags }, beverage: { activeTags: beverageTags }, rule }, likes - hates >= 2 && beverageMask === 3, 'koishi-shield');
}

let enhancedPlansChecked = 0;
const enhancedOutput = join(evidence, `${outputName}-enhanced`);
if (existsSync(join(enhancedOutput, 'metrics.json'))) {
  assert.ok(existsSync(join(enhancedOutput, 'complete.json')), '增强画像套尚未完整运行');
  const measurements = JSON.parse(readFileSync(join(enhancedOutput, 'metrics.json'), 'utf8'));
  assert.equal(measurements.length, enhanced.rareCustomers.length);
  for (const measurement of measurements) {
    const result = JSON.parse(gunzipSync(readFileSync(join(enhancedOutput, `${measurement.index.toString().padStart(4, '0')}.json.gz`))));
    for (const row of result.recommendations) {
      const profile = enhanced.rareCustomers.find(x => x.id === row.customer.id); assert.ok(profile);
      for (const field of ['positiveTags', 'negativeTags', 'beverageTags', 'beverageNegativeTags'])
        assert.deepStrictEqual(row.customer[field] ?? [], profile[field] ?? [], `完整订单入口丢失${profile.id}.${field}`);
      const gradeByPrefix = new Map();
      for (const plan of row.executionPlans) {
        const args = { food: plan.food, beverage: plan.beverage, demand: plan.demand };
        const facts = nativeScore(args); const prefix = `${plan.bucket}|${plan.warnings.length}`;
        assert.ok(facts.EvaluationScore <= (gradeByPrefix.get(prefix) ?? Infinity), `${measurement.label}同前缀的原生评价未降序`);
        gradeByPrefix.set(prefix, facts.EvaluationScore);
        add('native', args, facts, 'enhanced-complete-order-plan'); enhancedPlansChecked++;
      }
    }
  }
}

let checked = 0;
// 批次限制降低工具传输峰值；每个结果仍逐字段验证，未从新实现反推期望，也不删除评分字段。
for (let offset = 0; offset < cases.length; offset += 500) {
  const batch = cases.slice(offset, offset + 500);
  const run = spawnSync('dotnet', [host], { input: JSON.stringify({ operation: 'oracle-batch', args: { cases: batch } }) + '\n',
    encoding: 'utf8', windowsHide: true, maxBuffer: 32 * 1024 * 1024, timeout: 60000 });
  assert.equal(run.status, 0, run.stderr || run.error?.message); const response = JSON.parse(run.stdout);
  assert.equal(response.ok, true, response.error); assert.equal(response.result.length, batch.length);
  response.result.forEach((actual, index) => { assert.deepStrictEqual(actual, expected[offset + index], `原生独立oracle案例${offset + index}`); checked++; });
}
// 不只验证新增辅助函数：完整订单入口返回的每个特殊执行方案也必须符合独立原生模型。
// 此处检查全部保留方案，不从首项推断其余79项正确；未知映射场景必须明确无执行方案。
let specialPlansChecked = 0; let blockedRuleCases = 0;
for (const [folder, fixtureFile] of [[outputName, 'fixtures.json'], [`${outputName}-extra`, 'extra.json'], [`${outputName}-impacted`, 'impacted.json'], [`${outputName}-special`, 'special.json']]) {
  const metricsPath = join(evidence, folder, 'metrics.json');
  if (!existsSync(metricsPath)) continue;
  assert.ok(existsSync(join(evidence, folder, 'complete.json')), `${folder}尚未完整运行，不把部分结果写为最终验证`);
  const fixtures = JSON.parse(readFileSync(join(evidence, fixtureFile), 'utf8'));
  const measurements = JSON.parse(readFileSync(metricsPath, 'utf8'));
  for (const measurement of measurements.filter(x => x.expectedChange)) {
    const special = fixtures[measurement.index].patch.specialBusiness;
    const result = JSON.parse(gunzipSync(readFileSync(join(evidence, folder, `${measurement.index.toString().padStart(4, '0')}.json.gz`))));
    const plans = result.recommendations.flatMap(x => x.executionPlans);
    if (measurement.label === 'real-koishi-reachable-shield') assert.ok(plans.length > 0, '护盾端到端验证不可用空集冒充通过');
    if (measurement.label === 'real-koishi-missing-revealed-drink') assert.equal(plans.length, 0, '缺少揭示酒水标签仍返回护盾执行方案');
    if (special.challengeType === 'Story_WackyCookingCompetition' && !special.wackyKoishiRulesAvailable) {
      assert.equal(plans.length, 0, `${measurement.label}缺规则仍返回执行计划`); blockedRuleCases++; continue;
    }
    for (const plan of plans) {
      assert.notEqual(plan.bucket, 'blocked');
      if (special.challengeType.includes('Yuyuko')) {
        const facts = nativeScore({ food: plan.food, beverage: plan.beverage, demand: plan.demand });
        assert.equal(facts.BaseDemandScore, 2, `${measurement.label}未满足双侧点单`);
        if (special.phase === 'Phase 2') assert.ok(facts.EvaluationScore >= 4 && facts.NegativeCount === 0, `${measurement.label}没有达到正面符卡条件`);
        else if (special.challengeType === 'Story_Yuyuko') assert.ok(plan.food.recipe.level + plan.beverage.beverage.level >= 5, `${measurement.label}剧情等级不足`);
        else assert.ok(facts.EvaluationScore >= 3 && facts.NegativeCount === 0, `${measurement.label}重修评价不足`);
      } else if (special.wackyKoishiShieldBroken) {
        const map = special.wackyKoishiLevelToDamage;
        assert.ok(Object.hasOwn(map, plan.food.recipe.level) && Object.hasOwn(map, plan.beverage.beverage.level), `${measurement.label}计划使用未映射等级`);
        assert.equal(plan.food.meetsRequiredFood, true); assert.equal(plan.beverage.meetsRequiredBeverage, true);
      } else {
        const foodTags = new Set(plan.food.activeTags); const beverageTags = new Set(plan.beverage.activeTags);
        const likes = unique(special.wackyKoishiFoodPreferenceTags); const hates = unique(special.wackyKoishiFoodHateTags);
        assert.ok(likes.filter(x => foodTags.has(x)).length - hates.filter(x => foodTags.has(x)).length >= likes.length - 1, `${measurement.label}护盾料理差值不足`);
        assert.ok(special.wackyKoishiBeveragePreferenceTags.every(x => beverageTags.has(x)), `${measurement.label}护盾酒水未全满足`);
      }
      specialPlansChecked++;
    }
  }
}
const report = { checked, coverage, profiles: data.rareCustomerProfiles.length, recipes: data.recipes.length, beverages: data.beverages.length,
  specialPlansChecked, blockedRuleCases, enhancedPlansChecked,
  hostSha256: createHash('sha256').update(readFileSync(host)).digest('hex'),
  businessSha256: createHash('sha256').update(readFileSync(join(resolve(host, '..'), 'MystiaStewardCompanion.Business.dll'))).digest('hex'),
  nativeRvas: ['0x4C36B0', '0x4CE1C0', '0x75D310'], mappingSource: '真实Addressables四模式映射及明确构造的非线性回归映射；不等同运行中可能被配置覆盖的闭包',
  assetCatalogSha256: asset.catalogSha256,
  boundary: '独立Native控制流模型对照，不是Unity/IL2CPP注入或真实游戏结算验收；不含后置Buff/厨具/事件改判。' };
writeFileSync(join(evidence, `native-oracle-${outputName}.json`), JSON.stringify(report, null, 2) + '\n');
if (outputName === 'final') writeFileSync(join(evidence, 'native-oracle.json'), JSON.stringify(report, null, 2) + '\n');
console.log(JSON.stringify(report));
