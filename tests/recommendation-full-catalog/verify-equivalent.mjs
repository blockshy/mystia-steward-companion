import assert from 'node:assert/strict';
import { readFileSync, writeFileSync, existsSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { gunzipSync } from 'node:zlib';

// 纯性能改造不采用旧评分迁移时的差异豁免：全部完整结果、数组次序、诊断及当前订单
// 都必须严格相等。输入摘要与宿主完成标志也需一致，不能让两份空/中断运行冒充通过。
const [evidenceArg, beforeName, afterName, reportName = 'equivalence.json'] = process.argv.slice(2);
assert.ok(evidenceArg && beforeName && afterName);
const evidence = resolve(evidenceArg), before = join(evidence, beforeName), after = join(evidence, afterName);
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const oldComplete = read(join(before, 'complete.json')), newComplete = read(join(after, 'complete.json'));
const oldMetrics = read(join(before, 'metrics.json')), newMetrics = read(join(after, 'metrics.json'));
assert.ok(oldComplete.completed > 0); assert.equal(oldComplete.completed, oldComplete.total);
assert.equal(newComplete.completed, newComplete.total); assert.equal(oldComplete.total, newComplete.total);
assert.equal(oldMetrics.length, oldComplete.total); assert.equal(newMetrics.length, newComplete.total);
let plans = 0, nonemptyRows = 0;
for (let index = 0; index < oldMetrics.length; index++) {
  const oldMetric = oldMetrics[index], newMetric = newMetrics[index];
  assert.equal(oldMetric.label, newMetric.label); assert.equal(oldMetric.inputSha256, newMetric.inputSha256);
  const filename = `${String(index).padStart(4, '0')}.json.gz`;
  const oldResult = JSON.parse(gunzipSync(readFileSync(join(before, filename))));
  const newResult = JSON.parse(gunzipSync(readFileSync(join(after, filename))));
  assert.deepStrictEqual(newResult, oldResult, `${oldMetric.label}: 完整结果不一致`);
  for (const row of newResult.recommendations ?? []) {
    plans += row.executionPlans.length; if (row.executionPlans.length) nonemptyRows++;
  }
}
assert.ok(plans > 0, '套件必须包括实际非空方案');
const report = { passed: true, comparisons: oldMetrics.length, plans, nonemptyRows,
  beforeBusinessSha256: oldComplete.businessSha256, afterBusinessSha256: newComplete.businessSha256,
  boundary: '完整结果严格等价；本套耗时可能与构建并行，不作为正式性能结论。' };
const output = join(evidence, reportName); assert.ok(!existsSync(output), '拒绝覆盖历史报告');
writeFileSync(output, JSON.stringify(report, null, 2) + '\n'); console.log(JSON.stringify(report));
