import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync, existsSync } from 'node:fs';
import { resolve, join, dirname } from 'node:path';
import { createInterface } from 'node:readline';
import { gzipSync, gunzipSync } from 'node:zlib';

// 本入口只读取明确指定的离线目录和已冻结结果。JSONL宿主必须经真实标准管道调用WorkerHost，
// 不允许在这里调用旧引擎求解代替子进程，也不访问游戏、用户配置或网络。
const [evidenceArg, bridgeArg, workerArg, outputArg, suitesArg = 'fixtures,extra,arrival', dotnet = 'dotnet'] = process.argv.slice(2);
assert.ok(evidenceArg && bridgeArg && workerArg && outputArg,
  '用法：node full-catalog.mjs <基线目录> <CompanionWorkerSmoke.dll> <WorkerHost.dll> <新输出目录> [fixtures,extra,arrival] [dotnet路径]');
const evidence = resolve(evidenceArg), bridge = resolve(bridgeArg), worker = resolve(workerArg), output = resolve(outputArg);
const read = path => JSON.parse(readFileSync(path, 'utf8').replace(/^\uFEFF/, ''));
const save = (path, value) => writeFileSync(path, JSON.stringify(value, null, 2) + '\n');
const hash = value => createHash('sha256').update(value).digest('hex');
const clone = value => structuredClone(value);
assert.ok(!existsSync(output), '输出目录已存在；不能覆盖任何中间失败或基线证据。');
mkdirSync(output, { recursive: true });

// 只复用旧审计器的纯输入构造定义，不import其顶层命令，更不改动旧入口。抽取边界固定且
// 启动任何计算前逐项核对本轮基线inputSha256，旧构造函数变化或套件错配立即失败。
const source = readFileSync(new URL('../recommendation-full-catalog/audit.mjs', import.meta.url), 'utf8');
const supportStart = source.indexOf('const cookerNames = '), supportEnd = source.indexOf('function fixtures(data)');
const inputStart = source.indexOf('function inputFor(fixture, data)'), inputEnd = source.indexOf('/** 补充无普通到店地点', inputStart);
assert.ok(supportStart >= 0 && supportEnd > supportStart && inputStart > supportEnd && inputEnd > inputStart);
const inputFor = new Function('clone', `${source.slice(supportStart, supportEnd)}\n${source.slice(inputStart, inputEnd)}\nreturn inputFor;`)(clone);
const data = read(join(evidence, 'normalized-catalog.json')), catalog = read(join(evidence, 'runtime-data.json'));
const suites = suitesArg.split(',').map(name => {
  assert.match(name, /^[a-z0-9-]+$/);
  const cases = read(join(evidence, `${name}.json`));
  const baseline = read(join(evidence, `baseline-${name}`, 'metrics.json'));
  const complete = read(join(evidence, `baseline-${name}`, 'complete.json'));
  assert.equal(complete.completed, cases.length); assert.equal(baseline.length, cases.length);
  const inputs = cases.map((fixture, index) => {
    const args = inputFor(fixture, data);
    assert.equal(fixture.label, baseline[index].label);
    assert.equal(hash(JSON.stringify(args)), baseline[index].inputSha256, `${name}/${fixture.label}并非冻结基线输入`);
    // 目前三套只使用相同原始目录。禁止为传输方便倒造raw目录或丢掉额外原生画像。
    assert.deepEqual(args.data, data, `${name}/${fixture.label}需要提供其对应原始目录`);
    return args;
  });
  return { name, cases, baseline, inputs };
});
const managedWorker = worker.replace(/\.exe$/i, '.dll');
const identity = { bridge, worker, bridgeSha256: hash(readFileSync(bridge)), workerSha256: hash(readFileSync(managedWorker)),
  executableSha256: worker === managedWorker ? null : hash(readFileSync(worker)),
  businessSha256: hash(readFileSync(join(dirname(worker), 'MystiaStewardCompanion.Business.dll'))),
  clientSha256: hash(readFileSync(join(dirname(bridge), 'MystiaStewardCompanion.Worker.dll'))),
  catalogSha256: hash(readFileSync(join(evidence, 'runtime-data.json'))), fixtureSupportSha256: hash(source) };
save(join(output, 'identity.json'), identity);

class Host {
  constructor() {
    this.pending = null; this.errors = '';
    this.process = spawn(dotnet, [bridge, '--jsonl', worker, dotnet], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
    this.process.stderr.on('data', text => { this.errors = (this.errors + text).slice(-16384); });
    createInterface({ input: this.process.stdout }).on('line', line => {
      const pending = this.pending; if (!pending) return; this.pending = null; clearTimeout(pending.timer);
      try { const result = JSON.parse(line); assert.equal(result.ok, true, result.error); pending.resolve(result); }
      catch (error) { pending.reject(error); }
    });
    this.process.on('error', error => this.fail(error));
    this.process.on('exit', code => this.fail(new Error(`真实子进程审计桥提前结束${code}: ${this.errors}`)));
  }
  fail(error) { if (this.pending) { clearTimeout(this.pending.timer); this.pending.reject(error); this.pending = null; } }
  call(request) {
    assert.equal(this.pending, null, '本入口禁止并发计算');
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => { this.process.kill(); this.fail(new Error('场景超过五分钟，停止并保全证据')); }, 300_000);
      this.pending = { resolve, reject, timer }; this.process.stdin.write(JSON.stringify(request) + '\n');
    });
  }
  async close() {
    if (this.process.exitCode != null) return;
    const done = new Promise(resolve => this.process.once('exit', resolve)); this.process.stdin.end(); await done;
  }
}

function requestFor(fixture, args) {
  if (fixture.operation === 'page') return { operation: 'page', catalog, snapshot: args.snapshot,
    preferences: args.preferences, favorites: args.favorites, customRecipes: args.customRecipes, intent: args.query };
  // dataSignature是旧缓存提示，并非业务读取字段；新目录组件使用独立版本。等待条不参与生产
  // BuildOrderInput，下面保留原输入，若任一完整结果因此不同，严格比较仍失败而非静默剔字段。
  return { operation: 'orders', catalog, snapshot: {
    nightBusiness: { orders: args.orders, activeRareGuests: args.activeRareGuests },
    normalBusiness: { orders: args.normalOrders }, recommendationState: args.runtime, specialBusiness: args.specialBusiness,
  }, preferences: args.preferences, favorites: args.favorites, customRecipes: args.customRecipes,
  rejectedRecipeKeys: args.specialBusinessRejectedRecipeKeys };
}

const reports = [], started = Date.now();
for (const suite of suites) {
  const directory = join(output, suite.name); mkdirSync(directory); const metrics = [], host = new Host();
  try {
    for (const [index, fixture] of suite.cases.entries()) {
      const args = suite.inputs[index], request = requestFor(fixture, args), response = await host.call(request);
      const text = JSON.stringify(response.result), filename = `${String(index).padStart(4, '0')}.json.gz`;
      // 比较前先落新完整结果，失败也保留所有数组、字段、数值和顺序，方便复核具体差异。
      writeFileSync(join(directory, filename), gzipSync(text));
      const before = JSON.parse(gunzipSync(readFileSync(join(evidence, `baseline-${suite.name}`, filename))));
      const { result, summary, ...measurement } = response;
      const entry = { index, label: fixture.label, operation: fixture.operation,
        inputSha256: hash(JSON.stringify(args)), transportInputSha256: hash(JSON.stringify(request)),
        outputSha256: hash(text), baselineOutputSha256: suite.baseline[index].outputSha256, ...measurement };
      metrics.push(entry); save(join(directory, 'metrics.json'), metrics);
      assert.deepEqual(result, before, `${suite.name}/${fixture.label}完整JSON变化`);
      assert.equal(entry.outputSha256, entry.baselineOutputSha256, `${suite.name}/${fixture.label}字段/数组次序或数字编码变化`);
      if (fixture.operation !== 'page') {
        assert.deepEqual(summary.normalExecutionTargets, result.normalExecutionTargets, '执行目标必须来自同一完整结果');
        assert.equal(summary.recommendations.length, result.recommendations.length);
        for (let row = 0; row < summary.recommendations.length; row++) {
          assert.deepEqual(summary.recommendations[row].order, result.recommendations[row].order);
          assert.deepEqual(summary.recommendations[row].executionPlans, result.recommendations[row].executionPlans.slice(0, 1));
        }
      }
      assert.ok(response.worker.processId > 0 && response.worker.cacheEntries <= 32 && response.worker.cacheRetainedBytes <= 32 * 1024 * 1024);
      if (index % 5 === 0 || index === suite.cases.length - 1)
        console.log(JSON.stringify({ suite: suite.name, completed: index + 1, total: suite.cases.length, label: fixture.label }));
    }
    const report = { suite: suite.name, total: metrics.length, strictIdentical: metrics.length,
      pages: metrics.filter(x => x.operation === 'page').length, workerPids: [...new Set(metrics.map(x => x.worker.processId))] };
    reports.push(report); save(join(directory, 'complete.json'), report);
  } catch (error) {
    save(join(directory, 'failure.json'), { completed: metrics.length, error: error.stack }); throw error;
  } finally { await host.close(); }
}
const report = { total: reports.reduce((sum, item) => sum + item.total, 0), reports, wallMs: Date.now() - started,
  boundary: '真实完整目录、冻结旧输入及完整旧结果，逐场景实际子进程严格比较；未排除任何结果字段。记录耗时仅定位，非串行性能结论或实机FPS。' };
save(join(output, 'complete.json'), report); console.log(JSON.stringify(report));
