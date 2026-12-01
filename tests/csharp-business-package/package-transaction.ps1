#requires -Version 7.0
<#
将真实打包入口复制到仓库 temp 内的人工布局，注入固定的源身份元数据，验证全树打包和
旧 dist 保护。载荷只是文本占位，不调用 exe、不读取游戏或正式编译目录。
仅本夹具用文件/摘要门禁替代真实 PE/VS/自包含运行闭包及R2R语义检查；原检查由对应专项和真实包证据覆盖。
#>
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$fixture = Join-Path $repository ('temp/flutter-package-' + [Guid]::NewGuid().ToString('N'))
$modRoot = Join-Path $fixture 'mods/bepinex'
$output = Join-Path $modRoot 'bin/Release'
$readyToRun = Join-Path $output 'ready-to-run'
$runner = Join-Path $fixture 'apps/companion-flutter/build/windows/x64/runner/Release'
$updater = Join-Path $fixture 'native/updater/target/release/mystia-steward-companion-updater.exe'
$worker = Join-Path $fixture 'apps/companion-worker/bin/Release/publish/win-x64'
function Write-Fixture([string]$Path, [string]$Content) {
    if (-not [IO.Path]::GetFullPath($Path).StartsWith($fixture + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw '拒绝写入夹具外。' }
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($Path))
    [IO.File]::WriteAllText($Path, $Content, [Text.UTF8Encoding]::new($false))
}
$script = Join-Path $modRoot 'tools/package-release.ps1'
Write-Fixture $script ([IO.File]::ReadAllText((Join-Path $repository 'mods/bepinex/tools/package-release.ps1')))
Write-Fixture (Join-Path $modRoot 'tools/windows-package-pair.ps1') ([IO.File]::ReadAllText((Join-Path $repository 'mods/bepinex/tools/windows-package-pair.ps1')))
Write-Fixture (Join-Path $fixture 'scripts/portable-client-package.mjs') ([IO.File]::ReadAllText((Join-Path $repository 'scripts/portable-client-package.mjs')))
$module = ([Uri](Join-Path $repository 'scripts/package-manifest.mjs')).AbsoluteUri
# 仅替换元数据来源，所有树校验、哈希与打包逻辑仍来自生产实现。
$cli = @"
import { createManifest, validatePackage } from '$module';
export * from '$module';
const [op,root]=process.argv.slice(2);
const metadata={schemaVersion:1,product:'mystia-steward-companion',version:'1.3.1',sourceCommit:'a'.repeat(40),sourceDigest:'b'.repeat(64),toolchainSha256:'c'.repeat(64),businessProtocolVersion:1,clientProtocolVersion:2};
if(process.argv[1].endsWith('package-manifest.mjs'))console.log(JSON.stringify(op==='create'?createManifest(root,metadata):validatePackage(root)));
"@
Write-Fixture (Join-Path $fixture 'scripts/package-manifest.mjs') $cli
Write-Fixture (Join-Path $fixture 'scripts/windows-runtime.mjs') @'
import { existsSync } from 'node:fs';
import path from 'node:path';
for(const name of ['msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','THIRD-PARTY-NOTICES.txt']) {
  if(!existsSync(path.join(process.argv[3],name)))process.exit(1);
}
'@
# 这里只替换载荷格式检查，不替换生产的清单、打包或事务。真实Worker闭包由独立专项覆盖。
$workerStub = @"
import { readFileSync, statSync } from 'node:fs';
import path from 'node:path';
import { workerRequiredFiles } from '$module';
const [,directory,plugin]=process.argv.slice(2);
for(const name of workerRequiredFiles)if(statSync(path.join(directory,name)).size===0)throw new Error('empty worker payload');
if(plugin)for(const name of ['MystiaStewardCompanion.Worker.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Contracts.dll'])
  if(!readFileSync(path.join(directory,name)).equals(readFileSync(path.join(plugin,name))))throw new Error('mixed worker assembly');
"@
Write-Fixture (Join-Path $fixture 'scripts/worker-runtime.mjs') $workerStub
# 本专项验证真实打包事务及R2R来源选择，不把文本载荷冒充可执行PE。
# 仅在人工仓库中替换离线语义门禁，仍要求VerifyOnly并核对四输入/输出摘要。
# 完整语义、编译锁和源码身份拒绝由ReadyToRun真实产物专项负责。
Write-Fixture (Join-Path $modRoot 'tools/compile-mod-ready-to-run.ps1') @'
param([string]$InputDirectory,[string]$OutputDirectory,[string]$ReferenceDir,[switch]$VerifyOnly)
$ErrorActionPreference='Stop'
if(-not $VerifyOnly){throw '打包不可隐式重新编译R2R。'}
$proof=Get-Content -LiteralPath (Join-Path $OutputDirectory 'ready-to-run-verification.json') -Raw | ConvertFrom-Json
foreach($inputFile in $proof.Inputs){
    if((Get-FileHash -LiteralPath (Join-Path $InputDirectory $inputFile.Name)).Hash -cne $inputFile.Hash){throw 'fixture stale R2R input'}
}
$path=Join-Path $OutputDirectory 'MystiaStewardCompanion.BepInEx.dll'
$digest=(Get-FileHash -LiteralPath $path).Hash
if($digest -cne $proof.CandidateSha256){throw 'fixture stale R2R output'}
# 人工竞态仅改夹具内源文件，验证复制后的摘要绑定能发现验证与复制之间的变化。
if(Test-Path -LiteralPath (Join-Path $OutputDirectory 'change-business-after-verify.fixture')){
    [IO.File]::WriteAllText((Join-Path $InputDirectory 'MystiaStewardCompanion.Business.dll'),'changed-after-verify')
}
[pscustomobject]@{CandidateSha256=$digest;ModPath=$path;Mode='Verified';InputFiles=@($proof.Inputs | ForEach-Object {[pscustomobject]@{name=$_.Name;sha256=$_.Hash}})}
'@
function Write-ReadyToRunProof {
    $inputs = foreach ($name in @('MystiaStewardCompanion.BepInEx.dll','MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Worker.dll')) {
        $source = Join-Path $output $name
        [pscustomobject]@{ Name=$name; Hash=$(if (Test-Path -LiteralPath $source) { (Get-FileHash -LiteralPath $source).Hash } else { 'missing' }) }
    }
    $proof = @{ Inputs=@($inputs); CandidateSha256=(Get-FileHash -LiteralPath (Join-Path $readyToRun 'MystiaStewardCompanion.BepInEx.dll')).Hash }
    Write-Fixture (Join-Path $readyToRun 'ready-to-run-verification.json') ($proof | ConvertTo-Json -Depth 5)
}
$workerFiles = @(& node --input-type=module -e "import {workerRequiredFiles} from '$module'; console.log(JSON.stringify(workerRequiredFiles));" | ConvertFrom-Json)
if ($LASTEXITCODE -ne 0) { throw '读取Worker必需清单失败。' }
foreach ($name in @($workerFiles) + @('System.Text.Json.dll')) { Write-Fixture (Join-Path $worker $name) "fixture-$name" }
foreach ($name in @('mystia-steward-companion.exe','flutter_windows.dll','test_plugin.dll','data/icudtl.dat','data/flutter_assets/example.txt','data/flutter_assets/assets/help-content.json','msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','THIRD-PARTY-NOTICES.txt','data/app.so','data/flutter_assets/AssetManifest.bin','data/flutter_assets/FontManifest.json','data/flutter_assets/NOTICES.Z')) { Write-Fixture (Join-Path $runner $name) "fixture-$name" }
Write-Fixture $updater 'fixture-updater'
Write-Fixture (Join-Path $output 'MystiaStewardCompanion.BepInEx.dll') 'fixture-mod'
Write-Fixture (Join-Path $readyToRun 'MystiaStewardCompanion.BepInEx.dll') 'fixture-mod-r2r'
Write-ReadyToRunProof
$previous = Join-Path $modRoot 'dist/previous.txt'; Write-Fixture $previous 'previous-complete-package'
$rejected = $false
try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') { throw '缺少业务 DLL 时未保留原 dist。' }
foreach ($name in @('MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Worker.dll')) { Write-Fixture (Join-Path $output $name) "fixture-$name" }
Write-ReadyToRunProof
# 缺少证明、已变化IL或R2R输出均须在事务创建前失败；拒绝后保留原dist。
foreach ($case in @('missing-proof','stale-input','stale-output')) {
    $proofFile = Join-Path $readyToRun 'ready-to-run-verification.json'
    if ($case -eq 'missing-proof') { Remove-Item -LiteralPath $proofFile }
    if ($case -eq 'stale-input') { Write-Fixture (Join-Path $output 'MystiaStewardCompanion.BepInEx.dll') 'changed-original-il' }
    if ($case -eq 'stale-output') { Write-Fixture (Join-Path $readyToRun 'MystiaStewardCompanion.BepInEx.dll') 'changed-r2r' }
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package' -or
        @(Get-ChildItem -LiteralPath $modRoot -Directory | Where-Object Name -Match '^dist\.(staging|backup)-').Count) {
        throw "R2R $case 未在事务开始前拒绝，或未保留旧dist。"
    }
    Write-Fixture (Join-Path $output 'MystiaStewardCompanion.BepInEx.dll') 'fixture-mod'
    Write-Fixture (Join-Path $readyToRun 'MystiaStewardCompanion.BepInEx.dll') 'fixture-mod-r2r'
    Write-ReadyToRunProof
}
# 门禁结束后输入发生变化：允许进入staging，但必须拒绝并清理自身事务、保留旧包。
$raceMarker = Join-Path $readyToRun 'change-business-after-verify.fixture'
Write-Fixture $raceMarker 'enabled'
$raceRejection = ''
try { & $script -UpdaterPath $updater | Out-Null } catch { $raceRejection = $_.Exception.Message }
if ($raceRejection -notlike '*复制后的共享IL与ReadyToRun输入证明不一致*' -or
    [IO.File]::ReadAllText($previous) -cne 'previous-complete-package' -or
    @(Get-ChildItem -LiteralPath $modRoot -Directory | Where-Object Name -Match '^dist\.(staging|backup)-').Count) {
    throw '复制前共享IL变化未被拒绝，或旧dist/事务清理异常。'
}
Remove-Item -LiteralPath $raceMarker
Write-Fixture (Join-Path $output 'MystiaStewardCompanion.Business.dll') 'fixture-MystiaStewardCompanion.Business.dll'
Write-ReadyToRunProof
# 自包含目录逐项遗漏/空文件，都必须在替换旧包之前失败。
foreach ($name in $workerFiles) {
    Remove-Item -LiteralPath (Join-Path $worker $name)
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') { throw "缺少Worker $name 时未保留原 dist。" }
    Write-Fixture (Join-Path $worker $name) ''
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') { throw "空Worker $name 时未保留原 dist。" }
    Write-Fixture (Join-Path $worker $name) "fixture-$name"
}
# 模拟同源码不同构建目录造成PE摘要不同。最终包须以Mod三库为准，原publish保持原字节。
Write-Fixture (Join-Path $worker 'MystiaStewardCompanion.Business.dll') 'same-source-different-outputpath-build'
# CRT、启动数据及许可逐一在清单生成前遗漏时均应拒绝，并保留原 dist。
foreach ($name in @('msvcp140.dll','vcruntime140.dll','vcruntime140_1.dll','data/app.so','data/icudtl.dat','data/flutter_assets/AssetManifest.bin','data/flutter_assets/FontManifest.json','data/flutter_assets/NOTICES.Z','THIRD-PARTY-NOTICES.txt')) {
    Remove-Item -LiteralPath (Join-Path $runner $name)
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') { throw "遗漏 $name 时未拒绝并保留原 dist。" }
    Write-Fixture (Join-Path $runner $name) "fixture-$name"
    Write-Fixture (Join-Path $runner $name) ''
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') { throw "$name 为零长度时未拒绝并保留原 dist。" }
    Write-Fixture (Join-Path $runner $name) "fixture-$name"
}
# 使用真实打包入口证明增量构建遗留的图片及清单都被拒绝；拒绝时不删输入、不替换旧包。
# 夹具只移动自身的旧目录到隔离区，既不清理正式 Release，也不依赖安装目录的图片数量。
foreach ($name in @('images/food-1.png', 'manifest.json')) {
    $retiredRoot = Join-Path $runner 'data/flutter_assets/assets/game-media'
    $retiredFile = Join-Path $retiredRoot $name
    Write-Fixture $retiredFile 'retired-game-media-fixture'
    $rejection = ''
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejection = $_.Exception.Message }
    if ($rejection -notlike '*已退役的 assets/game-media*' -or
        [IO.File]::ReadAllText($previous) -cne 'previous-complete-package' -or
        [IO.File]::ReadAllText($retiredFile) -cne 'retired-game-media-fixture') {
        throw "旧游戏图片资源 $name 未拒绝，或拒绝时改动了输入/旧 dist。"
    }
    if (@(Get-ChildItem -LiteralPath $modRoot -Directory | Where-Object Name -Match '^dist\.(staging|backup)-').Count) {
        throw '旧游戏图片拒绝后存在打包事务残留。'
    }
    $quarantine = Join-Path $fixture ('retired-' + [Guid]::NewGuid().ToString('N'))
    foreach ($target in @($retiredRoot, $quarantine)) {
        if (-not [IO.Path]::GetFullPath($target).StartsWith($fixture + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
            throw '拒绝移动夹具外旧资源。'
        }
    }
    Move-Item -LiteralPath $retiredRoot -Destination $quarantine
}
# 用户运行数据及便携专用文件必须在 staging 创建前拒绝，空目录也不能通过“没有文件”绕过。
foreach ($name in @('client-data', 'data/Client-Data', 'preferences.json', 'window-state-v1.txt', 'client-id.dpapi', 'connection-token.dpapi', 'portable-client-v1.manifest', 'mystia-steward-companion-portable.exe')) {
    $contamination = Join-Path $runner $name
    if ($name -like '*client-data') { [void][IO.Directory]::CreateDirectory($contamination) }
    else { Write-Fixture $contamination 'synthetic private preference; must never enter ZIP' }
    $rejected = $false
    try { & $script -UpdaterPath $updater | Out-Null } catch { $rejected = $true }
    if (-not $rejected -or -not (Test-Path -LiteralPath $contamination) -or [IO.File]::ReadAllText($previous) -cne 'previous-complete-package') {
        throw "污染输入 $name 未被拒绝或输入/旧产物遭改写。"
    }
    # 只移动本次人工添加的条目，不改动正式构建目录，也不递归清理来源。
    Move-Item -LiteralPath $contamination -Destination (Join-Path $fixture ('contamination-' + [Guid]::NewGuid().ToString('N')))
}
& $script -UpdaterPath $updater | Out-Null
if (Test-Path -LiteralPath $previous) { throw '旧 dist 未成套替换。' }
$package = Join-Path $modRoot 'dist/mystia-steward-companion'
if ([IO.File]::ReadAllText((Join-Path $package 'MystiaStewardCompanion.BepInEx.dll')) -cne 'fixture-mod-r2r' -or
    [IO.File]::ReadAllText((Join-Path $output 'MystiaStewardCompanion.BepInEx.dll')) -cne 'fixture-mod') { throw 'Mod未选择已验证R2R或改写了原IL。' }
$manifest = Get-Content -LiteralPath (Join-Path $package 'package-manifest.json') -Raw | ConvertFrom-Json
$expectedFiles = 19 + $workerFiles.Count + 1 # 原18项 + 根Worker库 + 完整Worker树（含非关键依赖）。
if ($manifest.files.Count -ne $expectedFiles) { throw '完整清单遗漏插件、运行库、许可或资源。' }
if (-not (Test-Path -LiteralPath (Join-Path $package 'worker/System.Text.Json.dll'))) { throw '只复制关键清单，遗漏完整Worker闭包。' }
foreach ($name in @('MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Worker.dll')) {
    if ((Get-FileHash -LiteralPath (Join-Path $package $name)).Hash -cne (Get-FileHash -LiteralPath (Join-Path $package "worker/$name")).Hash) { throw '最终包根与Worker共享库不同字节。' }
}
if ([IO.File]::ReadAllText((Join-Path $worker 'MystiaStewardCompanion.Business.dll')) -cne 'same-source-different-outputpath-build') { throw '打包改写了原Worker publish输入。' }
foreach ($entry in $manifest.files) {
    if ((Get-FileHash -LiteralPath (Join-Path $package $entry.path)).Hash.ToLowerInvariant() -cne $entry.sha256) { throw "SHA-256错误：$($entry.path)" }
}
foreach ($archiveName in @('mystia-steward-companion-bepinex.zip','mystia-steward-companion-companion-windows-x64.zip')) {
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $modRoot "dist/$archiveName"))
    try {
        $entries = @($zip.Entries | Where-Object Name)
        $expectedCount = if ($archiveName -like '*bepinex.zip') { $expectedFiles + 1 } else { 15 }
        if ($entries.Count -ne $expectedCount) { throw "ZIP载荷集合错误：$archiveName" }
        if ($archiveName -like '*windows-x64.zip' -and @($entries | Where-Object { -not $_.FullName.StartsWith('mystia-steward-companion-windows-x64/', [StringComparison]::Ordinal) }).Count) {
            throw '独立 ZIP 缺少唯一产品目录。'
        }
    } finally { $zip.Dispose() }
}
if (@(Get-ChildItem -LiteralPath $modRoot -Directory | Where-Object Name -Match '^dist\.(staging|backup)-').Count) { throw '打包事务残留。' }
Write-Output "PASS：关键载荷遗漏/零长度与输入污染均拒绝并保留输入/旧dist；最终Worker共享库同字节且源publish未改；$expectedFiles 文件Mod清单与唯一目录便携ZIP逐字节对应。证据：$fixture"
