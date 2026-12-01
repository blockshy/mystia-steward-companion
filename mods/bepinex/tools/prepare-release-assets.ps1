#requires -Version 7.5

<#
.SYNOPSIS
    为一次不可覆盖的 GitHub Release 生成最终元数据和校验和。

.DESCRIPTION
    校验两个 Windows 分发包和可选的两种 Android APK，按文件名生成 SHA256SUMS.txt。
    先在独占目录校验完整摘要，再替换正式文件，失败时保留上一次可用结果。
#>
param(
    [Parameter(Mandatory = $true)][string]$Tag,
    [string]$Title = "",
    [Parameter(Mandatory = $true)][string]$NotesFile,
    [Parameter(Mandatory = $true)][string]$TargetCommitSha,
    [switch]$RequireAndroid,
    [string]$Repo = "blockshy/mystia-steward-companion"
)

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest

$ToolDir = $PSScriptRoot
$ModRoot = (Resolve-Path (Join-Path $ToolDir "..")).Path
$RepoRoot = (Resolve-Path (Join-Path $ModRoot "../..")).Path
$DistRoot = Join-Path $ModRoot "dist"
$CommonScript = Join-Path $ToolDir "release-common.ps1"
. $CommonScript

function Assert-MystiaMetadataDestinations {
    param([Parameter(Mandatory = $true)][string]$DistRoot)

    foreach ($Name in @(


        $script:MystiaReleaseChecksumsName
    )) {
        $Path = Join-Path $DistRoot $Name
        if (-not (Test-Path -LiteralPath $Path)) {
            continue
        }

        $Item = Get-Item -LiteralPath $Path -Force
        if (-not $Item.PSIsContainer -and
            ($Item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -eq 0) {
            continue
        }

        throw "Existing release metadata destination must be a regular file: $Path"
    }
}

function Assert-NoMystiaMetadataTransactions {
    param([Parameter(Mandatory = $true)][string]$DistRoot)

    $Pending = @(
        Get-ChildItem -LiteralPath $DistRoot -Force |
            Where-Object { $_.Name -clike ".release-metadata-*" }
    )
    if ($Pending.Count -gt 0) {
        throw "Pending release metadata transaction requires manual inspection: $($Pending[0].FullName)"
    }
}

function Resolve-MystiaPreparedAssetPath {
    param(
        [Parameter(Mandatory = $true)][string]$DistRoot,
        [Parameter(Mandatory = $true)][string]$StagingRoot,
        [Parameter(Mandatory = $true)][string]$Name
    )

    if ($Name -cin @(


        $script:MystiaReleaseChecksumsName
    )) {
        return Join-Path $StagingRoot $Name
    }

    return Join-Path $DistRoot $Name
}

function Assert-MystiaStagedMetadata {
    param(
        [Parameter(Mandatory = $true)][string]$DistRoot,
        [Parameter(Mandatory = $true)][string]$StagingRoot,
        [Parameter(Mandatory = $true)][bool]$IncludeAndroid
    )

    $ChecksumsPath = Resolve-MystiaRequiredFile `
        -Path (Join-Path $StagingRoot $script:MystiaReleaseChecksumsName) `
        -Label "staged release checksum list"

    $PayloadNames = @(Get-MystiaPayloadAssetNames -IncludeAndroid $IncludeAndroid)
    $Lines = @(
        Get-Content -LiteralPath $ChecksumsPath |
            Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    )
    if ($Lines.Count -ne $PayloadNames.Count) {
        throw "Staged checksum entry count mismatch. Expected $($PayloadNames.Count), actual $($Lines.Count)."
    }

    $ExpectedNames = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::Ordinal
    )
    foreach ($Name in $PayloadNames) {
        [void]$ExpectedNames.Add($Name)
    }
    $Seen = [System.Collections.Generic.HashSet[string]]::new(
        [System.StringComparer]::Ordinal
    )
    foreach ($Line in $Lines) {
        if ($Line -cnotmatch '^([0-9a-f]{64})  ([A-Za-z0-9._-]+)$') {
            throw "Invalid staged SHA256SUMS entry: $Line"
        }
        $ExpectedHash = $Matches[1]
        $Name = $Matches[2]
        if (-not $ExpectedNames.Contains($Name) -or -not $Seen.Add($Name)) {
            throw "Unexpected or duplicate staged checksum asset: $Name"
        }
        $AssetPath = Resolve-MystiaPreparedAssetPath `
            -DistRoot $DistRoot `
            -StagingRoot $StagingRoot `
            -Name $Name
        $AssetPath = Resolve-MystiaRequiredFile -Path $AssetPath -Label "staged release asset"
        $ActualHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $AssetPath).Hash.ToLowerInvariant()
        if ($ActualHash -cne $ExpectedHash) {
            throw "Staged checksum mismatch for $Name. Expected $ExpectedHash, actual $ActualHash."
        }
    }
    if ($Seen.Count -ne $ExpectedNames.Count) {
        throw "Staged checksum list does not cover every release payload."
    }
}

# 校验和文件经独占暂存、验证和备份后再替换；失败保全原件。
function Commit-MystiaPreparedMetadata {
    param(
        [Parameter(Mandatory = $true)][string]$DistRoot,
        [Parameter(Mandatory = $true)][string]$TransactionRoot,
        [Parameter(Mandatory = $true)][bool]$IncludeAndroid
    )

    $StagingRoot = Join-Path $TransactionRoot "staging"
    $BackupRoot = Join-Path $TransactionRoot "backup"
    [void](New-Item -ItemType Directory -Path $BackupRoot)
    $Names = @(


        $script:MystiaReleaseChecksumsName
    )
    foreach ($Name in $Names) {
        [void](Resolve-MystiaRequiredFile `
            -Path (Join-Path $StagingRoot $Name) `
            -Label "staged release metadata")
    }

    $BackedUpNames = [System.Collections.Generic.List[string]]::new()
    $CommittedNames = [System.Collections.Generic.List[string]]::new()
    $CommitValidated = $false
    try {
        foreach ($Name in $Names) {
            $DestinationPath = Join-Path $DistRoot $Name
            if (Test-Path -LiteralPath $DestinationPath) {
                [System.IO.File]::Move($DestinationPath, (Join-Path $BackupRoot $Name))
                $BackedUpNames.Add($Name)
            }
            [System.IO.File]::Move((Join-Path $StagingRoot $Name), $DestinationPath)
            $CommittedNames.Add($Name)
        }

        Assert-MystiaPreparedChecksums -DistRoot $DistRoot -IncludeAndroid $IncludeAndroid
        $CommitValidated = $true
    }
    catch {
        $PreparationError = $_
        $RollbackErrors = [System.Collections.Generic.List[string]]::new()
        for ($Index = $CommittedNames.Count - 1; $Index -ge 0; $Index--) {
            $Name = $CommittedNames[$Index]
            $DestinationPath = Join-Path $DistRoot $Name
            try {
                if (Test-Path -LiteralPath $DestinationPath) {
                    Remove-Item -LiteralPath $DestinationPath -Force
                }
            }
            catch {
                $RollbackErrors.Add("remove new $Name`: $($_.Exception.Message)")
            }
        }
        for ($Index = $BackedUpNames.Count - 1; $Index -ge 0; $Index--) {
            $Name = $BackedUpNames[$Index]
            try {
                [System.IO.File]::Move(
                    (Join-Path $BackupRoot $Name),
                    (Join-Path $DistRoot $Name)
                )
            }
            catch {
                $RollbackErrors.Add("restore old $Name`: $($_.Exception.Message)")
            }
        }
        if ($RollbackErrors.Count -gt 0) {
            throw @(
                "Release metadata commit failed and rollback was incomplete.",
                "Preparation error: $($PreparationError.Exception.Message)",
                "Rollback errors:",
                ($RollbackErrors -join [Environment]::NewLine)
            ) -join [Environment]::NewLine
        }

        throw $PreparationError
    }

    if ($CommitValidated) {
        Remove-Item -LiteralPath $BackupRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Push-Location $RepoRoot
try {
    if ($Repo -cnotmatch '^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
        throw "Invalid GitHub repository slug: $Repo"
    }

    $Node = Get-MystiaCommand -Name "node" -InstallHint "Install the repository-locked Node.js version."
    Invoke-MystiaChecked -FilePath $Node -Arguments @(
        (Join-Path $RepoRoot "scripts/check-build-toolchain.mjs"),
        "release-tools"
    )

    $Version = Get-MystiaVersionFromTag -Tag $Tag
    $Channel = Get-MystiaReleaseChannel -Version $Version
    if ($RequireAndroid -and $Channel -cne "stable") {
        throw "RequireAndroid is reserved for canonical stable releases. Actual channel: $Channel"
    }
    Assert-MystiaProjectVersion -RepoRoot $RepoRoot -ExpectedVersion $Version
    $TargetCommitSha = Assert-MystiaTargetCommit -RepoRoot $RepoRoot -TargetCommitSha $TargetCommitSha

    if ([string]::IsNullOrWhiteSpace($Title)) {
        $Title = $Tag
    }
    if ($Title.Trim() -cne $Title) {
        throw "Release title must not contain leading or trailing whitespace."
    }
    if ([System.Text.Encoding]::UTF8.GetByteCount($Title) -gt 512) {
        throw "Release title exceeds 512 UTF-8 bytes."
    }
    $Notes = Read-MystiaReleaseNotes -NotesFile $NotesFile

    if (-not (Test-Path -LiteralPath $DistRoot -PathType Container)) {
        throw "Release dist directory does not exist: $DistRoot"
    }
    $DistItem = Get-Item -LiteralPath $DistRoot -Force
    if (($DistItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Release dist must be a real directory, not a symlink or reparse point: $DistRoot"
    }

    [void](Resolve-MystiaRequiredFile -Path (Join-Path $DistRoot $script:MystiaReleasePackageName) -Label "Mod package")
    [void](Resolve-MystiaRequiredFile -Path (Join-Path $DistRoot $script:MystiaReleaseCompanionName) -Label "Windows standalone package")
    # 元数据生成前核对独立包目录标记和两 ZIP 的实际载荷，不能仅凭非空文件生成发布摘要。
    Assert-MystiaWindowsPackagePair -ModPackageZip (Join-Path $DistRoot $script:MystiaReleasePackageName) `
        -StandaloneZip (Join-Path $DistRoot $script:MystiaReleaseCompanionName) -RepositoryRoot $RepoRoot `
        -ExpectedVersion $Version -ExpectedCommit $TargetCommitSha

    $PresentAndroid = @(
        $script:MystiaReleaseAndroidNames |
            Where-Object { Test-Path -LiteralPath (Join-Path $DistRoot $_) -PathType Leaf }
    )
    $UnexpectedAndroid = @(
        Get-ChildItem -LiteralPath $DistRoot -Filter "mystia-steward-companion-android-*.apk" -File |
            Where-Object { $script:MystiaReleaseAndroidNames -notcontains $_.Name }
    )
    if ($UnexpectedAndroid.Count -gt 0) {
        throw "Unexpected canonical Android APK asset: $($UnexpectedAndroid[0].Name)"
    }
    if ($RequireAndroid -and $PresentAndroid.Count -ne $script:MystiaReleaseAndroidNames.Count) {
        throw "Official releases require exactly the arm64-v8a and armeabi-v7a APK assets."
    }
    if (-not $RequireAndroid -and $PresentAndroid.Count -notin @(0, $script:MystiaReleaseAndroidNames.Count)) {
        throw "Android release assets must be absent or contain both canonical ABI APKs."
    }
    $IncludeAndroid = $PresentAndroid.Count -eq $script:MystiaReleaseAndroidNames.Count
    foreach ($Name in $PresentAndroid) {
        [void](Resolve-MystiaRequiredFile -Path (Join-Path $DistRoot $Name) -Label "Android APK")
    }

    Assert-MystiaMetadataDestinations -DistRoot $DistRoot
    Assert-NoMystiaMetadataTransactions -DistRoot $DistRoot
    $TransactionRoot = Join-Path `
        $DistRoot `
        ".release-metadata-$([Guid]::NewGuid().ToString('N'))"
    $StagingRoot = Join-Path $TransactionRoot "staging"
    try {
        [void](New-Item -ItemType Directory -Path $StagingRoot)
        $TransactionItem = Get-Item -LiteralPath $TransactionRoot -Force
        if (($TransactionItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw "Release metadata transaction root must be a real directory: $TransactionRoot"
        }

        $PayloadNames = @(Get-MystiaPayloadAssetNames -IncludeAndroid $IncludeAndroid)
        $ChecksumLines = @(
            $PayloadNames |
                Sort-Object -CaseSensitive |
                ForEach-Object {
                    $Path = Resolve-MystiaPreparedAssetPath `
                        -DistRoot $DistRoot `
                        -StagingRoot $StagingRoot `
                        -Name $_
                    $Path = Resolve-MystiaRequiredFile -Path $Path -Label "staged release asset"
                    $Hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash.ToLowerInvariant()
                    "$Hash  $_"
                }
        )
        Write-MystiaUtf8WithoutBom `
            -Path (Join-Path $StagingRoot $script:MystiaReleaseChecksumsName) `
            -Content (($ChecksumLines -join "`n") + "`n")

        Assert-MystiaStagedMetadata `
            -DistRoot $DistRoot `
            -StagingRoot $StagingRoot `
            -IncludeAndroid $IncludeAndroid
        Assert-MystiaMetadataDestinations -DistRoot $DistRoot
        Commit-MystiaPreparedMetadata `
            -DistRoot $DistRoot `
            -TransactionRoot $TransactionRoot `
            -IncludeAndroid $IncludeAndroid
    }
    finally {
        if (Test-Path -LiteralPath $TransactionRoot) {
            $BackupRoot = Join-Path $TransactionRoot "backup"
            $HasRetainedBackup =
                (Test-Path -LiteralPath $BackupRoot -PathType Container) -and
                @(Get-ChildItem -LiteralPath $BackupRoot -Force).Count -gt 0
            if ($HasRetainedBackup) {
                Write-Warning "Release metadata rollback backup was retained for manual recovery: $BackupRoot"
            }
            else {
                Remove-Item -LiteralPath $TransactionRoot -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    Write-Host ""
    Write-Host "Release assets prepared for $Tag at commit $TargetCommitSha" -ForegroundColor Green
    foreach ($Name in (Get-MystiaReleaseAssetNames -IncludeAndroid $IncludeAndroid)) {
        Write-Host "  - $Name"
    }
}
finally {
    Pop-Location
}
