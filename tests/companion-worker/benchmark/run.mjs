import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createInterface } from 'node:readline';
import { readFileSync, writeFileSync, mkdirSync, existsSync } from 'node:fs';
import { resolve, join, dirname } from 'node:path';
import { createHash } from 'node:crypto';
import { gzipSync } from 'node:zlib';

const [inputsArg, baselineArg, currentArg, outputArg, dotnet = 'dotnet', trialsArg = '3'] = process.argv.slice(2);
assert.ok(outputArg); const output = resolve(outputArg), trials = Number(trialsArg);
assert.ok(Number.isInteger(trials) && trials > 0 && trials <= 3);
assert.ok(!existsSync(output), '不覆盖此前证据'); mkdirSync(output, { recursive: true });
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const hash = bytes => createHash('sha256').update(bytes).digest('hex');
const save = (name, value) => writeFileSync(join(output, name), JSON.stringify(value, null, 2) + '\n');
const scenarios = read(inputsArg), implementations = [{ name: 'baseline', path: resolve(baselineArg) }, { name: 'current', path: resolve(currentArg) }];
save('identity.json', implementations.map(item => ({ ...item, hostSha256: hash(readFileSync(item.path)),
  businessSha256: hash(readFileSync(join(dirname(item.path), 'MystiaStewardCompanion.Business.dll'))),
  workerSha256: item.name === 'current' ? hash(readFileSync(join(dirname(item.path), 'worker/MystiaStewardCompanion.WorkerHost.dll'))) : null })));
class Host {
  constructor(path, state) {
    this.pending = null; this.errors = '';
    this.process = spawn(dotnet, [path, state], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', chunk => { this.errors = (this.errors + chunk).slice(-8192); });
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending; if (!pending) return; this.pending = null; clearTimeout(pending.timer);
      try { const response = JSON.parse(line); assert.equal(response.ok, true, response.error); pending.resolve(response); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => this.fail(error));
    this.process.on('exit', code => this.fail(new Error(`宿主退出${code}: ${this.errors}`)));
  }
  fail(error) { if (this.pending) { clearTimeout(this.pending.timer); this.pending.reject(error); this.pending = null; } }
  call(input) {
    assert.equal(this.pending, null);
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.process.kill(); this.fail(new Error('宿主超过120秒')); }, 120000);
      this.pending = { resolve, reject, timer }; this.process.stdin.write(JSON.stringify(input) + '\n');
    });
  }
  async close() { if (this.process.exitCode != null) return; const done = new Promise(resolve => this.process.once('exit', resolve)); this.process.stdin.end(); await done; }
}
const measurements = [], outputs = new Map(), started = Date.now();
try {
  for (let trial = 0; trial < trials; trial++) for (const scenario of scenarios) {
    // 每个版本独占一次全新父进程/子进程，下一版本只能在前一个已退出后开始。
    for (const implementation of trial % 2 ? [...implementations].reverse() : implementations) {
      const prefix = `${trial}-${scenario.name}-${implementation.name}`;
      const host = new Host(implementation.path, join(output, 'state', prefix));
      try {
        for (const temperature of ['cold', 'hot', 'beverage99-to98']) {
          const input = structuredClone(scenario.input);
          if (temperature === 'hot') input.keepInput = true;
          if (temperature === 'beverage99-to98') {
            for (const id of Object.keys(input.snapshot.recommendationState.ownedBeverageQty)) input.snapshot.recommendationState.ownedBeverageQty[id] = 98;
            input.snapshot.snapshotSignature = scenario.name + '-beverage99-to98';
          }
          const result = await host.call(input), body = JSON.parse(result.body);
          const filename = `${prefix}-${temperature}.json.gz`;
          writeFileSync(join(output, filename), gzipSync(result.body));
          assert.equal(body.isCurrent, true, '真实宿主未发布当前正文'); assert.equal(body.error, null);
          // 注册表ID是隔离目录创建的随机传输作用域，不参与业务选择。完整原件仍保留。
          // calculationMs在探针中固定0，协调器时钟固定递增，除此之外不忽略正文任何字段。
          const comparison = structuredClone(body);
          if (comparison.sourceContext?.authority?.registryId !== undefined) comparison.sourceContext.authority.registryId = '<isolated-registry>';
          const comparisonKey = `${trial}-${scenario.name}-${temperature}`;
          const previous = outputs.get(comparisonKey);
          if (previous) { assert.deepEqual(comparison, previous, `${comparisonKey}公开完整正文不一致`); outputs.delete(comparisonKey); }
          else outputs.set(comparisonKey, comparison);
          measurements.push({ implementation: implementation.name, trial, scenario: scenario.name, temperature,
            inputSha256: hash(JSON.stringify(input)), outputSha256: hash(result.body), comparisonSha256: hash(JSON.stringify(comparison)),
            file: filename, ...result.metrics });
          save('measurements.json', measurements);
        }
      } finally { await host.close(); }
    }
    console.log(JSON.stringify({ trial: trial + 1, scenario: scenario.name, calls: measurements.length }));
  }
  const median = values => [...values].sort((a, b) => a - b)[Math.floor(values.length / 2)];
  const summary = scenarios.flatMap(scenario => ['cold', 'hot', 'beverage99-to98'].map(temperature => ({
    scenario: scenario.name, temperature, ...Object.fromEntries(implementations.map(implementation => {
      const rows = measurements.filter(row => row.scenario === scenario.name && row.temperature === temperature && row.implementation === implementation.name);
      assert.equal(rows.length, trials);
      return [implementation.name, Object.fromEntries(['parentAllocatedBytes', 'parentElapsedMs', 'parentCpuMs', 'parentGc0', 'parentGc1', 'parentGc2', 'httpBytes'].map(key => [key, median(rows.map(row => row[key]))]))];
    })),
  })));
  save('complete.json', { trials, calls: measurements.length, wallMs: Date.now() - started, summary,
    boundary: '同机串行独立真实宿主；当前启动正式self-contained子进程。父总分配含IPC线程，worker单列，GC计数不是暂停时长。UI仅纯值发布/关闭态Focus边界，未执行Unity/网络/原生动作，不等于FPS。' });
} catch (error) { save('failure.json', { calls: measurements.length, error: error.stack }); throw error; }
