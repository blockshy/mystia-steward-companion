#requires -Version 7.0
<#
.SYNOPSIS
构建 Flutter Windows、独立 updater、四个 C# DLL、自包含计算进程和可选正式签名 Android APK。
.DESCRIPTION
所有 SDK 均按根锁校验；Windows 包先在暂存区全量验证，再替换 dist。不会安装游戏、
创建标签或发布 Release。Flutter SDK 必须明确指定，无法从 PATH 悄悄选择其他版本。
#>
[CmdletBinding()]
param(
    [ValidatePattern('^[A-Za-z0-9_-]+$')][string]$Configuration = 'Release',
    [string]$FlutterSdkRoot = $env:MYSTIA_FLUTTER_SDK_ROOT,
    [string]$ReferenceDir = $env:MYSTIA_REFERENCE_DIR,
    [switch]$SkipInstall,
    [switch]$SkipFlutterBuild,
    [switch]$SkipPackage,
    [switch]$BuildAndroidApk,
    [ValidateRange(1, 1024)][int]$BuildCacheLimitGiB = 12,
    [ValidateRange(1, 1024)][int]$BuildCacheTargetGiB = 8,
    [switch]$SkipBuildCacheCleanup
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
if (-not $FlutterSdkRoot) { throw '必须提供 -FlutterSdkRoot 或 MYSTIA_FLUTTER_SDK_ROOT。' }
if (-not $ReferenceDir) { $ReferenceDir = Join-Path $repository 'mods/bepinex/References' }
function Invoke-Checked([string]$Command, [string[]]$Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "构建命令失败，退出码 $LASTEXITCODE ：$Command" }
}
Push-Location -LiteralPath $repository
try {
    Invoke-Checked 'node' @('scripts/check-build-toolchain.mjs', 'full')
    if (-not $SkipBuildCacheCleanup) {
        Invoke-Checked 'node' @('scripts/manage-build-artifacts.mjs', 'prune', '--limit-gib', $BuildCacheLimitGiB.ToString(), '--target-gib', $BuildCacheTargetGiB.ToString())
    }
    & (Join-Path $PSScriptRoot 'preflight.ps1') -ReferenceDir $ReferenceDir
    if ($LASTEXITCODE -ne 0) { throw 'BepInEx 引用预检失败。' }
    $flutter = @('scripts/flutter-workspace.mjs', '--sdk-root', $FlutterSdkRoot, '--task')
    if (-not $SkipInstall) { Invoke-Checked 'node' ($flutter + 'get') }
    # 格式检查不修改源码；Pigeon 在独占临时目录重新生成三端接口并逐字节核验。
    # 避免本机构建成功却交付无法从锁定定义重现的原生通道文件。
    Invoke-Checked 'node' ($flutter + 'format-check')
    Invoke-Checked 'node' ($flutter + 'generated-check')
    Invoke-Checked 'node' @('tests/build-artifacts/windows-runtime-audit.mjs')
    Invoke-Checked 'node' @('tests/build-artifacts/worker-runtime-audit.mjs')
    # 干净 runner 与本机走同一路线：从锁定分发包恢复宿主运行依赖，再构建真实 HTTP 宿主。
    & (Join-Path $repository 'scripts/restore-bepinex-test-runtime.ps1')
    # 正式计算进程必须在HTTP验证前完成发布：它自带固定net6运行时，不依赖用户机器安装SDK。
    # 不启用single-file/trimming，进程握手须核验同目录WorkerHost/Business的真实程序集摘要。
    $workerParent = [IO.Path]::GetFullPath((Join-Path $repository "apps/companion-worker/bin/$Configuration/publish"))
    $workerOutput = Join-Path $workerParent 'win-x64'
    if (-not ([IO.Directory]::GetParent([IO.Path]::GetFullPath($workerOutput)).FullName.Equals($workerParent, [StringComparison]::OrdinalIgnoreCase))) {
        throw '计算进程输出不在预期构建目录。'
    }
    # dotnet publish不会移除已不再产出的旧文件。仅清理已核验的专属bin输出，拒绝任何重解析跳转；
    # 这不是游戏安装路径，发布失败不会触碰现有dist或真实游戏。
    $cursor = [IO.Path]::GetFullPath($workerOutput)
    while ($cursor) {
        if ((Test-Path -LiteralPath $cursor) -and ((Get-Item -LiteralPath $cursor -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "计算输出路径包含重解析点：$cursor" }
        $parent = [IO.Directory]::GetParent($cursor); $cursor = if ($parent) { $parent.FullName } else { '' }
    }
    if (Test-Path -LiteralPath $workerOutput) {
        foreach ($item in Get-ChildItem -LiteralPath $workerOutput -Recurse -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "计算输出包含链接：$($item.FullName)" }
        }
        Remove-Item -LiteralPath $workerOutput -Recurse -Force
    }
    Invoke-Checked 'dotnet' @('publish', 'apps/companion-worker/MystiaStewardCompanion.WorkerHost.csproj',
        '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-o', $workerOutput,
        '-p:RuntimeFrameworkVersion=6.0.36', '-p:TargetLatestRuntimePatch=false', '-p:UseAppHost=true',
        '-p:PublishSingleFile=false', '-p:PublishTrimmed=false', '-p:NuGetAudit=false')
    Invoke-Checked 'node' @('scripts/worker-runtime.mjs', 'complete-licenses', $workerOutput,
        (Join-Path $repository 'apps/companion-worker/obj/project.assets.json'))
    Invoke-Checked 'node' @('scripts/worker-runtime.mjs', 'verify', $workerOutput)
    # 真实 HTTP 测试链接当前 Mod 源码，必须在严格参考包预检后生成宿主，不允许拿旧DLL充数。
    Invoke-Checked 'dotnet' @('build', 'tests/flutter-contracts/host/FlutterContractsHost.csproj', '-c', 'Release', "-p:ReferenceDir=$ReferenceDir", '-p:NuGetAudit=false')
    Invoke-Checked 'node' ($flutter + 'verify')
    Invoke-Checked 'node' ($flutter + 'contracts-test')
    if (-not $SkipFlutterBuild) { Invoke-Checked 'node' ($flutter + 'build-windows') }
    Invoke-Checked 'cargo' @('test', '--locked', '--manifest-path', 'native/updater/Cargo.toml')
    Invoke-Checked 'cargo' @('build', '--locked', '--manifest-path', 'native/updater/Cargo.toml', '--release')
    Invoke-Checked 'dotnet' @('run', '--project', 'tests/csharp-business-package/CSharpBusinessPackageSmoke.csproj', '-c', 'Release', '-p:NuGetAudit=false')
    $cargoRoot = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $repository 'native/updater/target' }
    # 三种语言读取同一个临时目录，验证真实二进制校验器的一致性；不会执行任何夹具载荷。
    Invoke-Checked 'node' @('tests/csharp-business-package/package-manifest-audit.mjs', '--rust', (Join-Path $cargoRoot 'release/mystia-steward-companion-updater.exe'), '--dotnet', 'tests/csharp-business-package/bin/Release/net6.0/CSharpBusinessPackageSmoke.dll')
    Invoke-Checked 'dotnet' @('build', 'mods/bepinex/MystiaStewardCompanion.BepInEx.csproj', '-c', $Configuration, "-p:ReferenceDir=$ReferenceDir", '-p:NuGetAudit=false')
    # 只有正式Windows发布链将Mod本体离线编译为ReadyToRun。普通dotnet build仍输出原IL，
    # 三个共享业务库仍以原IL分别进入Mod和Worker，不能因预编译改变协议握手或推荐实现。
    $modInput = Join-Path $repository "mods/bepinex/bin/$Configuration"
    $readyToRunOutput = Join-Path $modInput 'ready-to-run'
    & (Join-Path $PSScriptRoot 'compile-mod-ready-to-run.ps1') -InputDirectory $modInput `
        -OutputDirectory $readyToRunOutput -ReferenceDir $ReferenceDir | Out-Null
    # 对本次真实IL/R2R构造独占副本，确认语义门禁能拒绝IL、元数据及头部损坏。
    # 测试只解析字节，不加载目标；证据保存在被忽略的temp内，不覆盖正式构建输入。
    $readyToRunTestOutput = Join-Path $repository ('temp/ready-to-run-audit-' + [Guid]::NewGuid().ToString('N'))
    Invoke-Checked 'dotnet' @('build', 'tests/ready-to-run-audit/ReadyToRunAuditSmoke.csproj', '-c', 'Release', '-p:NuGetAudit=false')
    Invoke-Checked 'dotnet' @('tests/ready-to-run-audit/bin/Release/net6.0/ReadyToRunAuditSmoke.dll',
        (Join-Path $modInput 'MystiaStewardCompanion.BepInEx.dll'),
        (Join-Path $readyToRunOutput 'MystiaStewardCompanion.BepInEx.dll'), $readyToRunTestOutput)
    if (-not $SkipPackage) {
        & (Join-Path $PSScriptRoot 'package-release.ps1') -Configuration $Configuration -WorkerDirectory $workerOutput `
            -ReadyToRunDirectory $readyToRunOutput -ReferenceDir $ReferenceDir
    }
    if ($BuildAndroidApk) {
        # 签名材料仅由调用方或 CI 提供。签名指纹/ABI/applicationId/版本逐项验证后才进入 dist。
        $previousSdk = $env:MYSTIA_FLUTTER_SDK_ROOT
        try { $env:MYSTIA_FLUTTER_SDK_ROOT = $FlutterSdkRoot; Invoke-Checked 'node' @('scripts/build-android-signed-apk.mjs') }
        finally { $env:MYSTIA_FLUTTER_SDK_ROOT = $previousSdk }
    }
} finally { Pop-Location }
