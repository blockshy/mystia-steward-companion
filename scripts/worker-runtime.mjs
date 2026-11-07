/**
 * 自包含计算进程发布检查。只读取构建树/依赖清单，不启动任何EXE或加载DLL；正式运行必须
 * 使用win-x64 apphost与同目录CoreCLR，不借用用户系统dotnet。完整树仍由整包清单逐字节覆盖。
 */
import { copyFileSync, existsSync, lstatSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readPackageTree, validateRelativePath, workerRequiredFiles } from './package-manifest.mjs';
import { requireX64Pe } from './windows-runtime.mjs';

export const workerRuntimeVersion = '6.0.36';
const check = (value, message) => { if (!value) throw new Error(message); };

/** .NET runtime包的许可不属于运行资产；从本次restore声明的包根精确复制，禁止搜索系统目录。 */
export function completeWorkerLicenses(directory, assetsFile) {
  const assets = JSON.parse(readFileSync(assetsFile, 'utf8'));
  const candidates = Object.keys(assets.packageFolders ?? {}).map(folder =>
    path.join(folder, 'microsoft.netcore.app.runtime.win-x64', workerRuntimeVersion));
  const source = candidates.find(folder => existsSync(path.join(folder, 'LICENSE.TXT')));
  check(source, '本次restore包根未找到固定6.0.36运行包许可。');
  // 物理路径逐层校验；本函数只写已存在的本次发布目录，不创建或清理其它目录。
  for (const root of [directory, source]) {
    let current = path.resolve(root);
    while (true) {
      check(!lstatSync(current).isSymbolicLink(), '计算进程许可来源/输出不得是链接。');
      const parent = path.dirname(current); if (parent === current) break; current = parent;
    }
  }
  for (const name of ['LICENSE', 'THIRD-PARTY-NOTICES']) {
    const input = path.join(source, `${name}.TXT`);
    const output = path.join(directory, `${name}.txt`);
    check(lstatSync(input).isFile() && !lstatSync(input).isSymbolicLink() && lstatSync(input).size > 0, '运行包许可无效。');
    if (existsSync(output)) check(lstatSync(output).isFile() && !lstatSync(output).isSymbolicLink(), '运行包许可目标无效。');
    copyFileSync(input, output);
  }
}

/** 校验关键项、依赖闭包、固定运行时及与Mod同版的三个共享库，返回可存档的只读证据。 */
export function verifyWorkerRuntime(directory, pluginRoot) {
  const files = readPackageTree(directory);
  for (const name of workerRequiredFiles) check(files.get(name)?.size > 0, `计算进程缺少非空必需文件：${name}`);
  for (const name of ['MystiaStewardCompanion.WorkerHost.exe', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll'])
    requireX64Pe(readFileSync(path.join(directory, name)));
  const configuration = JSON.parse(readFileSync(path.join(directory, 'MystiaStewardCompanion.WorkerHost.runtimeconfig.json'), 'utf8')).runtimeOptions;
  check(configuration?.tfm === 'net6.0' && !configuration.framework && !configuration.frameworks
    && Array.isArray(configuration.includedFrameworks)
    && configuration.includedFrameworks.some(item => item.name === 'Microsoft.NETCore.App' && item.version === workerRuntimeVersion),
    '计算进程必须自包含固定6.0.36运行时，不能依赖已安装框架。');
  const deps = JSON.parse(readFileSync(path.join(directory, 'MystiaStewardCompanion.WorkerHost.deps.json'), 'utf8'));
  const targetName = deps.runtimeTarget?.name;
  check(targetName === '.NETCoreApp,Version=v6.0/win-x64', '计算进程依赖目标必须为net6/win-x64。');
  const target = deps.targets?.[targetName];
  check(target && Object.keys(target).some(name => name === `runtimepack.Microsoft.NETCore.App.Runtime.win-x64/${workerRuntimeVersion}`
    || name === `Microsoft.NETCore.App.Runtime.win-x64/${workerRuntimeVersion}`), '缺少固定CoreCLR运行包依赖。');
  let dependencyAssets = 0;
  for (const library of Object.values(target)) {
    for (const category of ['runtime', 'native', 'resources']) {
      for (const [asset, metadata] of Object.entries(library[category] ?? {})) {
        validateRelativePath(asset);
        if (asset.endsWith('/_._')) continue;
        // SDK发布会把运行时/原生资产按文件名平铺，卫星资源保留明确locale子目录。
        const relative = category === 'resources'
          ? `${validateRelativePath(metadata.locale)}/${path.posix.basename(asset)}` : path.posix.basename(asset);
        check(files.get(relative)?.size > 0, `计算进程运行闭包缺失：${relative}`);
        dependencyAssets++;
      }
    }
  }
  check(dependencyAssets > 0, '计算进程依赖闭包为空。');
  if (pluginRoot) {
    for (const name of ['MystiaStewardCompanion.Worker.dll', 'MystiaStewardCompanion.Business.dll', 'MystiaStewardCompanion.Contracts.dll']) {
      const input = path.join(pluginRoot, name);
      check(lstatSync(input).isFile() && !lstatSync(input).isSymbolicLink(), 'Mod共享程序集必须是普通文件。');
      check(readFileSync(input).equals(readFileSync(path.join(directory, name))), `Mod与计算进程程序集混版：${name}`);
    }
  }
  return { runtime: workerRuntimeVersion, rid: 'win-x64', selfContained: true, dependencyAssets,
    files: files.size, bytes: [...files.values()].reduce((total, file) => total + file.size, 0), executedPayloads: false };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    const [mode, directory, companion] = process.argv.slice(2);
    check(directory && ['verify','complete-licenses'].includes(mode) && process.argv.length <= 5,
      '用法：worker-runtime.mjs verify <发布目录> [Mod DLL目录] | complete-licenses <发布目录> <本次project.assets.json>');
    if (mode === 'complete-licenses') { check(companion, '缺少本次restore资产清单。'); completeWorkerLicenses(directory, companion); }
    else console.log(JSON.stringify(verifyWorkerRuntime(directory, companion)));
  } catch (error) { console.error(error.message); process.exitCode = 1; }
}
