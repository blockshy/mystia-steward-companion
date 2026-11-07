import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { readFileSync, writeFileSync, mkdirSync, existsSync, copyFileSync } from 'node:fs';
import { join, resolve, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { gunzipSync } from 'node:zlib';
import { createHash } from 'node:crypto';

// 使用已冻结的最新普通经营需求，两种负载分别在独立进程内按同一状态序列求解。
// 三轮交替旧新顺序、全程串行；调用前应停止其它构建/性能测试，不把这些数值当FPS。
const [evidenceArg, oldArg, newArg, outputArg] = process.argv.slice(2);
assert.ok(outputArg, '用法：benchmark-arrivals.mjs <已生成arrival套件的目录> <旧宿主> <新宿主> <新输出目录>');
const source = resolve(evidenceArg), output = resolve(outputArg);
assert.ok(!existsSync(output), '拒绝覆盖既有基准');
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const cases = read(join(source, 'arrival.json'));
const get = label => structuredClone(cases.find(row => row.label === label) ?? assert.fail(`缺少${label}`));
const single = structuredClone(cases.find(row => row.label.startsWith('arrival-R-')));
assert.ok(single); const eight = get('arrival-eight-cold');
mkdirSync(output, { recursive: true });
copyFileSync(join(source, 'normalized-catalog.json'), join(output, 'normalized-catalog.json'));
const save = (name, value) => writeFileSync(join(output, name), JSON.stringify(value, null, 2) + '\n');
const hash = file => createHash('sha256').update(readFileSync(file)).digest('hex');
const hosts = [['baseline', resolve(oldArg)], ['current', resolve(newArg)]];
const identities = hosts.map(([name, host]) => ({ name, host, businessSha256: hash(join(dirname(host), 'MystiaStewardCompanion.Business.dll')) }));
assert.notEqual(identities[0].businessSha256, identities[1].businessSha256, '旧新不能引用同一程序集');
save('identity.json', identities);
const states = ['cold', 'hot', 'beverage99-to98', 'ingredient99-to98', 'new-identities', 'budget-30'];
for (const [kind, seed] of [['single', single], ['eight', eight]]) {
  const suite = states.map(state => {
    const fixture = structuredClone(seed); fixture.label = `${kind}-${state}`;
    const input = fixture.patch;
    if (state === 'beverage99-to98') for (const id of Object.keys(input.runtime.ownedBeverageQty)) input.runtime.ownedBeverageQty[id] = 98;
    if (state === 'ingredient99-to98') for (const id of Object.keys(input.runtime.ownedIngredientQty)) input.runtime.ownedIngredientQty[id] = 98;
    if (state === 'new-identities') for (const order of input.orders) {
      order.traceId += '-next'; order.orderKey += '-next'; order.orderLifecycleSequence += 100;
    }
    if (state === 'budget-30') for (const order of input.orders) order.fund = 30;
    return fixture;
  });
  save(`${kind}.json`, suite);
}
const measurements = [], references = new Map();
const audit = join(dirname(fileURLToPath(import.meta.url)), 'audit.mjs');
try {
  for (let trial = 0; trial < 3; trial++) for (const kind of ['single', 'eight']) {
    for (const [implementation, host] of trial % 2 ? [...hosts].reverse() : hosts) {
      const runName = `${implementation}-${kind}-${trial}`;
      const run = spawnSync(process.execPath, [audit, 'run', output, host, runName, kind], { encoding: 'utf8', windowsHide: true });
      if (run.error) throw run.error;
      assert.equal(run.status, 0, run.stderr || run.stdout);
      const completed = read(join(output, runName, 'complete.json')); assert.equal(completed.completed, states.length);
      const metrics = read(join(output, runName, 'metrics.json'));
      for (const [index, metric] of metrics.entries()) {
        const result = JSON.parse(gunzipSync(readFileSync(join(output, runName, `${String(index).padStart(4, '0')}.json.gz`))));
        const reference = references.get(metric.label);
        if (reference) {
          assert.equal(metric.inputSha256, reference.inputSha256, `${metric.label}: 输入变化`);
          assert.deepStrictEqual(result, reference.result, `${metric.label}: 输出变化`);
        } else references.set(metric.label, { inputSha256: metric.inputSha256, result });
        measurements.push({ implementation, kind, trial, state: states[index], ...metric });
      }
      save('measurements.json', measurements);
      console.log(JSON.stringify({ run: runName, completed: measurements.length }));
    }
  }
  const stats = numbers => {
    const sorted = [...numbers].sort((a, b) => a - b);
    return { median: sorted[1], min: sorted[0], max: sorted[2] };
  };
  const summary = [];
  for (const kind of ['single', 'eight']) for (const state of states) {
    const row = { kind, state };
    for (const [implementation] of hosts) {
      const values = measurements.filter(item => item.kind === kind && item.state === state && item.implementation === implementation);
      assert.equal(values.length, 3);
      row[implementation] = { milliseconds: stats(values.map(item => item.elapsedMs)), allocatedMiB: stats(values.map(item => item.allocatedBytes / 1048576)) };
    }
    summary.push(row);
  }
  save('complete.json', { passed: true, measurements: measurements.length, identities, summary,
    boundary: '完整真实目录与日志需求；库存/预算/同时在场为构造。求解阶段墙钟和线程累计分配，非实机帧率或GC暂停。' });
} catch (error) {
  save('failed.json', { message: error.stack, completed: measurements.length }); throw error;
}
