[CmdletBinding()]
param(
    [string] $SdkDirectory = '',
    [string] $Label = '',
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $SkipTest,
    [switch] $DryRun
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
    if ([string]::IsNullOrWhiteSpace($SdkDirectory)) {
        throw '-SdkDirectory <dir> is required for the Import task.'
    }
    if ([string]::IsNullOrWhiteSpace($Label)) {
        throw '-Label <label> is required for the Import task.'
    }
    $label = $Label.Trim()
    if ($label -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') {
        throw "Import label '$label' must use letters, digits, '.', '_' or '-'."
    }
    $sdkPath = (Resolve-Path -LiteralPath $SdkDirectory -ErrorAction Stop).ProviderPath
    if (!(Test-Path -LiteralPath $sdkPath -PathType Container)) {
        throw "Import SDK directory is not a directory: $sdkPath"
    }
    if (@(Get-ChildItem -LiteralPath $sdkPath -Recurse -File -Filter 'isteam*.h').Count -eq 0) {
        throw "No isteam*.h headers found under $sdkPath."
    }
    $manifestPath = Join-Path $taskRoot 'build/metadata/sdk-sources.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $existingSnapshot = @($manifest.snapshots | Where-Object { $_.label -eq $label })
    if ($existingSnapshot.Count -gt 0 -and $existingSnapshot[0].local -ne $true) {
        throw "Import label '$label' is reserved by build/metadata/sdk-sources.json."
    }

    $importArguments = @(
        (Join-Path $taskRoot 'tools/internal/import_catalog.py'),
        '--sdk', $sdkPath,
        '--label', $label
    )
    $registerArguments = @(
        (Join-Path $taskRoot 'tools/internal/register_snapshot.py'),
        '--sdk', $sdkPath,
        '--label', $label
    )
    $registerDryRun = $registerArguments + '--dry-run'
    if ($DryRun) {
        Invoke-Checked python $registerDryRun
        $importArguments += '--dry-run'
        Invoke-Checked python $importArguments
        Write-Host 'Dry run only; metadata, evidence, manifest, cache and generated sources were not changed.'
        return
    }

    Invoke-Checked python $registerDryRun
    $metadataPaths = @(
        (Join-Path $taskRoot 'build/metadata/imported-methods.json'),
        (Join-Path $taskRoot 'build/metadata/abi-history.json'),
        (Join-Path $taskRoot 'build/metadata/sdk-sources.json')
    )
    $cacheRoot = $layout.SdkHeaders
    $cacheTarget = Join-Path $cacheRoot $label
    $generatedRoot = Join-Path $taskRoot 'src/SteamShim.Native/Generated'
    $generationCache = $layout.GenerationCache
    $backupRoot = Join-Path ([IO.Path]::GetTempPath()) ("SteamShim import backup " + [guid]::NewGuid().ToString('N'))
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
        $cacheExisted = Test-Path -LiteralPath $cacheTarget -PathType Container
        if ($cacheExisted) {
            Copy-Item -LiteralPath $cacheTarget -Destination (Join-Path $backupRoot 'cache') -Recurse -Force
        }
        # Generation runs before the verification stage and replaces the
        # checked-in generated sources and the generation fingerprint cache.
        $generatedExisted = Test-Path -LiteralPath $generatedRoot -PathType Container
        if ($generatedExisted) {
            Copy-Item -LiteralPath $generatedRoot -Destination (Join-Path $backupRoot 'Generated') -Recurse -Force
        }
        $generationCacheExisted = Test-Path -LiteralPath $generationCache -PathType Leaf
        if ($generationCacheExisted) {
            Copy-Item -LiteralPath $generationCache -Destination (Join-Path $backupRoot 'generation-cache.json') -Force
        }
        try {
            Invoke-Checked python $importArguments
            Invoke-Checked python $registerArguments
            Invoke-Checked python @(
                (Join-Path $taskRoot 'tools/internal/derive_abi_history.py'),
                '--download'
            )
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
            if (Test-Path -LiteralPath $cacheTarget) {
                Remove-Item -LiteralPath $cacheTarget -Recurse -Force
            }
            if ($cacheExisted) {
                Copy-Item -LiteralPath (Join-Path $backupRoot 'cache') -Destination $cacheTarget -Recurse -Force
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
