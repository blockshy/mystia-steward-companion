#requires -Version 7.0
<#
.SYNOPSIS
以锁定的.NET6编译器离线预编译Windows Mod，保留全部IL并验证语义载荷未改变。
.DESCRIPTION
只读取正式7项引用及官方NuGet编译器包，不依赖游戏安装、不运行插件或游戏目标。
仅主Mod生成普通非复合ReadyToRun；Business/Contracts/Worker仍交付原IL，跨进程协议不变。
VerifyOnly重新核对输入、工具锁、引用和完整PE/IL，不允许打包旧产物或静默回退未验证IL。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$InputDirectory,
    [string]$OutputDirectory,
    [string]$ReferenceDir,
    [switch]$VerifyOnly
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
Set-StrictMode -Version Latest
if (-not $IsWindows -or -not [Environment]::Is64BitProcess) {throw 'Mod ReadyToRun构建仅支持Windows x64宿主。'}
$repository=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$inputRoot=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($InputDirectory))
if (-not $OutputDirectory) {$OutputDirectory=Join-Path $inputRoot 'ready-to-run'}
$outputRoot=[IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($OutputDirectory))
if (-not $ReferenceDir) {$ReferenceDir=Join-Path $repository 'mods/bepinex/References'}
$ReferenceDir=[IO.Path]::GetFullPath($ReferenceDir)
$expectedOutput=Join-Path $inputRoot 'ready-to-run'
if (-not $inputRoot.StartsWith($repository+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase) -or
    -not $outputRoot.Equals($expectedOutput,[StringComparison]::OrdinalIgnoreCase)) {throw '输入必须在当前仓库内，输出必须为其专属ready-to-run子目录。'}

# 目录链和递归目标先检查链接。只有明确的ready-to-run事务子目录可被替换/清理，不能操作输入根或游戏。
function Assert-OrdinaryPath([string]$Path) {
    for($cursor=[IO.DirectoryInfo]::new($Path);$null -ne $cursor;$cursor=$cursor.Parent) {
        if ($cursor.Exists -and ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw "路径包含重解析点：$($cursor.FullName)"}
    }
}
function Assert-OutputTree([string]$Path) {
    $full=[IO.Path]::GetFullPath($Path)
    if (-not [IO.Path]::GetDirectoryName($full).Equals($inputRoot,[StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($full) -cnotmatch '^ready-to-run(?:\.(?:staging|backup)-[0-9a-f]{32})?$') {throw '拒绝管理非专属事务目录。'}
    Assert-OrdinaryPath $full
    if (Test-Path -LiteralPath $full) {
        foreach($item in Get-ChildItem -LiteralPath $full -Recurse -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw '预编译输出树包含链接。'}
        }
    }
}
function File-Hash([string]$Path) {
    $file=Get-Item -LiteralPath $Path
    if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {throw '输入不是普通文件。'}
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
function Invoke-Checked([string]$Command,[string[]]$Arguments) {
    $messages=@(& $Command @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) {throw ($messages | Select-Object -Last 20 | Out-String)}
    foreach($message in $messages) {Write-Verbose ([string]$message)}
}
function Get-SourceDigest {
    # 与成套包使用同一源码身份口径，不能把旧IL/旧证明配上新源码清单。
    $digest=& node --input-type=module -e 'import { pathToFileURL } from "node:url"; import { join } from "node:path"; const root=process.argv[1]; const { repositoryMetadata }=await import(pathToFileURL(join(root,"scripts/package-manifest.mjs"))); console.log(repositoryMetadata(root).sourceDigest);' $repository
    if ($LASTEXITCODE -ne 0 -or $digest -cnotmatch '^[a-f0-9]{64}$') {throw '无法核验当前源码身份。'}
    return [string]$digest
}
Assert-OrdinaryPath $inputRoot
Assert-OrdinaryPath $ReferenceDir
Assert-OutputTree $outputRoot
$toolRoot=Join-Path $PSScriptRoot 'ready-to-run'
$lockPath=Join-Path $toolRoot 'compiler.lock.json'
$lock=Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
if ($lock.schemaVersion -ne 1 -or $lock.package -cne 'Microsoft.NETCore.App.Crossgen2.win-x64' -or
    $lock.version -cne '6.0.7' -or $lock.runtimeIdentifier -cne 'win-x64' -or $lock.packageSha256 -cnotmatch '^[a-f0-9]{64}$') {throw '预编译器锁不符合支持契约。'}
$compilerLockHash=File-Hash $lockPath
$sourceDigest=Get-SourceDigest
Invoke-Checked 'node' @((Join-Path $repository 'scripts/restore-build-references.mjs'),'--verify','--output',$ReferenceDir)
$referenceLockHash=File-Hash (Join-Path $ReferenceDir 'references.lock.json')
$referenceNames=@((Get-Content -LiteralPath (Join-Path $ReferenceDir 'references.lock.json') -Raw | ConvertFrom-Json).files | ForEach-Object {$_.name})
$names=@('MystiaStewardCompanion.BepInEx.dll','MystiaStewardCompanion.Business.dll','MystiaStewardCompanion.Contracts.dll','MystiaStewardCompanion.Worker.dll')
$inputFiles=@($names | ForEach-Object {[pscustomobject]@{name=$_;sha256=File-Hash (Join-Path $inputRoot $_)}})
$original=Join-Path $inputRoot $names[0]
$auditProject=Join-Path $toolRoot 'ReadyToRunAudit.csproj'
Invoke-Checked 'dotnet' @('build',$auditProject,'-c','Release','-p:NuGetAudit=false','--nologo','-v:q')
$auditDll=Join-Path $toolRoot 'bin/Release/net6.0/ReadyToRunAudit.dll'
function Audit-Assembly([string]$Candidate) {
    $json=& dotnet $auditDll verify $original $Candidate
    if ($LASTEXITCODE -ne 0) {throw '原IL与预编译程序集完整语义校验失败。'}
    return ($json | ConvertFrom-Json)
}
function Verify-Output([string]$Directory) {
    $proof=Get-Content -LiteralPath (Join-Path $Directory 'ready-to-run-verification.json') -Raw | ConvertFrom-Json
    if ($proof.schemaVersion -ne 1 -or $proof.compilerLockSha256 -cne $compilerLockHash -or
        $proof.referenceLockSha256 -cne $referenceLockHash -or $proof.compilerVersion -cne $lock.version -or
        $proof.sourceDigest -cne $sourceDigest -or $proof.sourceDigest -cne (Get-SourceDigest) -or
        $proof.runtimeIdentifier -cne 'win-x64' -or $proof.inputFiles.Count -ne $names.Count) {throw '预编译证明与当前工具/引用不符。'}
    for($index=0;$index -lt $names.Count;$index++) {
        if ($proof.inputFiles[$index].name -cne $inputFiles[$index].name -or
            $proof.inputFiles[$index].sha256 -cne $inputFiles[$index].sha256 -or
            $proof.inputFiles[$index].sha256 -cne (File-Hash (Join-Path $inputRoot $names[$index]))) {throw '预编译输入已变化，请重新构建。'}
    }
    $candidate=Join-Path $Directory $names[0]
    if ((File-Hash $candidate) -cne $proof.outputSha256) {throw '预编译产物与证明摘要不符。'}
    $null=Audit-Assembly $candidate
    return [pscustomobject]@{Mode='Verified';ModPath=$candidate;CandidateSha256=$proof.outputSha256;InputFiles=$inputFiles;Runtime='6.0.7';Rid='win-x64'}
}
if ($VerifyOnly) {$result=Verify-Output $outputRoot; $global:LASTEXITCODE=0; return $result}

$restoreProject=Join-Path $toolRoot 'RestoreCompiler.csproj'
[xml]$restoreDefinition=Get-Content -LiteralPath $restoreProject -Raw
if ($restoreDefinition.Project.ItemGroup.PackageDownload.Version -cne ('['+$lock.version+']')) {throw '恢复项目与编译器版本锁不符。'}
$restoreIntermediate=Join-Path $toolRoot 'obj/compiler-restore/'
Invoke-Checked 'dotnet' @('restore',$restoreProject,'--source',[string]$lock.source,'-p:NuGetAudit=false',('-p:MSBuildProjectExtensionsPath='+$restoreIntermediate))
$assets=Get-Content -LiteralPath (Join-Path $toolRoot 'obj/compiler-restore/project.assets.json') -Raw | ConvertFrom-Json
$packageRoot=Join-Path $assets.project.restore.packagesPath ($lock.package.ToLowerInvariant()+'/'+$lock.version)
Assert-OrdinaryPath $packageRoot
$archivePath=Join-Path $packageRoot ($lock.package.ToLowerInvariant()+'.'+$lock.version+'.nupkg')
if ((Get-Item -LiteralPath $archivePath).Length -ne $lock.packageSize -or (File-Hash $archivePath) -cne $lock.packageSha256) {throw '官方编译器包大小或摘要不符。'}
$compilerTools=Join-Path $packageRoot 'tools'
# 不仅信任NuGet的已解压标记：执行之前逐项与锁定原包比对，缓存篡改或残留不能进入编译。
$archive=[IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $expected=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($entry in $archive.Entries) {
        if (-not $entry.FullName.StartsWith('tools/',[StringComparison]::Ordinal) -or $entry.FullName.EndsWith('/')) {continue}
        $relative=$entry.FullName.Substring(6)
        if ($relative.Contains('..') -or $relative.Contains('\') -or [IO.Path]::IsPathRooted($relative) -or -not $expected.Add($relative)) {throw '编译器包工具路径无效。'}
        $cached=Join-Path $compilerTools $relative
        Assert-OrdinaryPath ([IO.Path]::GetDirectoryName($cached))
        $stream=$entry.Open()
        try {$digest=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)).ToLowerInvariant()}
        finally {$stream.Dispose()}
        if ((File-Hash $cached) -cne $digest) {throw "编译器缓存与锁定原包不符：$relative"}
    }
    foreach($file in Get-ChildItem -LiteralPath $compilerTools -Recurse -File -Force) {
        $relative=[IO.Path]::GetRelativePath($compilerTools,$file.FullName).Replace('\','/')
        if (-not $expected.Contains($relative)) {throw '编译器缓存含原包外文件。'}
    }
} finally {$archive.Dispose()}

$stage=Join-Path $inputRoot ('ready-to-run.staging-'+[Guid]::NewGuid().ToString('N'))
$backup=Join-Path $inputRoot ('ready-to-run.backup-'+[Guid]::NewGuid().ToString('N'))
$moved=$false
try {
    Assert-OutputTree $stage
    [void][IO.Directory]::CreateDirectory($stage)
    $candidate=Join-Path $stage $names[0]
    # Crossgen2 6.0.7响应文件是一行一个完整参数；不要添加shell引号，空格属于该行路径本身。
    $arguments=[Collections.Generic.List[string]]::new()
    foreach($argument in @($original,('--out:'+$candidate),'-O','--targetos:windows','--targetarch:x64','--parallelism:2')) {$arguments.Add($argument)}
    $seen=[Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach($folder in @($compilerTools,$inputRoot,$ReferenceDir)) {
        foreach($file in Get-ChildItem -LiteralPath $folder -File -Filter '*.dll' | Sort-Object Name) {
            # 输入目录仅允许成套三个依赖，避免旧bin中未受证明覆盖的残留DLL影响编译。
            if ($folder -ceq $inputRoot -and $file.Name -cnotin $names) {continue}
            # 正式引用也按锁文件白名单取用，目录中额外放入的程序集不能隐式参与预编译。
            if ($folder -ceq $ReferenceDir -and $file.Name -cnotin $referenceNames) {continue}
            try {$assembly=[Reflection.AssemblyName]::GetAssemblyName($file.FullName)} catch [BadImageFormatException] {continue}
            if ($assembly.Name -ceq 'MystiaStewardCompanion.BepInEx' -or -not $seen.Add($assembly.Name)) {continue}
            $arguments.Add('-r:'+$file.FullName)
        }
    }
    if (@($arguments | Where-Object {$_ -match '[\r\n\x00]'}).Count -ne 0) {throw '编译参数路径含非法换行。'}
    $response=Join-Path $stage 'compile.rsp'
    [IO.File]::WriteAllLines($response,$arguments)
    & (Join-Path $compilerTools 'crossgen2.exe') ('@'+$response) *> (Join-Path $stage 'compile.log')
    if ($LASTEXITCODE -ne 0) {throw ('离线预编译失败：'+(Get-Content -LiteralPath (Join-Path $stage 'compile.log') -Tail 20 | Out-String))}
    $audit=Audit-Assembly $candidate
    $proof=[ordered]@{schemaVersion=1;sourceDigest=$sourceDigest;compilerVersion=$lock.version;runtimeIdentifier='win-x64';compilerLockSha256=$compilerLockHash;
        referenceLockSha256=$referenceLockHash;inputFiles=$inputFiles;outputSha256=File-Hash $candidate;audit=$audit}
    $proof | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $stage 'ready-to-run-verification.json') -Encoding utf8
    $null=Verify-Output $stage
    Assert-OutputTree $outputRoot
    Assert-OutputTree $backup
    if (Test-Path -LiteralPath $outputRoot) {Move-Item -LiteralPath $outputRoot -Destination $backup; $moved=$true}
    Move-Item -LiteralPath $stage -Destination $outputRoot
    $result=Verify-Output $outputRoot
    if ($moved) {
        # 新输出已完整复核；清理旧备份失败不能把已部分删除的备份再恢复成活动产物。
        $moved=$false
        Assert-OutputTree $backup
        Remove-Item -LiteralPath $backup -Recurse -Force
    }
    $global:LASTEXITCODE=0
    $result
} catch {
    # 保留失败stage和原输出供排查；只有确实搬走旧输出且新输出尚未就位时原路恢复。
    if ($moved) {
        if (Test-Path -LiteralPath $outputRoot) {Assert-OutputTree $outputRoot; Move-Item -LiteralPath $outputRoot -Destination $stage}
        Move-Item -LiteralPath $backup -Destination $outputRoot
    }
    throw
}
