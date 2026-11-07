import assert from 'node:assert/strict';
import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { resolve, join } from 'node:path';
import { gunzipSync } from 'node:zlib';
import { createHash } from 'node:crypto';

// 复用已经校验的真实完整目录及四类明确构造的经营输入，不从当前游戏或配置取数据。
// 此步骤只准备数据，不启动计算进程，因而可在构建期间执行。
const [taskArg, previousArg, outputArg] = process.argv.slice(2);
assert.ok(outputArg);
const task = resolve(taskArg), previous = resolve(previousArg), output = resolve(outputArg);
assert.ok(!existsSync(output)); mkdirSync(output, { recursive: true });
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const hash = data => createHash('sha256').update(data).digest('hex');
const data = read(join(task, 'catalog-correctness/normalized-catalog.json'));
const catalog = read(join(task, 'catalog-correctness/runtime-data.json'));
const arrival = read(join(task, 'catalog-correctness/arrival.json')).find(x => x.label === 'arrival-eight-cold').patch;
const sources = [
  ['ordinary-eight', { ...arrival, favorites: {}, customRecipes: {}, activeRareGuests: [] }, '本轮arrival-eight-cold'],
  ...[['phase1-eight', 'formal02-phase1/inputs.json.gz', 'cold'],
    ['phase2-eight', 'formal02-phase2/benchmark-inputs.json.gz', 'eight-cold'],
    ['phase3-shield', 'formal02-phase3/benchmark-inputs.json.gz', 'shield-cold']].map(([name, path, label]) => {
    const bytes = readFileSync(join(previous, path));
    const fixture = JSON.parse(gunzipSync(bytes)).find(x => x.label === label); assert.ok(fixture);
    assert.deepEqual(fixture.args.data, data, `${name}并非相同完整目录`);
    return [name, fixture.args, { path: join(previous, path), sha256: hash(bytes), label }];
  }),
];
function profile() {
  const flags = ['automationEnabled', 'gameUiEnabled', 'rareGuestParticipationModuleEnabled', 'autoRareOrderEnabled',
    'autoNormalOrderEnabled', 'autoNormalTakeBeverage', 'autoNormalStartCooking', 'autoNormalDeliverFood', 'autoNormalCompleteOrder',
    'autoNormalStopOnError', 'autoPrepCompleteOrder', 'autoPrepTakeBeverage', 'autoPrepStartCooking', 'autoPrepCollectCooking',
    'autoPrepRecipeFavoritesOnly', 'autoPrepBeverageFavoritesOnly', 'autoPrepStopOnError', 'filterMissingCookers',
    'missionRecipePriorityEnabled', 'pinFavoriteRecipeEnabled', 'pinFavoriteBeverageEnabled', 'rareGameUiPinningEnabled',
    'normalGameUiPinningEnabled', 'rareRecipeVariantEnabled', 'normalRecipeVariantEnabled', 'rareCookerHighlightEnabled',
    'normalCookerHighlightEnabled', 'rareSeatHighlightEnabled', 'normalSeatHighlightEnabled', 'rareOrderHighlightEnabled', 'normalOrderHighlightEnabled'];
  const value = Object.fromEntries(flags.map(key => [key, true]));
  for (const key of ['rareGuestParticipationModuleEnabled', 'autoPrepRecipeFavoritesOnly', 'autoPrepBeverageFavoritesOnly',
    'pinFavoriteRecipeEnabled', 'pinFavoriteBeverageEnabled']) value[key] = false;
  Object.assign(value, { rareGameUiEnabled: true, normalGameUiEnabled: true, autoRareConcurrency: 2, autoNormalConcurrency: 2,
    autoMaxStepRetries: 3, autoMaxRollbacks: 2, rareOrderHighlightPalette: ['#F2CA5C', '#EF856D', '#EF76AF'],
    normalOrderHighlightPalette: ['#5AA9E6', '#57C7B6', '#8B88E6'], managedRareGuestIds: [],
    rareGuestParticipationAutoResumeEnabled: false, rareGuestParticipationAutoResumeThresholdPercent: 30,
    rareGuestParticipationAutoResumePosition: 'tail', recommendationBudgetPolicy: 'block', recipeVariantLimitPerBase: 3,
    recommendationSortProfile: { preset: 'custom', objectives: ['foodPreference', 'beveragePreference', 'negativeRisk',
      'extraCount', 'resourcePressure', 'totalCost', 'profit', 'beverageStock'].map(key => ({ key, enabled: true, weight: 50,
      direction: ['negativeRisk', 'extraCount', 'resourcePressure', 'totalCost'].includes(key) ? 'asc' : 'desc' })) },
    recommendationExclusions: { excludedIngredientIds: [], excludedBeverageIds: [] } });
  return value;
}
const scenarios = sources.map(([name, args, provenance]) => {
  const snapshot = { automationSessionId: `pipeline-${name}`, nightBusinessGeneration: 1,
    nightBusinessLifecyclePhase: 'Active', nightBusinessAutomationAllowed: true, snapshotSignature: `${name}-cold`,
    nightBusiness: { orders: structuredClone(args.orders), activeRareGuests: args.activeRareGuests ?? [] },
    normalBusiness: { orders: structuredClone(args.normalOrders) }, recommendationState: structuredClone(args.runtime),
    specialBusiness: structuredClone(args.specialBusiness), automationEvents: [], automationCookingJobs: [] };
  // 明确转换为合法的离线追踪身份以让真实游戏辅助值投影运行，旧新两边使用同一份转换结果。
  for (const [index, row] of snapshot.nightBusiness.orders.entries()) row.traceId = `R-${index + 1}`;
  for (const [index, row] of snapshot.normalBusiness.orders.entries()) { row.traceId = `N-${index + 1}`; row.orderKey = `ptr:${(0x100 + index).toString(16)}`; }
  // 纯引擎接受{}作为空配置；真实文件存储需要其正式schema。此组无收藏/自定义方案，
  // 两侧明确使用有效空文档，不能通过跳过存储验证让错误夹具进入Capture测量。
  const input = { catalog, snapshot, profile: profile(), favorites: { version: 1, recipes: [], beverages: [] },
    customRecipes: { version: 2, enabled: false, activeMode: 'customer', modeRevision: 0, recipes: [] } };
  return { name, provenance, inputSha256: hash(JSON.stringify(input)), input };
});
writeFileSync(join(output, 'inputs.json'), JSON.stringify(scenarios, null, 2) + '\n');
console.log(JSON.stringify({ scenarios: scenarios.map(x => x.name), calls: 4 * 3 * 3 * 2, trials: 3,
  boundary: '完整真实目录；固定库存/阶段/身份/共享配置为显式离线构造，非同一实机帧回放。' }));
