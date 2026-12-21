[CmdletBinding()]
param(
    [string] $SdkRoot = '',
    [string[]] $Version = @(),
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $SkipTest,
    [switch] $DryRun,
    [switch] $Refresh
)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
. (Join-Path $PSScriptRoot 'Artifacts.ps1')
$layout = Get-ArtifactsLayout -RepositoryRoot $taskRoot
$savedPythonCache = $env:PYTHONDONTWRITEBYTECODE
$env:PYTHONDONTWRITEBYTECODE = '1'
Push-Location $taskRoot
try {
    if ([string]::IsNullOrWhiteSpace($SdkRoot)) {
        $SdkRoot = Join-Path $layout.Cache 'partner-sdk/extracted'
    }
    $sdkRootPath = (Resolve-Path -LiteralPath $SdkRoot -ErrorAction Stop).ProviderPath
    if (!(Test-Path -LiteralPath $sdkRootPath -PathType Container)) {
        throw "Partner SDK cache is not a directory: $sdkRootPath"
    }
    $manifestPath = Join-Path $taskRoot 'build/metadata/sdk-sources.json'
    $inventory = Get-Content -LiteralPath (Join-Path $taskRoot 'build/metadata/partner-releases.json') -Raw | ConvertFrom-Json
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $existing = @{}
    foreach ($snapshot in $manifest.snapshots) {
        $existing[$snapshot.label] = $snapshot
    }
    $importedPath = Join-Path $taskRoot 'build/metadata/imported-methods.json'
    $importedLabels = @{}
    if (Test-Path -LiteralPath $importedPath -PathType Leaf) {
        $importedDocument = Get-Content -LiteralPath $importedPath -Raw | ConvertFrom-Json
        foreach ($source in $importedDocument.sources) {
            $importedLabels[[string]$source.label] = $true
        }
    }
    $requested = @{}
    foreach ($value in $Version) {
        $label = $value.Trim()
        if ($label -and !@($inventory.releases | Where-Object { $_.label -eq $label }).Count) {
            throw "Unknown partner SDK release '$label'."
        }
        $requested[$label] = $true
    }

    $candidates = [Collections.Generic.List[object]]::new()
    foreach ($release in $inventory.releases) {
        $label = [string]$release.label
        if ($requested.Count -gt 0 -and !$requested.ContainsKey($label)) {
            continue
        }
        $snapshot = $existing[$label]
        if ($null -ne $snapshot -and !(Test-LocalSdkSnapshot $snapshot)) {
            # Reviewed archive snapshots are imported below from their verified cache.
            continue
        }
        if ($importedLabels.ContainsKey($label) -and !$Refresh) {
            continue
        }
        $directory = Join-Path $sdkRootPath $label
        if (!(Test-Path -LiteralPath $directory -PathType Container)) {
            if ($requested.ContainsKey($label)) {
                throw "Missing extracted partner SDK for '$label': $directory"
            }
            continue
        }
        if (!@(Get-ChildItem -LiteralPath $directory -File -Recurse -Filter 'isteam*.h').Count) {
            throw "No isteam*.h headers found under $directory."
        }
        $key = if ($label -match '^(\d+)\.(\d+)([a-z]?)$') {
            '{0:D4}.{1:D4}.{2}' -f [int]$Matches[1], [int]$Matches[2], $Matches[3]
        } else {
            'ZZ.' + $label
        }
        $candidates.Add([pscustomobject]@{
            Label = $label
            Directory = $directory
            Key = $key
        })
    }
    $orderedCandidates = @($candidates | Sort-Object Key)
    $archiveCandidates = @(
        $manifest.snapshots | Where-Object {
            (!(Test-LocalSdkSnapshot $_)) -and
            ($requested.Count -eq 0 -or $requested.ContainsKey([string]$_.label)) -and
            (!$importedLabels.ContainsKey([string]$_.label) -or $Refresh)
        }
    )
    if (!$orderedCandidates.Count -and !$archiveCandidates.Count) {
        Write-Host 'No new or local historical partner SDK snapshots to import.'
        return
    }
    $importScript = Join-Path $taskRoot 'tools/internal/import_catalog.py'
    $registerScript = Join-Path $taskRoot 'tools/internal/register_snapshot.py'
    $cacheRoot = $layout.SdkHeaders
    $selectedLocalLabels = @($orderedCandidates | ForEach-Object { $_.Label })
    $localCacheHydration = @(
        Get-MissingLocalSdkCache -Snapshots $manifest.snapshots -SdkRoot $sdkRootPath -CacheRoot $cacheRoot -SkipLabel $selectedLocalLabels -SkipUnavailable:$DryRun
    )
    Write-Host "Partner SDK snapshots: $($orderedCandidates.Count) local, $($archiveCandidates.Count) archive; $($localCacheHydration.Count) missing local cache(s) to reconstruct"
    if ($DryRun) {
        foreach ($candidate in $orderedCandidates) {
            Invoke-Checked python @($importScript, '--sdk', $candidate.Directory, '--label', $candidate.Label, '--include-history', '--baseline-only', '--dry-run')
            Invoke-Checked python @($registerScript, '--sdk', $candidate.Directory, '--label', $candidate.Label, '--partial', '--baseline-only', '--dry-run')
        }
        foreach ($snapshot in $archiveCandidates) {
            $cacheDirectory = Join-Path $cacheRoot ([string]$snapshot.label)
            if (Test-Path -LiteralPath $cacheDirectory -PathType Container) {
                Invoke-Checked python @($importScript, '--sdk', $cacheDirectory, '--label', [string]$snapshot.label, '--include-history', '--baseline-only', '--dry-run')
            } else {
                Write-Host "Would import verified archive snapshot $($snapshot.label) after fetching its header cache."
            }
        }
        Restore-MissingLocalSdkCache -Missing $localCacheHydration -RegisterScript $registerScript -DryRun
        Write-Host 'Dry run only; metadata, evidence, manifest, cache and generated sources were not changed.'
        return
    }

    $metadataPaths = @(
        (Join-Path $taskRoot 'build/metadata/imported-methods.json'),
        (Join-Path $taskRoot 'build/metadata/abi-history.json'),
        $manifestPath
    )
    $generatedRoot = Join-Path $taskRoot 'src/SteamShim.Native/Generated'
    $generationCache = $layout.GenerationCache
    $backupRoot = Join-Path ([IO.Path]::GetTempPath()) ('SteamShim partner import backup ' + [guid]::NewGuid().ToString('N'))
    try {
        $null = New-Item -ItemType Directory -Path $backupRoot
        $saved = @{}
        foreach ($path in $metadataPaths) {
            $name = Split-Path -Leaf $path
            $saved[$path] = Test-Path -LiteralPath $path -PathType Leaf
            if ($saved[$path]) {
                Copy-Item -LiteralPath $path -Destination (Join-Path $backupRoot $name) -Force
            }
        }
        $cacheTargets = [Collections.Generic.List[string]]::new()
        $cacheExisted = @{}
        foreach ($candidate in $orderedCandidates) {
            $target = Join-Path $cacheRoot $candidate.Label
            $cacheTargets.Add($target)
            $cacheExisted[$target] = Test-Path -LiteralPath $target -PathType Container
            if ($cacheExisted[$target]) {
                Copy-Item -LiteralPath $target -Destination (Join-Path $backupRoot ('cache-' + $candidate.Label)) -Recurse -Force
            }
        }
        foreach ($snapshot in $archiveCandidates) {
            $label = [string]$snapshot.label
            $target = Join-Path $cacheRoot $label
            if ($cacheTargets.Contains($target)) {
                continue
            }
            $cacheTargets.Add($target)
            $cacheExisted[$target] = Test-Path -LiteralPath $target -PathType Container
            if ($cacheExisted[$target]) {
                Copy-Item -LiteralPath $target -Destination (Join-Path $backupRoot ('cache-' + $label)) -Recurse -Force
            }
        }
        foreach ($snapshot in $localCacheHydration) {
            $target = $snapshot.Target
            if ($cacheTargets.Contains($target)) {
                continue
            }
            $cacheTargets.Add($target)
            $cacheExisted[$target] = Test-Path -LiteralPath $target -PathType Container
            if ($cacheExisted[$target]) {
                Copy-Item -LiteralPath $target -Destination (Join-Path $backupRoot ('cache-' + $snapshot.Label)) -Recurse -Force
            }
        }
        $generatedExisted = Test-Path -LiteralPath $generatedRoot -PathType Container
        if ($generatedExisted) {
            Copy-Item -LiteralPath $generatedRoot -Destination (Join-Path $backupRoot 'Generated') -Recurse -Force
        }
        $generationCacheExisted = Test-Path -LiteralPath $generationCache -PathType Leaf
        if ($generationCacheExisted) {
            Copy-Item -LiteralPath $generationCache -Destination (Join-Path $backupRoot 'generation-cache.json') -Force
        }
        try {
            Restore-MissingLocalSdkCache -Missing $localCacheHydration -RegisterScript $registerScript
            foreach ($candidate in $orderedCandidates) {
                Write-Host "[partner-import $($candidate.Label)]"
                Invoke-Checked python @($importScript, '--sdk', $candidate.Directory, '--label', $candidate.Label, '--include-history', '--baseline-only')
                Invoke-Checked python @($registerScript, '--sdk', $candidate.Directory, '--label', $candidate.Label, '--partial', '--baseline-only')
            }

            # ABI history compares snapshots in manifest order. Keep that order
            # chronological after inserting historical local snapshots.
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
            $manifest.snapshots = @(
                $manifest.snapshots | Sort-Object @{
                    Expression = {
                        if ($_.label -match '^(\d+)\.(\d+)([a-z]?)$') {
                            '{0:D4}.{1:D4}.{2}' -f [int]$Matches[1], [int]$Matches[2], $Matches[3]
                        } else {
                            'ZZ.' + $_.label
                        }
                    }
                }, @{ Expression = { $_.label } }
            )
            $utf8 = [Text.UTF8Encoding]::new($false)
            $manifestText = (($manifest | ConvertTo-Json -Depth 100) + "`n") -replace "`r`n", "`n"
            [IO.File]::WriteAllText($manifestPath, $manifestText, $utf8)

            Write-Host '[partner-abi-history]'
            Invoke-Checked python @((Join-Path $taskRoot 'tools/internal/derive_abi_history.py'), '--download')
            foreach ($snapshot in $archiveCandidates) {
                $label = [string]$snapshot.label
                $cacheDirectory = Join-Path $cacheRoot $label
                if (!(Test-Path -LiteralPath $cacheDirectory -PathType Container)) {
                    throw "Verified archive header cache is missing for '$label': $cacheDirectory"
                }
                Write-Host "[partner-import archive $label]"
                Invoke-Checked python @($importScript, '--sdk', $cacheDirectory, '--label', $label, '--include-history', '--baseline-only')
            }
            if ($archiveCandidates.Count) {
                # The catalog grew, so regenerate the gates from the complete,
                # already-verified header cache before C# generation.
                Invoke-Checked python @((Join-Path $taskRoot 'tools/internal/derive_abi_history.py'), '--download')
            }
            if ($SkipTest) {
                & (Join-Path $PSScriptRoot 'Generate.ps1')
            } else {
                & (Join-Path $PSScriptRoot 'Verify.ps1') -Configuration $Configuration
            }
        } catch {
            foreach ($path in $metadataPaths) {
                $name = Split-Path -Leaf $path
                if ($saved[$path]) {
                    Copy-Item -LiteralPath (Join-Path $backupRoot $name) -Destination $path -Force
                } elseif (Test-Path -LiteralPath $path) {
                    Remove-Item -LiteralPath $path -Force
                }
            }
            foreach ($target in $cacheTargets) {
                if (Test-Path -LiteralPath $target) {
                    Remove-Item -LiteralPath $target -Recurse -Force
                }
                if ($cacheExisted[$target]) {
                    Copy-Item -LiteralPath (Join-Path $backupRoot ('cache-' + (Split-Path -Leaf $target))) -Destination $target -Recurse -Force
                }
            }
            if (Test-Path -LiteralPath $generatedRoot) {
                Remove-Item -LiteralPath $generatedRoot -Recurse -Force
            }
            if ($generatedExisted) {
                Copy-Item -LiteralPath (Join-Path $backupRoot 'Generated') -Destination $generatedRoot -Recurse -Force
            }
            if (Test-Path -LiteralPath $generationCache) {
                Remove-Item -LiteralPath $generationCache -Force
            }
            if ($generationCacheExisted) {
                $null = New-Item -ItemType Directory -Force -Path (Split-Path -Parent $generationCache)
                Copy-Item -LiteralPath (Join-Path $backupRoot 'generation-cache.json') -Destination $generationCache -Force
            }
            throw
        }
    } finally {
        if (Test-Path -LiteralPath $backupRoot) {
            Remove-Item -LiteralPath $backupRoot -Recurse -Force
        }
    }
} finally {
    Pop-Location
    $env:PYTHONDONTWRITEBYTECODE = $savedPythonCache
}
