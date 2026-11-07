import assert from 'node:assert/strict';
import { readFileSync, writeFileSync } from 'node:fs';
import { gunzipSync } from 'node:zlib';
import { resolve, join } from 'node:path';
import { expectedFoodTags, expectedBeverageTags } from './dynamic-native-oracle.mjs';
import { nativeEvaluation } from '../recommendation-pair-search/native-ranking-reference.mjs';

// 对完整订单入口的实际方案再次独立推导有效标签，防止“纯函数正确，但调用路径漏传列表”通过。
// 画像与原生偏好来自增强目录，动态集合来自明确构造fixture，绝不使用返回结果反推期望集合。
const [evidenceArg, folder = 'verified-dynamic'] = process.argv.slice(2); const evidence = resolve(evidenceArg);
const cases = JSON.parse(readFileSync(join(evidence, 'dynamic.json'), 'utf8'));
const metrics = JSON.parse(readFileSync(join(evidence, folder, 'metrics.json'), 'utf8'));
const complete = JSON.parse(readFileSync(join(evidence, folder, 'complete.json'), 'utf8'));
assert.equal(metrics.length, cases.length); assert.equal(complete.completed, cases.length);
const set = values => [...new Set(values)].sort();
let plansChecked = 0, unavailableCases = 0, ordersChecked = 0;
for (const measurement of metrics) {
  const fixture = cases[measurement.index]; const runtime = fixture.patch.runtime;
  const result = JSON.parse(gunzipSync(readFileSync(join(evidence, folder, `${measurement.index.toString().padStart(4, '0')}.json.gz`))));
  const plans = result.recommendations.flatMap(x => x.executionPlans);
  if (['unavailable', 'corrupt', 'missing'].some(x => fixture.label === `complete-dynamic-${x}`)) {
    assert.equal(plans.length, 0, `${fixture.label}损坏动态规则仍提供执行方案`);
    assert.ok(result.recommendationIssues?.length || result.recommendations.some(x => x.blockedMessages?.length || x.blockedDiagnostic),
      `${fixture.label}规则不可用却没有提供阻断诊断`);
    unavailableCases++; continue;
  }
  assert.equal(result.recommendations.length, 1, `${fixture.label}丢失订单投影`);
  assert.ok(plans.length > 0, `${fixture.label}有效完整目录意外无解`);
  for (const row of result.recommendations) {
    const profile = fixture.patch.data.rareCustomerProfiles.find(x => x.id === row.customer.id); assert.ok(profile);
    for (const field of ['positiveTags', 'negativeTags', 'beverageTags', 'beverageNegativeTags'])
      assert.deepStrictEqual(row.customer[field] ?? [], profile[field] ?? [], `${fixture.label}订单丢失${field}`);
    const previous = new Map();
    for (const plan of row.executionPlans) {
      const food = expectedFoodTags({ ...runtime, recipe: plan.food.recipe, extraIngredients: plan.food.extraIngredients,
        tagPriorityRules: runtime.tagPriorityRules ?? fixture.patch.data.tagPriorityRules });
      const beverage = expectedBeverageTags({ ...runtime, beverage: plan.beverage.beverage,
        tagPriorityRules: runtime.tagPriorityRules ?? fixture.patch.data.tagPriorityRules });
      assert.deepStrictEqual(set(plan.food.activeTags), set(food.activeTags), `${fixture.label}料理有效标签不符原生时序`);
      assert.deepStrictEqual(set(plan.food.suppressedTags), set(food.suppressedTags), `${fixture.label}料理压制说明不完整`);
      assert.deepStrictEqual(set(plan.beverage.activeTags), set(beverage.activeTags), `${fixture.label}酒水动态标签遗漏或被误压制`);
      for (const field of ['positiveTags', 'negativeTags', 'beverageTags', 'beverageNegativeTags'])
        assert.deepStrictEqual(plan.demand.customer[field] ?? [], profile[field] ?? [], `${fixture.label}方案需求丢失${field}`);
      const grade = nativeEvaluation(plan).evaluation, prefix = `${plan.bucket}|${plan.warnings.length}`;
      assert.ok(grade <= (previous.get(prefix) ?? Infinity), `${fixture.label}同前缀中较低原生评价排在前方`);
      previous.set(prefix, grade); plansChecked++;
    }
    ordersChecked++;
  }
}
const report = { scenarios: metrics.length, ordersChecked, plansChecked, unavailableCases, businessSha256: complete.businessSha256,
  boundary: '完整真实目录与资产画像；动态集合为构造状态。独立推导每个返回方案有效标签、评分优先级及缺规则拒绝，不声称实机结算。' };
writeFileSync(join(evidence, `${folder}-verification.json`), JSON.stringify(report, null, 2) + '\n'); console.log(JSON.stringify(report));
