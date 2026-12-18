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
        (Join-Path $taskRoot 'tools/import_catalog.py'),
        '--sdk', $sdkPath,
        '--label', $label
    )
    $registerArguments = @(
        (Join-Path $taskRoot 'tools/register_snapshot.py'),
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
    Invoke-Checked python $importArguments
    Invoke-Checked python $registerArguments
    Invoke-Checked python @(
        (Join-Path $taskRoot 'tools/derive_abi_history.py'),
        '--download'
    )
    if ($SkipTest) {
        & (Join-Path $PSScriptRoot 'Generate.ps1')
    } else {
        & (Join-Path $PSScriptRoot 'Verify.ps1') -Configuration $Configuration
    }
} finally {
    Pop-Location
    $env:PYTHONDONTWRITEBYTECODE = $savedPythonCache
}
