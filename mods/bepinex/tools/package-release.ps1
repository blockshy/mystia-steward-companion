#requires -Version 7.0
<#
.SYNOPSIS
从当前四 DLL、自包含计算进程、独立 Rust updater 和完整 Flutter Windows Release 树生成唯一规范成套包。
.DESCRIPTION
本脚本仅在仓库 mods/bepinex/dist 同级执行带备份的目录事务。任何输入缺失、链接或清单
错误都在替换旧 dist 前拒绝；不执行载荷、不安装到游戏、不发布 GitHub Release。
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Configuration = 'Release',
    [string]$CompanionDirectory,
    [string]$WorkerDirectory,
    [string]$UpdaterPath,
    [string]$ReadyToRunDirectory,
    [string]$ReferenceDir = $env:MYSTIA_REFERENCE_DIR
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$modRoot = Join-Path $repository 'mods/bepinex'
$dist = Join-Path $modRoot 'dist'
$stage = Join-Path $modRoot ('dist.staging-' + [Guid]::NewGuid().ToString('N'))
$backup = Join-Path $modRoot ('dist.backup-' + [Guid]::NewGuid().ToString('N'))
$packageName = 'mystia-steward-companion'
$package = Join-Path $stage $packageName
$manifestTool = Join-Path $repository 'scripts/package-manifest.mjs'
$portableTool = Join-Path $repository 'scripts/portable-client-package.mjs'
. (Join-Path $PSScriptRoot 'windows-package-pair.ps1')
if (-not $ReferenceDir) { $ReferenceDir = Join-Path $modRoot 'References' }
if (-not $ReadyToRunDirectory) { $ReadyToRunDirectory = Join-Path $modRoot "bin/$Configuration/ready-to-run" }
if (-not $CompanionDirectory) { $CompanionDirectory = Join-Path $repository 'apps/companion-flutter/build/windows/x64/runner/Release' }
if (-not $WorkerDirectory) { $WorkerDirectory = Join-Path $repository "apps/companion-worker/bin/$Configuration/publish/win-x64" }
if (-not $UpdaterPath) {
    $cargoOutput = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $repository 'native/updater/target' }
    $UpdaterPath = Join-Path $cargoOutput 'release/mystia-steward-companion-updater.exe'
}
function Assert-RealTree([string]$Root) {
    $full = [IO.Path]::GetFullPath($Root)
    $cursor = $full
    while ($cursor) {
        $item = Get-Item -LiteralPath $cursor -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝重解析路径：$cursor" }
        $parent = [IO.Directory]::GetParent($cursor); $cursor = if ($parent) { $parent.FullName } else { '' }
    }
    $queue = [Collections.Generic.Queue[string]]::new(); $queue.Enqueue($full)
    while ($queue.Count -gt 0) {
        foreach ($item in @(Get-ChildItem -LiteralPath $queue.Dequeue() -Force)) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "拒绝包内链接：$($item.FullName)" }
            if ($item.PSIsContainer) { $queue.Enqueue($item.FullName) }
        }
    }
}
function Assert-Managed([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    if (-not [IO.Directory]::GetParent($full).FullName.Equals($modRoot,[StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($full) -cnotmatch '^dist(?:\.(?:staging|backup)-[0-9a-f]{32})?$') { throw "拒绝管理非打包事务路径：$full" }
    if (Test-Path -LiteralPath $full) { Assert-RealTree $full }
}
function Validate-Package([string]$Root) {
    & node $manifestTool validate $Root | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '完整包清单验证失败。' }
}
function Assert-NoBundledGameMedia([string]$Root) {
    # 游戏图片已改为 Mod 运行时生成并通过本地 API 读取；旧 Flutter 增量构建目录可能仍留下
    # 已从 pubspec 删除的 PNG/清单。必须在复制前拒绝整个旧目录（包括空目录），不能静默删除
    # 用户指定的构建输入，也不能让完整包清单把过期资源重新认定为合法载荷。
    $full = [IO.Path]::GetFullPath($Root)
    $retired = 'data/flutter_assets/assets/game-media'
    foreach ($item in Get-ChildItem -LiteralPath $full -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($full, $item.FullName).Replace('\', '/')
        if ($relative.Equals($retired, [StringComparison]::OrdinalIgnoreCase) -or
            $relative.StartsWith($retired + '/', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Windows Release 含已退役的 assets/game-media 打包资源；请清理并重新构建客户端后再打包，当前输入和旧 dist 均未主动删除。'
        }
    }
}
$pending = @(Get-ChildItem -LiteralPath $modRoot -Force | Where-Object Name -Match '^dist\.(staging|backup)-')
if ($pending.Count) { throw "存在未收尾打包事务，需先审查：$($pending.FullName -join '；')" }
Assert-RealTree $CompanionDirectory
Assert-RealTree $WorkerDirectory
# 独立重打包同样必须重新验证输入IL、锁定引用、编译工具、源码身份和R2R输出；
# 缺少证明或输出过期时直接失败，不静默降级为原IL，也不将证明/参考DLL混入交付包。
Assert-RealTree $ReadyToRunDirectory
$readyToRunVerification = & (Join-Path $PSScriptRoot 'compile-mod-ready-to-run.ps1') `
    -InputDirectory (Join-Path $modRoot "bin/$Configuration") -OutputDirectory $ReadyToRunDirectory `
    -ReferenceDir $ReferenceDir -VerifyOnly
# 在创建事务前验证整个计算进程运行闭包，拒绝依赖开发机dotnet的产物。
# 共享库的最终字节以Mod构建为准，在本次staging内统一后再做严格同版检查，不改原publish输入。
& node (Join-Path $repository 'scripts/worker-runtime.mjs') verify $WorkerDirectory | Out-Null
if ($LASTEXITCODE -ne 0) { throw '自包含计算进程运行闭包验证失败。' }
Assert-NoBundledGameMedia $CompanionDirectory
& node $portableTool check-build-tree $CompanionDirectory | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Windows 构建树含运行数据或便携专用文件；拒绝打包。' }
foreach ($artifactInput in @($UpdaterPath, (Join-Path $CompanionDirectory 'mystia-steward-companion.exe'), (Join-Path $CompanionDirectory 'flutter_windows.dll'))) {
    $item = Get-Item -LiteralPath $artifactInput -Force
    if ($item.PSIsContainer -or $item.Length -le 0 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "组件不可用：$artifactInput" }
}
# 在创建 staging 前只读检查完整 VC 运行库、许可声明及真实 PE 导入。打包不静默修复输入，
# updater 必须静态链接 CRT，避免复制到独立 runner 后依赖恰好安装过 VS 的开发机。
& node (Join-Path $repository 'scripts/windows-runtime.mjs') verify $CompanionDirectory $UpdaterPath | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Windows 应用本地运行库或独立 updater CRT 验证失败。' }
foreach ($target in @($dist,$stage,$backup)) { Assert-Managed $target }
$oldMoved = $false
try {
    [void][IO.Directory]::CreateDirectory($package)
    foreach ($name in @('MystiaStewardCompanion.BepInEx.dll','MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Worker.dll')) {
        # 只交付明确的四个业务组件，禁止误打包 BepInEx/Unity 编译参考 DLL。
        $source = if ($name -eq 'MystiaStewardCompanion.BepInEx.dll') {
            Join-Path $ReadyToRunDirectory $name
        } else { Join-Path $modRoot "bin/$Configuration/$name" }
        $item = Get-Item -LiteralPath $source -Force
        if ($item.Length -le 0 -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "业务 DLL 无效：$source" }
        Copy-Item -LiteralPath $source -Destination (Join-Path $package $name)
        if ($name -eq 'MystiaStewardCompanion.BepInEx.dll' -and
            (Get-FileHash -LiteralPath (Join-Path $package $name)).Hash -ine $readyToRunVerification.CandidateSha256) {
            throw '复制后的Mod与刚完成语义/身份校验的ReadyToRun产物不一致。'
        }
        if ($name -ne 'MystiaStewardCompanion.BepInEx.dll') {
            # 三个共享IL也必须绑定刚验证过的输入摘要；即使并行构建恰在复制前改写bin，
            # 也不能把新共享库配旧R2R后仅凭两侧互相相等便放行。
            $inputProof = @($readyToRunVerification.InputFiles | Where-Object { $_.name -ceq $name })
            if ($inputProof.Count -ne 1 -or
                (Get-FileHash -LiteralPath (Join-Path $package $name)).Hash -ine $inputProof[0].sha256) {
                throw "复制后的共享IL与ReadyToRun输入证明不一致：$name"
            }
        }
    }
    Copy-Item -LiteralPath $UpdaterPath -Destination (Join-Path $package 'mystia-steward-companion-updater.exe')
    Copy-Item -LiteralPath $CompanionDirectory -Destination (Join-Path $package 'companion') -Recurse
    Copy-Item -LiteralPath $WorkerDirectory -Destination (Join-Path $package 'worker') -Recurse
    # 相同源码经不同OutputPath构建时PE摘要也可不同。统一使用本包Mod实际加载的三库，
    # WorkerHost本体与runtime仍来自完整publish；不降低运行时握手的逐字节身份约束。
    foreach ($name in @('MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Worker.dll')) {
        Copy-Item -LiteralPath (Join-Path $package $name) -Destination (Join-Path $package "worker/$name") -Force
    }
    & node (Join-Path $repository 'scripts/worker-runtime.mjs') verify (Join-Path $package 'worker') $package | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '复制后的计算进程运行闭包或同版程序集验证失败。' }
    # 再检查实际复制结果，避免预检之后输入目录变化使旧资源进入最终 ZIP。
    Assert-NoBundledGameMedia (Join-Path $package 'companion')
    & node $portableTool check-build-tree (Join-Path $package 'companion') | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '复制后的 Mod 客户端树含运行数据或便携专用文件。' }
    # 构建配置的 Release 运行树是受管理载荷，清单记录全部数据文件及插件 DLL。
    & node $manifestTool create $package | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '完整包清单生成失败。' }
    Validate-Package $package
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($package, (Join-Path $stage 'mystia-steward-companion-bepinex.zip'), [IO.Compression.CompressionLevel]::Optimal, $true)
    # 独立分发使用唯一产品目录及专用 EXE 名称；只有这一个名称映射，程序字节与 Mod 内客户端完全相同。
    # staging 内复制是发布载荷，不创建 client-data。标记缺失时专用 EXE 仍可拒绝运行，不能降级写 AppData。
    $portable = Join-Path $stage 'mystia-steward-companion-windows-x64'
    Copy-Item -LiteralPath (Join-Path $package 'companion') -Destination $portable -Recurse
    Rename-Item -LiteralPath (Join-Path $portable 'mystia-steward-companion.exe') -NewName 'mystia-steward-companion-portable.exe'
    & node $portableTool create $portable $package | Out-Null
    if ($LASTEXITCODE -ne 0) { throw '独立便携目录清单生成失败。' }
    [IO.Compression.ZipFile]::CreateFromDirectory($portable, (Join-Path $stage 'mystia-steward-companion-companion-windows-x64.zip'), [IO.Compression.CompressionLevel]::Optimal, $true)
    # ZIP 必须恰好包含清单声明的载荷与清单自身，禁止只检查几个必需文件。
    $manifest = Get-Content -LiteralPath (Join-Path $package 'package-manifest.json') -Raw | ConvertFrom-Json
    $expected = @($manifest.files.path | ForEach-Object { "$packageName/$_" }) + @("$packageName/package-manifest.json")
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $stage 'mystia-steward-companion-bepinex.zip'))
    try {
        $actual = @($zip.Entries | Where-Object { -not $_.FullName.EndsWith('/') } | ForEach-Object FullName)
        if ($actual.Count -ne $expected.Count -or @(Compare-Object ($actual | Sort-Object) ($expected | Sort-Object)).Count) { throw 'ZIP 精确载荷集合不符。' }
        foreach ($entry in @($zip.Entries | Where-Object { -not $_.FullName.EndsWith('/') })) {
            # 同时验证压缩后再次读取的字节，不能只凭条目名称证明 ZIP 完整。
            $relative = $entry.FullName.Substring($packageName.Length + 1)
            $source = Join-Path $package $relative
            $stream = $entry.Open(); $hash = [Security.Cryptography.SHA256]::Create()
            try { $digest = [Convert]::ToHexString($hash.ComputeHash($stream)).ToLowerInvariant() }
            finally { $stream.Dispose(); $hash.Dispose() }
            if ($entry.Length -ne (Get-Item -LiteralPath $source).Length -or $digest -cne (Get-FileHash -LiteralPath $source).Hash.ToLowerInvariant()) { throw "ZIP字节校验失败：$relative" }
        }
    } finally { $zip.Dispose() }
    Assert-MystiaWindowsPackagePair -ModPackageZip (Join-Path $stage 'mystia-steward-companion-bepinex.zip') `
        -StandaloneZip (Join-Path $stage 'mystia-steward-companion-companion-windows-x64.zip') -RepositoryRoot $repository
    if (Test-Path -LiteralPath $dist) { Assert-Managed $dist; Assert-Managed $backup; Move-Item -LiteralPath $dist -Destination $backup; $oldMoved=$true }
    try { Assert-Managed $stage; Move-Item -LiteralPath $stage -Destination $dist }
    catch { if ($oldMoved -and -not (Test-Path -LiteralPath $dist)) { Assert-Managed $backup; Move-Item -LiteralPath $backup -Destination $dist }; throw }
    if (Test-Path -LiteralPath $backup) { Assert-Managed $backup; Remove-Item -LiteralPath $backup -Recurse -Force }
    Write-Output "完整包：$(Join-Path $dist 'mystia-steward-companion-bepinex.zip')；文件数=$($manifest.files.Count)"
}
finally {
    if (Test-Path -LiteralPath $stage) { Assert-Managed $stage; Remove-Item -LiteralPath $stage -Recurse -Force }
}
