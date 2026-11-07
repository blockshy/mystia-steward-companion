import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { resolve, join } from 'node:path';
import { fileURLToPath } from 'node:url';

// 独立模型依据 Sellable.get_Tags(0x689EF0)、GetPopTag(0x6885D0) 及两个捕获 sourceTag
// 的 Contains 谓词(0x6981E0/0x698230)。不是从 C# 输出反推期望；不声称模拟运行时事件改判。
const unique = values => [...new Set(values.map(x => x.trim()).filter(Boolean))];
const defaults = [['肉', '素'], ['重油', '清淡'], ['饱腹', '下酒'], ['大份', '小巧'], ['灼热', '凉爽']];
function priority(raw, rules) {
  const active = new Set(unique(raw)); const suppressed = new Set();
  for (const rule of rules?.length ? rules.map(x => x.tags) : defaults) {
    const found = rule.filter(x => active.has(x));
    for (const tag of found.slice(1)) if (tag !== found[0]) { active.delete(tag); suppressed.add(tag); }
  }
  return { activeTags: [...active], suppressedTags: [...suppressed] };
}

/** 完整列表模式的两次 Any 都读取添加标记前的同一来源集合，不能发生 marker 级联。 */
function appendNative(result, likes, hates) {
  const source = new Set(result.activeTags); const active = new Set(source);
  if (likes.some(tag => source.has(tag))) active.add('流行喜爱');
  if (hates.some(tag => source.has(tag))) active.add('流行厌恶');
  return { activeTags: [...active], suppressedTags: result.suppressedTags };
}

export function expectedFoodTags(input) {
  const recipe = input.recipe, extras = input.extraIngredients ?? [];
  const raw = [...recipe.positiveTags];
  if (!raw.includes('不可加价')) {
    if (recipe.price < 20) raw.push('实惠');
    if (recipe.price > 60) raw.push('昂贵');
  }
  if (recipe.ingredients.length + extras.length >= 5) raw.push('大份');
  raw.push(...extras.flatMap(x => x.tags));
  const result = priority(raw, input.tagPriorityRules);
  if (input.popularityTagsAvailable === true)
    return appendNative(result, input.popularFoodTags, input.popularHateFoodTags);
  // 旧无capability输入明确保留历史scalar协议；这里用于兼容断言，不将其宣称为完整原生列表。
  const active = new Set(result.activeTags);
  if (input.famousShopEnabled && active.has('招牌') || active.has(input.popularFoodTag)) active.add('流行喜爱');
  if (active.has(input.popularHateFoodTag)) active.add('流行厌恶');
  return { activeTags: [...active], suppressedTags: result.suppressedTags };
}

export function expectedBeverageTags(input) {
  // 原生酒水分支没有 SolveTagPriority；比较标签集合，不把原生整数ID展示排序与中文UI顺序混同。
  if (input.popularityTagsAvailable === true)
    return appendNative({ activeTags: unique(input.beverage.tags), suppressedTags: [] }, input.popularBeverageTags, input.popularHateBeverageTags);
  return priority(input.beverage.tags, input.tagPriorityRules);
}

/** 全部值来自真实标签词表，但这些组合是可重复构造状态，不冒充已采集的当前流行集合。 */
export const dynamicContexts = [
  { popularFoodTags: [], popularHateFoodTags: [], popularBeverageTags: [], popularHateBeverageTags: [] },
  { popularFoodTags: ['肉', '水产'], popularHateFoodTags: ['甜', '清淡'], popularBeverageTags: ['高酒精', '可加冰'], popularHateBeverageTags: ['苦', '气泡'] },
  { popularFoodTags: ['肉', '甜'], popularHateFoodTags: ['肉', '甜'], popularBeverageTags: ['高酒精', '苦'], popularHateBeverageTags: ['高酒精', '苦'] },
  { popularFoodTags: ['审计未命中', '肉'], popularHateFoodTags: ['审计未命中', '甜'], popularBeverageTags: ['审计未命中', '可加冰'], popularHateBeverageTags: ['审计未命中', '苦'] },
  { popularFoodTags: ['招牌'], popularHateFoodTags: ['大份', '昂贵'], popularBeverageTags: ['直饮', '高酒精'], popularHateBeverageTags: ['低酒精', '甘'] },
  { popularFoodTags: ['肉', '肉'], popularHateFoodTags: ['素', '素'], popularBeverageTags: ['可加冰', '可加冰'], popularHateBeverageTags: ['苦', '苦'] },
  { popularFoodTags: ['肉'], popularHateFoodTags: ['流行喜爱'], popularBeverageTags: ['高酒精'], popularHateBeverageTags: ['流行喜爱'] },
  { popularFoodTags: ['流行厌恶'], popularHateFoodTags: ['肉'], popularBeverageTags: ['流行厌恶'], popularHateBeverageTags: ['高酒精'] },
].map(value => ({ popularityTagsAvailable: true, popularFoodTag: '肉', popularHateFoodTag: '甜', famousShopEnabled: true, ...value }));

function normalized(result) {
  return { activeTags: [...new Set(result.activeTags)].sort(), suppressedTags: [...new Set(result.suppressedTags)].sort() };
}

async function main() {
  const [evidenceArg, hostArg] = process.argv.slice(2); const evidence = resolve(evidenceArg), host = resolve(hostArg);
  const data = JSON.parse(readFileSync(join(evidence, 'normalized-catalog.json'), 'utf8'));
  const cases = [], expected = [], coverage = {};
  function add(operation, args, value, category, compareSets = true) {
    cases.push({ operation, args }); expected.push({ value, compareSets }); coverage[category] = (coverage[category] ?? 0) + 1;
  }
  for (const recipe of data.recipes) for (const context of dynamicContexts) {
    const args = { recipe, extraIngredients: [], ...context };
    add('food-tags', args, expectedFoodTags(args), 'real-recipes-complete-popularity');
  }
  for (const beverage of data.beverages) for (const context of dynamicContexts) {
    const args = { beverage, ...context };
    add('beverage-tags', args, expectedBeverageTags(args), 'real-beverages-complete-popularity');
  }
  // 构造边界专门区分：食品压制后再判流行、酒水不做食品压制、已有标记被压制后重新追加，
  // 以及同一来源同时命中喜爱/厌恶。普通真实目录不一定自然出现这些最小反例。
  for (const tags of [['肉', '素'], ['肉', '流行喜爱'], ['肉', '流行厌恶'], ['招牌'], ['高酒精', '低酒精']])
    for (const context of dynamicContexts) for (const tagPriorityRules of [undefined, [{ tags: ['肉', '素', '流行喜爱'] }], [{ tags: ['高酒精', '低酒精'] }]]) {
      const recipe = { positiveTags: tags, price: 20, ingredients: [] };
      const food = { recipe, extraIngredients: [], ...context, tagPriorityRules };
      const beverage = { beverage: { tags }, ...context, tagPriorityRules };
      add('food-tags', food, expectedFoodTags(food), 'native-ordering-food');
      add('beverage-tags', beverage, expectedBeverageTags(beverage), 'native-ordering-beverage');
    }
  for (const popularityTagsAvailable of [undefined, null]) for (const famousShopEnabled of [false, true]) {
    const food = { recipe: { positiveTags: ['招牌', '肉', '素'], price: 20, ingredients: [] }, extraIngredients: [],
      popularityTagsAvailable, popularFoodTag: '肉', popularHateFoodTag: '素', famousShopEnabled };
    add('food-tags', food, expectedFoodTags(food), 'legacy-scalar-compatibility');
    const beverage = { beverage: { tags: ['肉', '素'] }, popularityTagsAvailable };
    add('beverage-tags', beverage, expectedBeverageTags(beverage), 'legacy-scalar-compatibility');
  }
  const context = { availableRecipeIds: data.recipes.map(x => x.id), availableIngredientIds: data.ingredients.map(x => x.id),
    availableBeverageIds: data.beverages.map(x => x.id), ownedIngredientQty: Object.fromEntries(data.ingredients.map(x => [x.id, 20])),
    ownedBeverageQty: Object.fromEntries(data.beverages.map(x => [x.id, 20])), filterMissingCookers: false,
    placedCookerTypeIds: [1, 2, 3, 4, 5], ...dynamicContexts[0] };
  const demand = { customer: data.rareCustomerProfiles[0], requiredFoodTag: data.recipes[0].positiveTags[0], requiredBeverageTag: data.beverages[0].tags[0] };
  const smallData = { ...data, recipes: data.recipes.slice(0, 1), beverages: data.beverages.slice(0, 1) };
  add('candidate-presence', { data: smallData, demand, context }, { food: true, beverage: true }, 'valid-empty-popularity-control', false);
  const invalidContexts = [{ ...context, popularityTagsAvailable: false }];
  for (const value of [0, 1, 'true', {}, []]) invalidContexts.push({ ...context, popularityTagsAvailable: value });
  for (const field of ['popularFoodTags', 'popularHateFoodTags', 'popularBeverageTags', 'popularHateBeverageTags']) {
    const absent = { ...context }; delete absent[field]; invalidContexts.push(absent);
    for (const value of [null, '肉', {}, [1], ['肉', null], [''], ['肉', ' ']]) invalidContexts.push({ ...context, [field]: value });
  }
  for (const invalid of invalidContexts) for (const operation of ['food-candidates', 'beverage-candidates'])
    add(operation, { data: smallData, demand, context: invalid }, [], 'unavailable-or-corrupt-popularity', false);

  let checked = 0;
  for (let offset = 0; offset < cases.length; offset += 300) {
    const batch = cases.slice(offset, offset + 300);
    const run = spawnSync('dotnet', [host], { input: JSON.stringify({ operation: 'oracle-batch', args: { cases: batch } }) + '\n',
      encoding: 'utf8', windowsHide: true, maxBuffer: 32 * 1024 * 1024, timeout: 60000 });
    assert.equal(run.status, 0, run.stderr || run.error?.message); const response = JSON.parse(run.stdout); assert.equal(response.ok, true, response.error);
    assert.equal(response.result.length, batch.length);
    for (let index = 0; index < batch.length; index++) {
      const target = expected[offset + index], actual = response.result[index];
      assert.deepStrictEqual(target.compareSets ? normalized(actual) : actual, target.compareSets ? normalized(target.value) : target.value,
        `动态原生oracle案例${offset + index} ${JSON.stringify(batch[index])}`); checked++;
    }
  }
  const report = { checked, coverage, businessSha256: createHash('sha256').update(readFileSync(join(resolve(host, '..'), 'MystiaStewardCompanion.Business.dll'))).digest('hex'),
    nativeRvas: ['0x689EF0', '0x6885D0', '0x6981E0', '0x698230', '0x630000', '0x62FF00'],
    boundary: '目录真实，流行集合为明确构造输入；按标签集合验证原生语义，不比较原生整数ID的展示排序；不含未投影的逐物品AdditiveTags/事件修改。' };
  writeFileSync(join(evidence, 'dynamic-native-oracle.json'), JSON.stringify(report, null, 2) + '\n'); console.log(JSON.stringify(report));
}

if (process.argv[1] && resolve(process.argv[1]) === fileURLToPath(import.meta.url)) await main();
