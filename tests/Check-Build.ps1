#requires -Version 7.0
# Exercise the real entry point and release assembly with disposable, text-only inputs.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$start = $PWD.Path
$initialArtifacts = $env:ArtifactsRoot
$initialUpdateKey = $env:STEAMSHIM_UPDATE_KEY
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
    foreach ($name in 'steam.ps1', 'build.ps1', 'test.ps1', 'release.ps1', 'Directory.Build.props') {
        Copy-Item -LiteralPath (Join-Path $root $name) -Destination $scratch
    }
    Copy-Item -LiteralPath (Join-Path $root 'build/New-Release.ps1') -Destination $build
    Copy-Item -LiteralPath (Join-Path $root 'build/Write-UpdateManifest.ps1') -Destination $build
    $env:STEAMSHIM_UPDATE_KEY = Join-Path $scratch 'test-private.pem'
    $publisher = New-Item -ItemType Directory -Force -Path (Join-Path $scratch 'publisher/build')
    Copy-Item -LiteralPath (Join-Path $root 'build/New-UpdateSigningKey.ps1') -Destination $publisher
    & (Join-Path $publisher 'New-UpdateSigningKey.ps1') -KeyPath $env:STEAMSHIM_UPDATE_KEY
    Copy-Item -LiteralPath (Join-Path $publisher 'UpdateSigning.pub') -Destination $build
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
if "--dry-run" in sys.argv:
    raise SystemExit(0)
label = sys.argv[sys.argv.index("--label") + 1]
metadata = root / "build/metadata"
manifest_path = metadata / "sdk-sources.json"
manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
manifest["snapshots"].append({"label": label, "local": True})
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
    $zip = Get-ChildItem -LiteralPath $release -Filter '*.zip'
    $manifestPath = [IO.Path]::ChangeExtension($zip.FullName, '.json')
    $signed = [IO.File]::ReadAllBytes($manifestPath)
    $signature = [IO.File]::ReadAllBytes("$manifestPath.sig")
    $fixtureKey = [Security.Cryptography.ECDsa]::Create()
    try {
        $fixtureKey.ImportFromPem([IO.File]::ReadAllText((Join-Path $build 'UpdateSigning.pub')))
        Assert-Build ($fixtureKey.VerifyData($signed, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256)) 'Invalid update signature.'
    } finally { $fixtureKey.Dispose() }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    Assert-Build ($zip.Name -eq "SteamShim-$($manifest.Version)-win.zip" -and $manifest.Size -eq $zip.Length -and
        $manifest.Sha256 -eq (Get-FileHash -LiteralPath $zip.FullName).Hash) 'Incorrect release manifest.'
    $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
    try {
        foreach ($file in 'SteamShim.Launcher.exe','SteamShim.Configurator.exe','SteamShim.Updater.exe','SteamShim.ini') {
            Assert-Build ($null -ne $archive.GetEntry($file)) "Missing $file in the archive."
        }
        foreach ($entry in $archive.Entries) {
            $stream = $entry.Open()
            try {
                Assert-Build ((Get-FileHash -InputStream $stream).Hash -eq $manifest.Files.($entry.FullName)) 'Incorrect file digest.'
            } finally { $stream.Dispose() }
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
    $env:STEAMSHIM_UPDATE_KEY = $initialUpdateKey
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolved -eq $scratch -and (Split-Path -Leaf $resolved) -match '^SteamShim build [a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
