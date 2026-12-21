#requires -Version 7.0
# Exercise the real entry point and release assembly with disposable, text-only inputs.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$start = $PWD.Path
$initialArtifacts = $env:ArtifactsRoot
$scratch = Join-Path ([IO.Path]::GetTempPath()) "SteamShim build $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $scratch

function Assert-Build([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

function New-PeFixture([string] $Path, [string] $Architecture = 'x64') {
    $full = [IO.Path]::GetFullPath($Path, $PWD.ProviderPath)
    $directory = Split-Path -Parent $full
    if (!(Test-Path -LiteralPath $directory)) { $null = New-Item -ItemType Directory -Force -Path $directory }
    $bytes = [byte[]]::new(0x100)
    $bytes[0] = 0x4D
    $bytes[1] = 0x5A
    [BitConverter]::GetBytes([uint32]0x80).CopyTo($bytes, 0x3C)
    $bytes[0x80] = 0x50
    $bytes[0x81] = 0x45
    $machine = if ($Architecture -eq 'x86') { [uint16]0x014C } else { [uint16]0x8664 }
    [BitConverter]::GetBytes($machine).CopyTo($bytes, 0x84)
    [IO.File]::WriteAllBytes($full, $bytes)
    return Get-Item -LiteralPath $full
}

function Get-DirectoryFingerprint([string] $Path) {
    $entries = @(Get-ChildItem -LiteralPath $Path -Recurse -File | Sort-Object FullName | ForEach-Object {
        ([IO.Path]::GetRelativePath($Path, $_.FullName) -replace '\\', '/') + ':' +
            (Get-FileHash -LiteralPath $_.FullName).Hash
    })
    return $entries -join "`n"
}

try {
    & python (Join-Path $root 'tools/internal/pe_finalizer_checks.py')
    Assert-Build ($LASTEXITCODE -eq 0) 'PE finalizer configuration checks failed.'

    $build = New-Item -ItemType Directory -Path (Join-Path $scratch 'build')
    $tests = New-Item -ItemType Directory -Path (Join-Path $scratch 'tests')
    $entry = Join-Path $scratch 'steam.ps1'
    $releaseEntry = Join-Path $scratch 'release.ps1'
    $release = Join-Path $scratch 'release'
    foreach ($name in 'steam.ps1', 'build.ps1', 'test.ps1', 'release.ps1', 'update.ps1', 'Directory.Build.props') {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $scratch
    }
    Copy-Item -LiteralPath (Join-Path $root 'build/New-Release.ps1') -Destination $build
    Copy-Item -LiteralPath (Join-Path $root 'build/BuildSupport.ps1') -Destination $build
    Copy-Item -LiteralPath (Join-Path $root 'build/Artifacts.ps1') -Destination $build
    @'
[CmdletBinding()]
param([switch] $SkipGui, [switch] $ForRelease, [switch] $SkipX86, [string] $Configuration)
function New-PeFixture([string]$Path, [string]$Architecture) {
    $full = [IO.Path]::GetFullPath($Path, $PWD.ProviderPath)
    $directory = Split-Path -Parent $full
    if (!(Test-Path -LiteralPath $directory)) { $null = New-Item -ItemType Directory -Force -Path $directory }
    $bytes = [byte[]]::new(0x100)
    $bytes[0] = 0x4D
    $bytes[1] = 0x5A
    [BitConverter]::GetBytes([uint32]0x80).CopyTo($bytes, 0x3C)
    $bytes[0x80] = 0x50
    $bytes[0x81] = 0x45
    $machine = if ($Architecture -eq 'x86') { [uint16]0x014C } else { [uint16]0x8664 }
    [BitConverter]::GetBytes($machine).CopyTo($bytes, 0x84)
    [IO.File]::WriteAllBytes($full, $bytes)
    return Get-Item -LiteralPath $full
}
if (!$ForRelease -and !$SkipGui) { throw 'Release did not suppress the development build.' }
if (Test-Path 'expect-clean') {
    if (!$ForRelease -or !(Test-Path -LiteralPath $env:ArtifactsRoot -PathType Container) -or
        (Split-Path -Leaf $env:ArtifactsRoot) -notmatch '^\.clean-[a-f0-9]{32}$') { throw 'Expected an isolated build.' }
    Set-Content -LiteralPath (Join-Path $env:ArtifactsRoot 'compiled') -Value 'fixture'
}
if (Test-Path 'fail-build') { throw 'Simulated build failure' }
foreach ($name in 'dist/runtime/SteamShim.dll',
    'dist/runtime/SteamShim.Overlay.dll','dist/runtime/SteamShim.ini',
    'dist/runtime/x86/SteamShim.dll','dist/runtime/x86/SteamShim.Overlay.dll',
    'dist/loader/SteamShim.Loader.exe','dist/loader/SteamShim.Loader.x86.exe') {
    if ($name -match '\.(exe|dll)$') {
        $arch = if ($name -match '(^|/)x86/' -or $name -like '*x86.exe') { 'x86' } else { 'x64' }
        if ((Test-Path 'wrong-arch') -and $name -eq 'dist/runtime/x86/SteamShim.dll') { $arch = 'x64' }
        $null = New-PeFixture "artifacts/$name" $arch
    } else {
        $null = New-Item -ItemType File -Path "artifacts/$name" -Value 'fixture' -Force
    }
}
if (Test-Path 'incomplete') { Remove-Item -LiteralPath 'artifacts/dist/runtime/SteamShim.ini' }
if (Test-Path 'missing-optional') { Remove-Item -LiteralPath 'artifacts/dist/runtime/x86/SteamShim.Overlay.dll' }
'@ | Set-Content -LiteralPath (Join-Path $build 'Publish-Distribution.ps1')
@'
[CmdletBinding()]
param([switch] $PassThru, [string] $Application = 'All')
function New-PeFixture([string]$Path, [string]$Architecture) {
    $full = [IO.Path]::GetFullPath($Path, $PWD.ProviderPath)
    $directory = Split-Path -Parent $full
    if (!(Test-Path -LiteralPath $directory)) { $null = New-Item -ItemType Directory -Force -Path $directory }
    $bytes = [byte[]]::new(0x100)
    $bytes[0] = 0x4D
    $bytes[1] = 0x5A
    [BitConverter]::GetBytes([uint32]0x80).CopyTo($bytes, 0x3C)
    $bytes[0x80] = 0x50
    $bytes[0x81] = 0x45
    $machine = if ($Architecture -eq 'x86') { [uint16]0x014C } else { [uint16]0x8664 }
    [BitConverter]::GetBytes($machine).CopyTo($bytes, 0x84)
    [IO.File]::WriteAllBytes($full, $bytes)
    return Get-Item -LiteralPath $full
}
if ((Test-Path 'expect-clean') -and !(Test-Path -LiteralPath (Join-Path $env:ArtifactsRoot 'compiled'))) {
    throw 'Desktop publish did not use the isolated build directory.'
}
Add-Content -LiteralPath 'desktop.calls' -Value $Application
foreach ($app in 'Launcher','Configurator','Updater') {
    if ($app -eq 'Configurator' -and (Test-Path 'fail-desktop')) { throw 'Simulated desktop failure' }
    $file = New-PeFixture "apps/SteamShim.$app.exe" 'x64'
    if ($PassThru) { [pscustomobject]@{ Executable = $file.FullName } }
}
'@ | Set-Content -LiteralPath (Join-Path $build 'Publish-Desktop.ps1')
    @'
[CmdletBinding()]
param([switch] $Quick, [switch] $NoRestore, [string] $Configuration)
if (!$Quick -or !$NoRestore -or $Configuration -ne 'Debug') { throw 'Incorrect quick test options.' }
'quick'
'@ | Set-Content -LiteralPath (Join-Path $tests 'Check-Desktop.ps1')
    @'
[CmdletBinding()]
param([string] $Configuration = 'Release', [switch] $SkipNativeSmoke)
'full'
'@ | Set-Content -LiteralPath (Join-Path $build 'Verify.ps1')
    @'
[CmdletBinding()]
param([string] $SdkDirectory, [string] $Label, [switch] $SkipTest, [switch] $DryRun, [string] $Configuration)
if (!$SdkDirectory -or !$Label -or !$SkipTest -or !$DryRun -or $Configuration -ne 'Debug') { throw 'Incorrect import options.' }
'import'
'@ | Set-Content -LiteralPath (Join-Path $build 'Import.ps1')

    $null = & $entry help
    Assert-Build ((& $entry test) -eq 'full') 'Test did not select the full pipeline.'
    $import = & $entry import -SdkDirectory 'sdk-fixture' -Label '1.66' -SkipTest -DryRun -Configuration Debug
    Assert-Build ($import -eq 'import') 'Import did not select or forward its options.'
    $quick = & $entry test -Quick -NoRestore -Configuration Debug
    Assert-Build ($quick -eq 'quick') 'Quick tests did not select the desktop suites.'
    $testScript = Join-Path $scratch 'test.ps1'
    $rejected = $false
    try { & $testScript -Quick -Live } catch { $rejected = $true }
    Assert-Build $rejected 'Two test modes were accepted at once.'
    $rejected = $false
    try { & $testScript -Live -Configuration Debug } catch { $rejected = $true }
    Assert-Build $rejected 'An option was accepted by a mode that does not support it.'
    & $entry build -SkipGui
    Assert-Build (!(Test-Path -LiteralPath $release)) 'A non-release command created release/.'

    # update.ps1 must forward its options without launching a browser when a
    # cookie file or the documented environment session is available.
    $updateRoot = New-Item -ItemType Directory -Path (Join-Path $scratch 'update-repo')
    $updateTools = New-Item -ItemType Directory -Path (Join-Path $updateRoot 'tools')
    Copy-Item -LiteralPath (Join-Path $root 'update.ps1') -Destination $updateRoot
    $updateLog = Join-Path $updateRoot 'update-calls.log'
    $updateEntry = Join-Path $updateRoot 'update.ps1'
    $cookieFile = Join-Path $updateRoot 'session.cookie'
    Set-Content -LiteralPath $cookieFile -Value 'STEAM_COOKIE=fixture' -NoNewline
    @'
[CmdletBinding()]
param(
    [Parameter(Position = 0)][string]$Command,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest
)
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'update-calls.log') -Value ("steam $Command " + ($Rest -join ' '))
$global:LASTEXITCODE = 0
'@ | Set-Content -LiteralPath (Join-Path $updateRoot 'steam.ps1')
    @'
[CmdletBinding()]
param(
    [Parameter(Position = 0)][string]$Tool,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest
)
Add-Content -LiteralPath (Join-Path $PSScriptRoot '..\update-calls.log') -Value ("tool $Tool " + ($Rest -join ' '))
$global:LASTEXITCODE = 0
'@ | Set-Content -LiteralPath (Join-Path $updateTools 'steam-tools.ps1')
    $null = & $updateEntry -SkipPartnerSync -SkipTest -Configuration Debug
    $updateText = Get-Content -LiteralPath $updateLog -Raw
    Assert-Build ($updateText -match 'steam partner -Refresh -SkipTest') 'update.ps1 did not import the partner history.'
    Assert-Build ($updateText -notmatch 'tool partner-sdk|steam test') 'SkipPartnerSync/SkipTest still invoked a later step.'
    Remove-Item -LiteralPath $updateLog
    $null = & $updateEntry -CookieFile $cookieFile -SkipTest
    $updateText = Get-Content -LiteralPath $updateLog -Raw
    Assert-Build ($updateText -match 'tool partner-sdk sync --all --cookie-file .*session\.cookie --write-inventory') 'CookieFile was not forwarded.'
    Assert-Build ($updateText -notmatch '--login') 'CookieFile still requested an interactive login.'
    Remove-Item -LiteralPath $updateLog
    $previousCookie = [Environment]::GetEnvironmentVariable('STEAM_PARTNER_COOKIE', 'Process')
    try {
        $env:STEAM_PARTNER_COOKIE = 'fixture'
        $null = & $updateEntry -SkipTest
        $updateText = Get-Content -LiteralPath $updateLog -Raw
        Assert-Build ($updateText -match 'tool partner-sdk sync --all --write-inventory') 'Environment cookie did not run the sync.'
        Assert-Build ($updateText -notmatch '--login|--cookie-file') 'Environment cookie fell back to login or a file.'
        Remove-Item -LiteralPath $updateLog
        $null = & $updateEntry -SkipPartnerSync
        $updateText = Get-Content -LiteralPath $updateLog -Raw
        Assert-Build ($updateText -match 'steam test -Configuration') 'update.ps1 did not run the selected test command.'
    }
    finally {
        if ($null -eq $previousCookie) {
            Remove-Item Env:STEAM_PARTNER_COOKIE -ErrorAction SilentlyContinue
        }
        else {
            $env:STEAM_PARTNER_COOKIE = $previousCookie
        }
    }

    # The generated fallback is emitted only while the extracted cache and its
    # archive metadata report agree on every expected DLL and hash. Missing or
    # tampered DLLs retain the checked-in table; unrelated extra folders are
    # ignored because generation is restricted to inventory labels.
    $generationRoot = New-Item -ItemType Directory -Path (Join-Path $scratch 'generation-repo')
    $generationBuild = New-Item -ItemType Directory -Path (Join-Path $generationRoot 'build')
    $generationTools = New-Item -ItemType Directory -Path (Join-Path $generationRoot 'tools/internal')
    $generationMetadata = New-Item -ItemType Directory -Path (Join-Path $generationRoot 'build/metadata')
    $generationGenerated = New-Item -ItemType Directory -Force -Path (Join-Path $generationRoot 'src/SteamShim.Native/Generated')
    $generationExtracted = New-Item -ItemType Directory -Force -Path (Join-Path $generationRoot 'artifacts/cache/partner-sdk/extracted')
    $generationReports = New-Item -ItemType Directory -Force -Path (Join-Path $generationRoot 'artifacts/reports/partner-sdk')
    $generationZips = New-Item -ItemType Directory -Force -Path (Join-Path $generationRoot 'artifacts/cache/partner-sdk/zips')
    function New-PartnerArchiveFixture([string]$Path, [string[]]$Entries) {
        $archive = [IO.Compression.ZipFile]::Open($Path, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($name in $Entries) {
                $stream = $archive.CreateEntry($name).Open()
                try { $stream.WriteByte(120) } finally { $stream.Dispose() }
            }
        } finally { $archive.Dispose() }
    }
    New-PartnerArchiveFixture (Join-Path $generationZips 'steamworks_sdk_100.zip') @('sdk/redistributable_bin/steam_api.dll')
    New-PartnerArchiveFixture (Join-Path $generationZips 'steamworks_sdk_165.zip') @('sdk/redistributable_bin/steam_api.dll', 'sdk/redistributable_bin/win64/steam_api64.dll')
    $generationFlat = Join-Path $generationGenerated 'FlatSlotRegistry.g.cs'
    $generationReport = Join-Path $generationReports 'releases.json'
    Copy-Item -LiteralPath (Join-Path $root 'build/BuildSupport.ps1') -Destination $generationBuild
    Set-Content -LiteralPath $generationFlat -Value 'checked-in' -NoNewline
    Set-Content -LiteralPath (Join-Path $generationMetadata 'partner-releases.json') -Value @'
{"schema":"steamshim.partner-releases/1","releases":[
  {"label":"1.00","archive":"steamworks_sdk_100.zip","url":"https://partner.steamgames.com/downloads/steamworks_sdk_100.zip","bytes":1,"sha256":"0000000000000000000000000000000000000000000000000000000000000000"},
  {"label":"1.65","archive":"steamworks_sdk_165.zip","url":"https://partner.steamgames.com/downloads/steamworks_sdk_165.zip","bytes":1,"sha256":"1111111111111111111111111111111111111111111111111111111111111111"}
]}
'@ -NoNewline
    Set-Content -LiteralPath $generationReport -Value @'
{"schema":"steamshim.partner-sdk-metadata/2","generatedBy":"tools/internal/partner_sdk.py metadata","releases":[
  {"label":"1.00","archive":"steamworks_sdk_100.zip","archiveSha256":"0000000000000000000000000000000000000000000000000000000000000000","archiveBytes":1,"dlls":{"win32/steam_api.dll":{"bytes":3,"sha256":"13d6a668eb0789a68e20ff5b93a5fd42981d81c14f9fb6a0756a9368b8e2037e"}}},
  {"label":"1.65","archive":"steamworks_sdk_165.zip","archiveSha256":"1111111111111111111111111111111111111111111111111111111111111111","archiveBytes":1,"dlls":{"win32/steam_api.dll":{"bytes":3,"sha256":"13d6a668eb0789a68e20ff5b93a5fd42981d81c14f9fb6a0756a9368b8e2037e"},"win64/steam_api64.dll":{"bytes":3,"sha256":"5609f728403e197bb255ef50c62aeabb1f93b09f7b7c379903440b65cd4319cb"}}}
]}
'@ -NoNewline
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $generationExtracted '1.00/win32'),(Join-Path $generationExtracted '1.65/win32')
    Set-Content -LiteralPath (Join-Path $generationExtracted '1.00/win32/steam_api.dll') -Value 'x86' -NoNewline
    Set-Content -LiteralPath (Join-Path $generationExtracted '1.65/win32/steam_api.dll') -Value 'x86' -NoNewline
    Set-Content -LiteralPath (Join-Path $generationTools 'generate.py') -Value 'import sys; sys.exit(0)' -NoNewline
    Set-Content -LiteralPath (Join-Path $generationTools 'generate_legacy.py') -Value 'import sys; sys.exit(0)' -NoNewline
    Set-Content -LiteralPath (Join-Path $generationTools 'generate_flat_registry.py') -Value @'
from pathlib import Path
import sys
Path(__file__).resolve().parents[2].joinpath("flat-called").write_text("called")
sys.exit(0)
'@ -NoNewline
    @'
param([string]$SdkRoot, [string]$Report)
. (Join-Path $PSScriptRoot 'build/BuildSupport.ps1')
Invoke-SourceGeneration $PSScriptRoot $SdkRoot $Report
'@ | Set-Content -LiteralPath (Join-Path $generationRoot 'generation-check.ps1')
    $generationPwsh = Join-Path $PSHOME 'pwsh.exe'
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The partial partner-cache generation check failed.'
    Assert-Build ((Get-Content -LiteralPath $generationFlat -Raw) -eq 'checked-in') 'A missing x64 DLL replaced the checked-in fallback.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called'))) 'The fallback generator ran with a missing x64 DLL.'
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $generationExtracted '1.65/win64')
    Set-Content -LiteralPath (Join-Path $generationExtracted '1.65/win64/steam_api64.dll') -Value 'x64' -NoNewline
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The complete partner-cache generation check failed.'
    Assert-Build (Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called')) 'The fallback generator did not run for a complete cache.'
    Remove-Item -LiteralPath (Join-Path $generationRoot 'flat-called')
    $generationX64 = Join-Path $generationExtracted '1.65/win64/steam_api64.dll'
    Set-Content -LiteralPath $generationX64 -Value 'bad' -NoNewline
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The tampered-DLL generation check failed.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called'))) 'A DLL that does not match the report still emitted the fallback table.'
    Set-Content -LiteralPath $generationX64 -Value 'x64' -NoNewline
    $generationX86 = Join-Path $generationExtracted '1.65/win32/steam_api.dll'
    Remove-Item -LiteralPath $generationX86
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The missing-x86 generation check failed.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called'))) 'A missing x86 DLL still emitted the fallback table.'
    Set-Content -LiteralPath $generationX86 -Value 'x86' -NoNewline
    $null = New-Item -ItemType Directory -Force -Path (Join-Path $generationExtracted 'out-of-inventory')
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The extra-folder generation check failed.'
    Assert-Build (Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called')) 'An unrelated extra extraction folder blocked the labelled fallback generation.'
    Remove-Item -LiteralPath (Join-Path $generationRoot 'flat-called')
    $validReport = Get-Content -LiteralPath $generationReport -Raw
    $staleReport = $validReport -replace 'partner-sdk-metadata/2', 'partner-sdk-metadata/1'
    Set-Content -LiteralPath $generationReport -Value $staleReport -NoNewline
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The stale-report generation check failed.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called'))) 'A pre-change metadata report still emitted the fallback table.'
    Set-Content -LiteralPath $generationReport -Value $validReport -NoNewline
    $partialReport = $validReport | ConvertFrom-Json
    $partialReport.releases[1].dlls.PSObject.Properties.Remove('win64/steam_api64.dll')
    $partialReport | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $generationReport
    & $generationPwsh -NoLogo -NoProfile -File (Join-Path $generationRoot 'generation-check.ps1') $generationExtracted $generationReport
    Assert-Build ($LASTEXITCODE -eq 0) 'The report-without-x64 generation check failed.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $generationRoot 'flat-called'))) 'A report that omits an archive x64 DLL still emitted the fallback table.'

    # Import must restore metadata and the snapshot cache when a later stage fails.
    $importRoot = Join-Path $scratch 'import-repo'
    $importBuild = New-Item -ItemType Directory -Path (Join-Path $importRoot 'build')
    $importMetadata = New-Item -ItemType Directory -Path (Join-Path $importRoot 'build/metadata')
    $importTools = New-Item -ItemType Directory -Path (Join-Path $importRoot 'tools/internal')
    $importCache = New-Item -ItemType Directory -Path (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.66')
    $importGenerated = New-Item -ItemType Directory -Path (Join-Path $importRoot 'src/SteamShim.Native/Generated')
    $importCacheRoot = New-Item -ItemType Directory -Force -Path (Join-Path $importRoot 'artifacts/cache')
    $importGenerationCache = Join-Path $importCacheRoot 'generation-cache.json'
    $importSdk = New-Item -ItemType Directory -Path (Join-Path $importRoot 'sdk')
    Copy-Item -LiteralPath (Join-Path $root 'build/Import.ps1') -Destination $importBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/BuildSupport.ps1') -Destination $importBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/Artifacts.ps1') -Destination $importBuild
    Set-Content -LiteralPath (Join-Path $importSdk 'isteamnew.h') -Value '// sdk fixture'
    $oldManifest = '{"schema":"steamshim.sdk-sources/1","headers":["isteamold.h"],"snapshots":[]}' + "`n"
    Set-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Value $oldManifest -NoNewline
    Set-Content -LiteralPath (Join-Path $importMetadata 'imported-methods.json') -Value 'old-imported' -NoNewline
    Set-Content -LiteralPath (Join-Path $importMetadata 'abi-history.json') -Value 'old-history' -NoNewline
    Set-Content -LiteralPath (Join-Path $importCache 'isteamold.h') -Value 'old-cache' -NoNewline
    Set-Content -LiteralPath (Join-Path $importCache '.snapshot.json') -Value 'old-meta' -NoNewline
    Set-Content -LiteralPath (Join-Path $importGenerated 'ISteamExisting.g.cs') -Value 'generated-old' -NoNewline
    Set-Content -LiteralPath (Join-Path $importGenerated 'InterfaceIndex.g.cs') -Value 'index-old' -NoNewline
    Set-Content -LiteralPath $importGenerationCache -Value 'cache-old' -NoNewline
    @'
import json, pathlib, shutil, sys
root = pathlib.Path(__file__).resolve().parents[2]
arguments = sys.argv[1:]
with (root / "register-calls.log").open("a", encoding="utf-8") as log:
    log.write(" ".join(arguments) + "\n")
if "--dry-run" in sys.argv:
    raise SystemExit(0)
label = sys.argv[sys.argv.index("--label") + 1]
metadata = root / "build/metadata"
manifest_path = metadata / "sdk-sources.json"
manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
entry = {"label": label, "local": True}
for index, existing in enumerate(manifest["snapshots"]):
    if existing["label"] == label:
        manifest["snapshots"][index] = entry
        break
else:
    manifest["snapshots"].append(entry)
manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
cache = root / "artifacts/cache/sdk-headers" / label
if cache.exists():
    shutil.rmtree(cache)
cache.mkdir(parents=True)
(cache / "isteamnew.h").write_text("new-cache", encoding="utf-8")
'@ | Set-Content -LiteralPath (Join-Path $importTools 'register_snapshot.py')
    @'
import pathlib
root = pathlib.Path(__file__).resolve().parents[2]
(root / "build/metadata/imported-methods.json").write_text("new-imported\n", encoding="utf-8")
'@ | Set-Content -LiteralPath (Join-Path $importTools 'import_catalog.py')
    @'
import pathlib
root = pathlib.Path(__file__).resolve().parents[2]
(root / "build/metadata/abi-history.json").write_text("new-history\n", encoding="utf-8")
'@ | Set-Content -LiteralPath (Join-Path $importTools 'derive_abi_history.py')
    @'
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$generated = Join-Path $root 'src/SteamShim.Native/Generated'
$cache = Join-Path $root 'artifacts/cache/generation-cache.json'
$null = New-Item -ItemType Directory -Force -Path $generated,(Split-Path -Parent $cache)
Set-Content -LiteralPath (Join-Path $generated 'ISteamExisting.g.cs') -Value 'generated-new' -NoNewline
Set-Content -LiteralPath (Join-Path $generated 'ISteamFake.g.cs') -Value 'generated-fake' -NoNewline
Set-Content -LiteralPath (Join-Path $generated 'InterfaceIndex.g.cs') -Value 'index-new' -NoNewline
Set-Content -LiteralPath $cache -Value 'cache-new' -NoNewline
if (!(Test-Path -LiteralPath (Join-Path $root 'allow-generate'))) { throw 'Simulated generate failure' }
'@ | Set-Content -LiteralPath (Join-Path $importBuild 'Generate.ps1')
    @'
[CmdletBinding()]
param([string] $Configuration = 'Release')
throw 'Simulated verify failure'
'@ | Set-Content -LiteralPath (Join-Path $importBuild 'Verify.ps1')

    $importScript = Join-Path $importRoot 'build/Import.ps1'
    try {
        & $importScript -SdkDirectory $importSdk -Label '1.66' -SkipTest
        throw 'Expected the import failure.'
    } catch {
        if ($_.Exception.Message -notlike '*Simulated generate failure*') { throw }
    }
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Raw) -eq $oldManifest) 'Import failure changed sdk-sources.json.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'imported-methods.json') -Raw) -eq 'old-imported') 'Import failure changed imported-methods.json.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'abi-history.json') -Raw) -eq 'old-history') 'Import failure changed abi-history.json.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importCache 'isteamold.h') -Raw) -eq 'old-cache') 'Import failure did not restore the old cache.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importCache '.snapshot.json') -Raw) -eq 'old-meta') 'Import failure did not restore the cache metadata.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importCache 'isteamnew.h'))) 'Import failure left a new cached header.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importGenerated 'ISteamExisting.g.cs') -Raw) -eq 'generated-old') 'Import failure did not restore generated sources.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importGenerated 'InterfaceIndex.g.cs') -Raw) -eq 'index-old') 'Import failure did not restore the generated index.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importGenerated 'ISteamFake.g.cs'))) 'Import failure left a generated source from the rejected import.'
    Assert-Build ((Get-Content -LiteralPath $importGenerationCache -Raw) -eq 'cache-old') 'Import failure did not restore the generation cache.'

    # Generation may have completed and the later verification stage may fail.
    Set-Content -LiteralPath (Join-Path $importRoot 'allow-generate') -Value 'ok'
    try {
        & $importScript -SdkDirectory $importSdk -Label '1.66'
        throw 'Expected the import failure.'
    } catch {
        if ($_.Exception.Message -ne 'Simulated verify failure') { throw }
    }
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'imported-methods.json') -Raw) -eq 'old-imported') 'Verify failure changed imported-methods.json.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'abi-history.json') -Raw) -eq 'old-history') 'Verify failure changed abi-history.json.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importGenerated 'ISteamExisting.g.cs') -Raw) -eq 'generated-old') 'Verify failure did not restore generated sources.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importGenerated 'InterfaceIndex.g.cs') -Raw) -eq 'index-old') 'Verify failure did not restore the generated index.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importGenerated 'ISteamFake.g.cs'))) 'Verify failure left a generated source from the rejected import.'
    Assert-Build ((Get-Content -LiteralPath $importGenerationCache -Raw) -eq 'cache-old') 'Verify failure did not restore the generation cache.'
    Remove-Item -LiteralPath (Join-Path $importRoot 'allow-generate') -Force

    # A rollback must also remove generated artifacts that did not exist before.
    Remove-Item -LiteralPath $importGenerated -Recurse -Force
    Remove-Item -LiteralPath $importGenerationCache -Force

    try {
        & $importScript -SdkDirectory $importSdk -Label '1.67' -SkipTest
        throw 'Expected the import failure.'
    } catch {
        if ($_.Exception.Message -notlike '*Simulated generate failure*') { throw }
    }
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.67'))) 'Import failure left a newly created cache directory.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'imported-methods.json') -Raw) -eq 'old-imported') 'Import failure changed imported-methods.json after a new cache failure.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'abi-history.json') -Raw) -eq 'old-history') 'Import failure changed abi-history.json after a new cache failure.'
    Assert-Build (!(Test-Path -LiteralPath $importGenerated)) 'Import failure left a generated source directory that did not exist before.'
    Assert-Build (!(Test-Path -LiteralPath $importGenerationCache)) 'Import failure left a generation cache that did not exist before.'

    Set-Content -LiteralPath (Join-Path $importRoot 'allow-generate') -Value 'ok'
    & $importScript -SdkDirectory $importSdk -Label '1.66' -SkipTest
    Assert-Build (((Get-Content -LiteralPath (Join-Path $importMetadata 'imported-methods.json') -Raw).Trim()) -eq 'new-imported') 'Successful import did not keep imported-methods.json.'
    Assert-Build (((Get-Content -LiteralPath (Join-Path $importMetadata 'abi-history.json') -Raw).Trim()) -eq 'new-history') 'Successful import did not keep abi-history.json.'
    Assert-Build (Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.66/isteamnew.h')) 'Successful import did not keep the new cache.'
    Assert-Build (Test-Path -LiteralPath (Join-Path $importGenerated 'ISteamFake.g.cs')) 'Successful import did not keep generated sources.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importGenerated 'ISteamExisting.g.cs') -Raw) -eq 'generated-new') 'Successful import did not keep the regenerated source.'
    Assert-Build ((Get-Content -LiteralPath $importGenerationCache -Raw) -eq 'cache-new') 'Successful import did not keep the generation cache.'

    # A single import must also reconstruct missing caches of other local
    # snapshots, verify them against the manifest, and leave dry runs untouched.
    $importHydrationExtracted = New-Item -ItemType Directory -Force -Path (Join-Path $importRoot 'artifacts/cache/partner-sdk/extracted/1.00')
    Set-Content -LiteralPath (Join-Path $importHydrationExtracted 'isteamapps.h') -Value '// extracted local header' -NoNewline
    $importManifest = Get-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Raw | ConvertFrom-Json
    $importManifest.snapshots = @($importManifest.snapshots) + [pscustomobject]@{
        label = '1.00'
        local = $true
    }
    Set-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Value (($importManifest | ConvertTo-Json -Depth 10) + "`n") -NoNewline
    Remove-Item -LiteralPath (Join-Path $importRoot 'register-calls.log') -ErrorAction SilentlyContinue

    & $importScript -SdkDirectory $importSdk -Label '1.68' -SkipTest -DryRun
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.00'))) 'Import dry run reconstructed a local cache.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.68'))) 'Import dry run created the selected cache.'
    Remove-Item -LiteralPath $importHydrationExtracted -Recurse -Force
    & $importScript -SdkDirectory $importSdk -Label '1.68' -SkipTest -DryRun
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.00'))) 'Dry run with a missing unrelated local cache created it.'
    $importHydrationExtracted = New-Item -ItemType Directory -Force -Path (Join-Path $importRoot 'artifacts/cache/partner-sdk/extracted/1.00')
    Set-Content -LiteralPath (Join-Path $importHydrationExtracted 'isteamapps.h') -Value '// extracted local header' -NoNewline

    & $importScript -SdkDirectory $importSdk -Label '1.68' -SkipTest
    $importRegisterCalls = Get-Content -LiteralPath (Join-Path $importRoot 'register-calls.log') -Raw
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.00/isteamnew.h') -Raw) -eq 'new-cache') 'Single import did not reconstruct the unreferenced local cache.'
    Assert-Build ($importRegisterCalls -match '--label 1\.00.*--require-existing-match') 'Single import did not verify the reconstructed local cache against the manifest.'
    Assert-Build ($importRegisterCalls -match '--label 1\.68') 'Single import did not register its selected snapshot.'

    # A later failure must remove a cache that was reconstructed by that run.
    Remove-Item -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.00') -Recurse -Force
    $importManifestBeforeFailure = Get-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Raw
    Remove-Item -LiteralPath (Join-Path $importRoot 'allow-generate') -Force
    try {
        & $importScript -SdkDirectory $importSdk -Label '1.69' -SkipTest
        throw 'Expected the import failure.'
    } catch {
        if ($_.Exception.Message -notlike '*Simulated generate failure*') { throw }
    }
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $importRoot 'artifacts/cache/sdk-headers/1.00'))) 'Import failure left a reconstructed cache behind.'
    Assert-Build ((Get-Content -LiteralPath (Join-Path $importMetadata 'sdk-sources.json') -Raw) -eq $importManifestBeforeFailure) 'Import failure changed the manifest after cache reconstruction.'

    # A filtered partner refresh must reconstruct an unselected local snapshot's
    # missing header cache from the extracted SDKs, requiring manifest matches.
    $partnerRoot = Join-Path $scratch 'partner-repo'
    $partnerBuild = New-Item -ItemType Directory -Path (Join-Path $partnerRoot 'build')
    $partnerMetadata = New-Item -ItemType Directory -Path (Join-Path $partnerRoot 'build/metadata')
    $partnerTools = New-Item -ItemType Directory -Path (Join-Path $partnerRoot 'tools/internal')
    $partnerExtracted = New-Item -ItemType Directory -Path (Join-Path $partnerRoot 'artifacts/cache/partner-sdk/extracted/1.00')
    $partnerArchiveCache = New-Item -ItemType Directory -Force -Path (Join-Path $partnerRoot 'artifacts/cache/sdk-headers/1.65')
    $partnerLocalHash = '0' * 64
    $partnerArchiveHash = '1' * 64
    Copy-Item -LiteralPath (Join-Path $root 'build/Import-PartnerSdk.ps1') -Destination $partnerBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/BuildSupport.ps1') -Destination $partnerBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/Artifacts.ps1') -Destination $partnerBuild
    Set-Content -LiteralPath (Join-Path $partnerExtracted 'isteamapps.h') -Value '// extracted local header' -NoNewline
    Set-Content -LiteralPath (Join-Path $partnerArchiveCache 'isteamapps.h') -Value '// archive cache header' -NoNewline
    @"
{
  "schema": "steamshim.sdk-sources/1",
  "headers": ["isteamapps.h"],
  "snapshots": [
    {
      "label": "1.00",
      "local": true,
      "headers": ["isteamapps.h"],
      "files": {"isteamapps.h": "$partnerLocalHash"}
    },
    {
      "label": "1.65",
      "commit": "deadbeef",
      "headers": ["isteamapps.h"],
      "files": {"isteamapps.h": "$partnerArchiveHash"}
    }
  ]
}
"@ | Set-Content -LiteralPath (Join-Path $partnerMetadata 'sdk-sources.json')
    @'
{"schema":"steamshim.imported-methods/1","sources":[],"interfaces":{}}
'@ | Set-Content -LiteralPath (Join-Path $partnerMetadata 'imported-methods.json')
    @'
{"releases":[{"label":"1.00"},{"label":"1.65"}]}
'@ | Set-Content -LiteralPath (Join-Path $partnerMetadata 'partner-releases.json')
    @'
import pathlib, sys
root = pathlib.Path(__file__).resolve().parents[2]
arguments = sys.argv[1:]
with (root / "partner-calls.log").open("a", encoding="utf-8") as log:
    log.write("register " + " ".join(arguments) + "\n")
if "--dry-run" in arguments:
    raise SystemExit(0)
label = arguments[arguments.index("--label") + 1]
cache = root / "artifacts/cache/sdk-headers" / label
cache.mkdir(parents=True, exist_ok=True)
(cache / "isteamapps.h").write_text("rehydrated", encoding="utf-8")
'@ | Set-Content -LiteralPath (Join-Path $partnerTools 'register_snapshot.py')
    @'
import pathlib, sys
root = pathlib.Path(__file__).resolve().parents[2]
with (root / "partner-calls.log").open("a", encoding="utf-8") as log:
    log.write("import " + " ".join(sys.argv[1:]) + "\n")
'@ | Set-Content -LiteralPath (Join-Path $partnerTools 'import_catalog.py')
    @'
import pathlib, sys
root = pathlib.Path(__file__).resolve().parents[2]
with (root / "partner-calls.log").open("a", encoding="utf-8") as log:
    log.write("derive " + " ".join(sys.argv[1:]) + "\n")
'@ | Set-Content -LiteralPath (Join-Path $partnerTools 'derive_abi_history.py')
    @'
[CmdletBinding()]
param([string] $Configuration = 'Release')
Set-Content -LiteralPath (Join-Path $PSScriptRoot 'generate-called') -Value 'yes' -NoNewline
'@ | Set-Content -LiteralPath (Join-Path $partnerBuild 'Generate.ps1')

    & (Join-Path $partnerBuild 'Import-PartnerSdk.ps1') -Version '1.65' -Refresh -SkipTest
    $partnerCalls = Get-Content -LiteralPath (Join-Path $partnerRoot 'partner-calls.log') -Raw
    Assert-Build ((Get-Content -LiteralPath (Join-Path $partnerRoot 'artifacts/cache/sdk-headers/1.00/isteamapps.h') -Raw) -eq 'rehydrated') 'Partner refresh did not reconstruct the missing local cache.'
    Assert-Build ($partnerCalls -match 'register .*--label 1\.00.*--require-existing-match') 'Partner refresh did not verify the reconstructed local cache against the manifest.'
    Assert-Build ($partnerCalls -match 'import .*--label 1\.65') 'Partner refresh did not import the selected archive snapshot.'
    Assert-Build ($partnerCalls -match 'derive ') 'Partner refresh did not derive ABI history after reconstruction.'
    Assert-Build (Test-Path -LiteralPath (Join-Path $partnerBuild 'generate-called')) 'Partner refresh did not regenerate after reconstruction.'

    # Verify must pass the selected configuration to the overlay finalizer and
    # the independent PE check. Stub the build tools so only the real scripts'
    # argument wiring runs.
    $verifyRepo = Join-Path $scratch 'verify-repo'
    $verifyBuild = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'build')
    $verifyTests = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'tests')
    $verifyFakeBin = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'fakebin')
    $verifyOverlaySource = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'src/SteamShim.Overlay')
    $verifyMinHook = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'dependencies/MinHook')
    $verifyConfig = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'config')
    $verifyNativeWork = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'artifacts/work/SteamShim.Native')
    $verifyOverlayWork = New-Item -ItemType Directory -Path (Join-Path $verifyRepo 'artifacts/work/SteamShim.Overlay')
    Copy-Item -LiteralPath (Join-Path $root 'build/Verify.ps1') -Destination $verifyBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/BuildSupport.ps1') -Destination $verifyBuild
    Copy-Item -LiteralPath (Join-Path $root 'build/Artifacts.ps1') -Destination $verifyBuild
    Set-Content -LiteralPath (Join-Path $verifyRepo 'Directory.Build.props') -Value '<Project><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>'
    Set-Content -LiteralPath (Join-Path $verifyMinHook 'dependency.json') -Value '{"version":"1.3.4"}'
    Set-Content -LiteralPath (Join-Path $verifyConfig 'SteamShim.ini') -Value "[Misc]`nHideModule=false"
    Set-Content -LiteralPath (Join-Path $verifyOverlaySource 'SteamShim.Overlay.h') -Value '// overlay header fixture'
    Set-Content -LiteralPath (Join-Path $verifyNativeWork 'SteamShim.dll') -Value 'raw-native'
    Set-Content -LiteralPath (Join-Path $verifyOverlayWork 'SteamShim.Overlay.dll') -Value 'raw-overlay'
    @'
[CmdletBinding()]
param([string] $DotNetExecutable = 'dotnet', [string] $ArtifactsDirectory = '', [switch] $NoRestore)
# Generation is stubbed; Verify needs the step to succeed.
'@ | Set-Content -LiteralPath (Join-Path $verifyBuild 'Generate.ps1')
    Set-Content -LiteralPath (Join-Path $verifyTests 'Check-Build.ps1') -Value '# nested build-script check is stubbed'
    @'
[CmdletBinding()]
param([string] $Verifier = '', [string] $DotNetExecutable = 'dotnet')
'@ | Set-Content -LiteralPath (Join-Path $verifyTests 'Check-ContractVerifier.ps1')
    @'
[CmdletBinding()]
param([string] $Configuration = 'Release', [switch] $NoRestore)
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'native-x86.log') -Value $Configuration
'@ | Set-Content -LiteralPath (Join-Path $verifyTests 'Check-NativeX86.ps1')
    @'
$arguments = @($args)
Add-Content -LiteralPath (Join-Path $PSScriptRoot 'python-calls.log') -Value ($arguments -join '|')
$tool = if ($arguments.Count -gt 0) { Split-Path -Leaf $arguments[0] } else { '' }
if (($tool -eq 'finalize_pe.py' -or $tool -eq 'finalize_overlay.py') -and $arguments.Count -ge 3) {
    Copy-Item -LiteralPath $arguments[1] -Destination $arguments[2] -Force
}
'@ | Set-Content -LiteralPath (Join-Path $verifyFakeBin 'fake-python.ps1')
    $pwshExe = Join-Path $PSHOME 'pwsh.exe'
    $pythonCommand = "@echo off`r`n`"$pwshExe`" -NoLogo -NoProfile -ExecutionPolicy Bypass -File `"%~dp0fake-python.ps1`" %*`r`nexit /b %ERRORLEVEL%`r`n"
    Set-Content -LiteralPath (Join-Path $verifyFakeBin 'python.cmd') -Value $pythonCommand -NoNewline -Encoding ascii
    foreach ($name in 'dotnet.cmd', 'cl.cmd', 'link.cmd') {
        Set-Content -LiteralPath (Join-Path $verifyFakeBin $name) -Value "@echo off`r`nexit /b 0`r`n" -NoNewline -Encoding ascii
    }

    function Invoke-FakeVerify([string] $Configuration) {
        Remove-Item -LiteralPath (Join-Path $verifyFakeBin 'python-calls.log') -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath (Join-Path $verifyTests 'native-x86.log') -ErrorAction SilentlyContinue
        & (Join-Path $verifyBuild 'Verify.ps1') -Configuration $Configuration -SkipNativeSmoke -DotNetExecutable (Join-Path $verifyFakeBin 'dotnet.cmd')
        $summary = Get-Content -LiteralPath (Join-Path $verifyRepo 'artifacts/reports/build.json') -Raw | ConvertFrom-Json
        Assert-Build ($summary.configuration -eq $Configuration) "Verify did not report $Configuration."
        $calls = @(Get-Content -LiteralPath (Join-Path $verifyFakeBin 'python-calls.log'))
        Assert-Build ([bool]($calls -match ("finalize_overlay\.py.*--configuration\|" + $Configuration))) "finalize_overlay.py did not receive $Configuration."
        Assert-Build ([bool]($calls -match ("verify_pe\.py.*--configuration\|" + $Configuration))) "verify_pe.py did not receive $Configuration."
        Assert-Build ([bool]($calls -match 'finalize_pe\.py')) 'Verify did not finalize the native image.'
        Assert-Build ([bool]($calls -match 'verify_overlay_exports\.py')) 'Verify did not check the overlay exports.'
        $nativeX86 = (Get-Content -LiteralPath (Join-Path $verifyTests 'native-x86.log') -Raw).Trim()
        Assert-Build ($nativeX86 -eq $Configuration) "Native x86 checks did not receive $Configuration."
    }

    Invoke-FakeVerify 'Debug'
    Invoke-FakeVerify 'Release'

    $cleanMarker = Join-Path $scratch 'expect-clean'
    $null = New-Item -ItemType File -Path $cleanMarker
    & $releaseEntry -Zip -Strict -Clean
    Assert-Build ($env:ArtifactsRoot -eq $initialArtifacts) 'Clean publish leaked a path into the caller.'
    $calls = Join-Path $scratch 'desktop.calls'
    Assert-Build ((Get-Content -LiteralPath $calls -Raw).Trim() -eq 'All') 'Expected exactly one desktop publish.'
    $iniHash = (Get-FileHash -LiteralPath (Join-Path $scratch 'artifacts/dist/runtime/SteamShim.ini')).Hash
    Assert-Build ((Get-FileHash -LiteralPath (Join-Path $release 'SteamShim.ini')).Hash -eq $iniHash) 'Release INI changed.'
    $zips = @(Get-ChildItem -LiteralPath $release -Filter '*.zip')
    Assert-Build ($zips.Count -eq 1) 'Expected exactly one release archive.'
    $zip = $zips[0]
    $version = ([xml](Get-Content -LiteralPath (Join-Path $scratch 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
    Assert-Build ($zip.Name -eq "SteamShim-$version-win.zip") 'Unexpected release archive name.'
    Assert-Build (!(Test-Path -LiteralPath ([IO.Path]::ChangeExtension($zip.FullName, '.json')))) 'Release must not produce an update manifest.'
    $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
    try {
        Assert-Build ($archive.Entries.Count -eq 10) 'Unexpected number of files in the release archive.'
        foreach ($file in 'SteamShim.Launcher.exe','SteamShim.Configurator.exe','SteamShim.Updater.exe','SteamShim.ini') {
            Assert-Build ($null -ne $archive.GetEntry($file)) "Missing $file in the archive."
        }
        $stream = $archive.GetEntry('SteamShim.ini').Open()
        try { Assert-Build ((Get-FileHash -InputStream $stream).Hash -eq $iniHash) 'Archived INI changed.' }
        finally { $stream.Dispose() }
    } finally { $archive.Dispose() }

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'fail-build')
    try { & $releaseEntry -Clean; throw 'Expected build failure.' } catch {
        if ($_.Exception.Message -ne 'Simulated build failure') { throw }
    }
    Assert-Build ($env:ArtifactsRoot -eq $initialArtifacts) 'Failed clean publish changed the caller environment.'
    Remove-Item -LiteralPath $cleanMarker
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'A failed build destroyed the previous release.'
    Remove-Item -LiteralPath (Join-Path $scratch 'fail-build')

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'incomplete')
    try { & $releaseEntry -SkipGui; throw 'Expected assembly failure.' } catch {
        if ($_.Exception.Message -notlike 'Required release file missing*') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'Incomplete output replaced the previous release.'
    Remove-Item -LiteralPath (Join-Path $scratch 'incomplete')

    $missing = Join-Path $scratch 'missing-optional'
    $null = New-Item -ItemType File -Path $missing
    try { & $releaseEntry -SkipGui -Strict; throw 'Expected strict packaging failure.' } catch {
        if ($_.Exception.Message -notlike 'Required release file missing*') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'Strict mode replaced a complete package.'
    Remove-Item -LiteralPath $missing

    # A wrong-architecture PE must never replace the existing release.
    $beforeRelease = Get-DirectoryFingerprint $release
    $wrongArch = Join-Path $scratch 'wrong-arch'
    $null = New-Item -ItemType File -Path $wrongArch
    try {
        & $releaseEntry -SkipGui -Strict
        throw 'Expected PE architecture rejection.'
    } catch {
        if ($_.Exception.Message -notlike 'PE architecture mismatch*') { throw }
    }
    Assert-Build ((Get-DirectoryFingerprint $release) -eq $beforeRelease) 'Wrong-architecture release replaced the previous release.'
    Remove-Item -LiteralPath $wrongArch -Force

    $staleFile = Join-Path $release 'stale-from-previous-release.txt'
    Set-Content -LiteralPath $staleFile -Value 'previous build'
    & $releaseEntry -SkipGui -Strict
    Assert-Build (!(Test-Path -LiteralPath $staleFile)) 'An unpacked release retained a stale file.'
    Assert-Build ((Get-Content -LiteralPath $calls -Raw).Trim() -eq 'All') '-SkipGui published desktop applications.'
    Assert-Build (!(Test-Path -LiteralPath $zip.FullName)) 'A previous archive survived the release.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $release 'SteamShim.Launcher.exe'))) '-SkipGui left an old desktop app.'

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'fail-desktop')
    $marker = Join-Path $release 'previous.txt'
    Set-Content -LiteralPath $marker -Value 'keep until success'
    try { & $releaseEntry -Strict; throw 'Expected strict desktop failure.' } catch {
        if ($_.Exception.Message -ne 'Simulated desktop failure') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $marker) 'Strict desktop failure deleted the previous release.'
    & $releaseEntry -WarningVariable warnings -WarningAction SilentlyContinue
    Assert-Build ("$warnings" -match 'Simulated desktop failure') 'Missing desktop warning.'
    foreach ($file in 'SteamShim.Launcher.exe','SteamShim.Configurator.exe','SteamShim.Updater.exe') {
        Assert-Build (!(Test-Path -LiteralPath (Join-Path $release $file))) "Partial or stale $file in release/."
    }
    $leftovers = Get-ChildItem -LiteralPath $scratch -Force -Directory | Where-Object Name -Match '^\.(release|previous|clean)-'
    Assert-Build (!$leftovers) 'Temporary release folders were left behind.'
    Assert-Build ($start -eq $PWD.Path) 'The build changed the working directory.'
    Write-Output 'Build entry point and release checks passed.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolved -eq $scratch -and (Split-Path -Leaf $resolved) -match '^SteamShim build [a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
