import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { verifyWorkerRuntime, completeWorkerLicenses } from '../../scripts/worker-runtime.mjs';
import { workerRequiredFiles } from '../../scripts/package-manifest.mjs';

// 全部载荷是不可执行的人工字节，只验证发布门禁和许可来源；不启动worker、游戏或dotnet。
const repository = fileURLToPath(new URL('../..', import.meta.url));
const temporary = path.join(repository, 'temp'); mkdirSync(temporary, { recursive: true });
const root = mkdtempSync(path.join(temporary, 'worker-runtime-audit-'));
const worker = path.join(root, 'worker'); const plugin = path.join(root, 'plugin');
const natives = ['MystiaStewardCompanion.WorkerHost.exe','coreclr.dll','hostfxr.dll','hostpolicy.dll'];
const configFile = path.join(worker, 'MystiaStewardCompanion.WorkerHost.runtimeconfig.json');
const depsFile = path.join(worker, 'MystiaStewardCompanion.WorkerHost.deps.json');
let checks = 0;
function reset() {
  assert.equal(path.dirname(root), temporary); assert.match(path.basename(root), /^worker-runtime-audit-/u);
  rmSync(worker, {recursive:true,force:true}); mkdirSync(worker, {recursive:true}); mkdirSync(plugin, {recursive:true});
  for (const name of [...workerRequiredFiles, 'System.Text.Json.dll']) writeFileSync(path.join(worker, name), `fixture:${name}`);
  const pe = Buffer.alloc(128); pe.writeUInt16LE(0x5a4d, 0); pe.writeUInt32LE(64, 0x3c);
  pe.writeUInt32LE(0x4550, 64); pe.writeUInt16LE(0x8664, 68); pe.writeUInt16LE(0x20b, 88);
  for (const name of natives) writeFileSync(path.join(worker, name), pe);
  writeFileSync(configFile, JSON.stringify({runtimeOptions:{tfm:'net6.0',includedFrameworks:[{name:'Microsoft.NETCore.App',version:'6.0.36'}]}}));
  const target = '.NETCoreApp,Version=v6.0/win-x64';
  writeFileSync(depsFile, JSON.stringify({runtimeTarget:{name:target},targets:{[target]:{
    'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/6.0.36':{runtime:{'System.Private.CoreLib.dll':{},'System.Text.Json.dll':{}},native:{'coreclr.dll':{}}},
    'MystiaStewardCompanion.WorkerHost/1.0.0':{runtime:{'MystiaStewardCompanion.WorkerHost.dll':{}}},
  }}}));
  for (const name of ['MystiaStewardCompanion.Worker.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Contracts.dll'])
    writeFileSync(path.join(plugin, name), readFileSync(path.join(worker, name)));
}
function reject(label, damage) { reset(); damage(); assert.throws(()=>verifyWorkerRuntime(worker,plugin), undefined, label); checks++; }
try {
  reset(); const result = verifyWorkerRuntime(worker,plugin);
  assert.equal(result.selfContained,true); assert.equal(result.executedPayloads,false); checks++;
  for (const name of workerRequiredFiles) {
    reject(`缺少${name}`,()=>rmSync(path.join(worker,name)));
    reject(`空${name}`,()=>writeFileSync(path.join(worker,name),''));
  }
  reject('未列为关键项的依赖也必须齐全',()=>rmSync(path.join(worker,'System.Text.Json.dll')));
  reject('不同RID',()=>{const value=JSON.parse(readFileSync(depsFile));value.runtimeTarget.name='.NETCoreApp,Version=v6.0/linux-x64';writeFileSync(depsFile,JSON.stringify(value));});
  reject('依赖系统dotnet',()=>writeFileSync(configFile,JSON.stringify({runtimeOptions:{tfm:'net6.0',framework:{name:'Microsoft.NETCore.App',version:'6.0.36'}}})));
  reject('非固定运行时',()=>writeFileSync(configFile,JSON.stringify({runtimeOptions:{tfm:'net6.0',includedFrameworks:[{name:'Microsoft.NETCore.App',version:'6.0.11'}]}})));
  reject('伪x64',()=>{const pe=readFileSync(path.join(worker,'coreclr.dll'));pe.writeUInt16LE(0x14c,68);writeFileSync(path.join(worker,'coreclr.dll'),pe);});
  for (const name of ['MystiaStewardCompanion.Worker.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Contracts.dll'])
    reject(`同包共享库混版${name}`,()=>writeFileSync(path.join(plugin,name),'different-build'));
  reset();
  const packageRoot=path.join(root,'packages'); const runtime=path.join(packageRoot,'microsoft.netcore.app.runtime.win-x64','6.0.36');
  mkdirSync(runtime,{recursive:true});writeFileSync(path.join(runtime,'LICENSE.TXT'),'official-fixture-license');writeFileSync(path.join(runtime,'THIRD-PARTY-NOTICES.TXT'),'official-fixture-notices');
  const assets=path.join(root,'project.assets.json');writeFileSync(assets,JSON.stringify({packageFolders:{[packageRoot]:{}}}));
  completeWorkerLicenses(worker,assets);
  assert.equal(readFileSync(path.join(worker,'LICENSE.txt'),'utf8'),'official-fixture-license');
  assert.equal(readFileSync(path.join(worker,'THIRD-PARTY-NOTICES.txt'),'utf8'),'official-fixture-notices');checks++;
  writeFileSync(assets,JSON.stringify({packageFolders:{}}));assert.throws(()=>completeWorkerLicenses(worker,assets));checks++;
  console.log(`PASS: ${checks} 项自包含Worker发布闭包/架构/同版/许可检查；未执行任何载荷。`);
} finally {
  assert.equal(path.dirname(root),temporary);rmSync(root,{recursive:true,force:true});
}
