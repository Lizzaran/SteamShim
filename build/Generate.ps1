[CmdletBinding()]
param(
    [string]$DotNetExecutable = 'dotnet',
    [string]$ArtifactsDirectory = '',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$taskRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
. (Join-Path $PSScriptRoot 'Artifacts.ps1')
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $taskRoot 'artifacts' }
$layout = Get-ArtifactsLayout -RepositoryRoot $taskRoot -Root $ArtifactsDirectory
$ArtifactsDirectory = $layout.Root
$localDotNet = Join-Path $taskRoot '.dotnet\dotnet.exe'
if ($DotNetExecutable -eq 'dotnet' -and (Test-Path -LiteralPath $localDotNet)) { $DotNetExecutable = $localDotNet }
$reportDirectory = $layout.GenerationReports
$cachePath = $layout.GenerationCache
$null = New-Item -ItemType Directory -Force $reportDirectory,(Split-Path -Parent $cachePath)
$savedReports = $env:STEAMSHIM_GENERATION_REPORTS
$savedPythonCache = $env:PYTHONDONTWRITEBYTECODE
$env:STEAMSHIM_GENERATION_REPORTS = $reportDirectory
$env:PYTHONDONTWRITEBYTECODE = '1'
Push-Location $taskRoot
try {
    $sdk = & $DotNetExecutable --version
    if ($LASTEXITCODE -ne 0) { throw 'Unable to select the .NET SDK.' }
    $inputs = @(
        'build\Generate.ps1','build\BuildSupport.ps1','build\Format.ps1','Directory.Build.props','global.json',
        'tools\internal\generate.py','tools\internal\generate_legacy.py','tools\internal\generate_flat_registry.py','tools\internal\pe_image.py',
        'tools\internal\steam_abi.py','tools\internal\steam_catalog.py','tools\internal\steam_sdk.py',
        'tools\internal\steam_sources.py','tools\internal\import_catalog.py',
        '.editorconfig','.csharpierignore','.csharpierrc.json',
        '.config\dotnet-tools.json'
    ) | ForEach-Object { Join-Path $taskRoot $_ }
    $inputs += @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'build\metadata') -File -Filter '*.json' | ForEach-Object FullName)
    $partnerExtracted = Join-Path $layout.Cache 'partner-sdk\extracted'
    $partnerReport = Join-Path $layout.Reports 'partner-sdk\releases.json'
    if (Test-Path -LiteralPath $partnerReport -PathType Leaf) {
        $inputs += $partnerReport
    }
    if (Test-Path -LiteralPath $partnerExtracted -PathType Container) {
        $inputs += @(Get-ChildItem -LiteralPath $partnerExtracted -Recurse -File -Filter 'steam_api*.dll' |
            Where-Object { $_.Directory.Name -in @('win64','win32') } |
            ForEach-Object FullName)
    }
    $inputs += @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'src\SteamShim.Native\Interfaces\Legacy') -File -Filter '*.cs' | ForEach-Object FullName)
    $names = @()
    $baseCatalog = Get-Content -LiteralPath (Join-Path $taskRoot 'build\metadata\steam-methods.json') -Raw | ConvertFrom-Json
    $names += @($baseCatalog | Select-Object -ExpandProperty interface -Unique)
    $importedCatalogPath = Join-Path $taskRoot 'build\metadata\imported-methods.json'
    if (Test-Path -LiteralPath $importedCatalogPath) {
        $importedCatalog = Get-Content -LiteralPath $importedCatalogPath -Raw | ConvertFrom-Json
        $names += @($importedCatalog.interfaces.PSObject.Properties.Name)
    }
    $names = @($names | Sort-Object -Unique)
    $outputs = @($names | ForEach-Object { Join-Path $taskRoot "src\SteamShim.Native\Generated\$_.g.cs" }) + @(
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\InterfaceRouting.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\InterfaceIndex.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\TolerantInterfaces.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\X86TolerantInterfaces.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\FlatSlotRegistry.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\LegacyInterfaces.g.cs'),
        (Join-Path $reportDirectory 'implementation-coverage.json'),
        (Join-Path $reportDirectory 'msvc-overload-corrections.json'),
        (Join-Path $reportDirectory 'abi-gates.json'),
        (Join-Path $reportDirectory 'legacy-coverage.json')
    )
    $cached = $false
    if (Test-Path -LiteralPath $cachePath) {
        try {
            $record = Get-Content -LiteralPath $cachePath -Raw | ConvertFrom-Json
            $cached = $record.inputs -eq (Get-BuildFingerprint $inputs @($sdk)) -and
                $record.outputs -eq (Get-BuildFingerprint $outputs)
        } catch { $cached = $false }
    }
    if ($cached) {
        Write-Host 'ABI adapters unchanged; reused verified generated sources.'
    } else {
        Invoke-SourceGeneration $taskRoot $partnerExtracted $partnerReport
    }
    & (Join-Path $PSScriptRoot 'Format.ps1') -DotNetExecutable $DotNetExecutable -NoRestore:$NoRestore
    foreach ($path in $outputs) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing generated output: $path" }
    }
    $record = [ordered]@{
        inputs = Get-BuildFingerprint $inputs @($sdk)
        outputs = Get-BuildFingerprint $outputs
        cached = $cached
    }
    [IO.File]::WriteAllText($cachePath,($record | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
} finally {
    Pop-Location
    $env:STEAMSHIM_GENERATION_REPORTS = $savedReports
    $env:PYTHONDONTWRITEBYTECODE = $savedPythonCache
}
