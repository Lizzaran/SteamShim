#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $DemoX64 = '',
    [string] $DemoX86 = '',
    [string] $LoaderDir = '',
    [string] $ShimDir = '',
    [switch] $SkipX86,
    [switch] $SkipFunctional,
    [switch] $KeepWork
)

# Live stealth checks for the signed SteamShim demo.
#
# The demo's own runtime protection ( module audit, IAT / critical-export hook
# checks, code integrity, debugger checks ) is ACTIVE here. The stealth
# scenarios start the demo in normal --probe mode without --shim-test (which
# would whitelist SteamShim.dll) and with [Misc] HideModule=true; they assert
# that every protection status stays clean, the game reaches status "ready"
# and the loader reports a successful injection. The functional, watch and
# attach scenarios do pass --shim-test and run the Core/Native check suite.
# The mandatory exposure audit is enforced in the dedicated `x64-clean-audit`
# (no shim; every check must pass, except pre-existing host LocalAppData Library
# tokens that are classified separately and explicitly) and the hidden-shim
# audit scenarios `x64-exposure-audit` and `x86-exposure-audit` (shim injected
# with HideModule=true; the audit must detect the mapped shim, interface
# provenance outside Valve-signed code and shim-owned threads, and block).
# The PEB/functional scenarios keep the test-only suppression switch so they
# exercise injection and stealth behavior without turning the known mapped
# image, interface and thread exposures into failures; each suppressed child
# prints that the audit was skipped.
#
# Coverage:
#   - x64 and x86, all injection methods ( auto, loadlib, nt, apc, hijack )
#   - module cloaking ( HideModule on/off, as negative control )
#   - overlay loading ( Overlay on/off )
#   - Bootstrap on/off, Verify on/off, NoWait, SpoofParent on/off
#   - a zero-argument start driven only by the INI ( Exe, Dll, Args, WorkDir,
#     Log, Method, Verify, SpoofParent )
#   - the full --shim-test suite ( HideModule=false ) for x64/x86, plus the
#     loader's --attach and --inject ( watch ) modes
#   - the mandatory exposure audit without suppression: a clean no-shim run
#     where every check except classified pre-existing host LocalAppData tokens
#     must pass, and hidden-shim x64/x86 runs that must fail the mapped image,
#     interface provenance and shim-thread checks and block with exposure
#
# Deliberately out of scope for the demo: --debug ( the demo's anti-debug
# checks detect the loader's debug loop by design ) and RemoveSteamAppId ( the
# demo needs its shipped steam_appid.txt for App 480 ). Both are covered by
# tests/SteamShim.Loader.Tests with its own fixtures.
#
# Requirements: a running, signed-in Steam client and the artifacts from
# ./build.ps1 and ./steam.ps1 demo.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$repo = Split-Path -Parent $PSScriptRoot
if (!$DemoX64) { $DemoX64 = Join-Path $repo 'artifacts/dist/demo/x64' }
if (!$DemoX86) { $DemoX86 = Join-Path $repo 'artifacts/dist/demo/x86' }
if (!$LoaderDir) { $LoaderDir = Join-Path $repo 'artifacts/dist/loader' }
if (!$ShimDir) { $ShimDir = Join-Path $repo 'artifacts/dist/runtime' }
$DemoX64 = (Resolve-Path -LiteralPath $DemoX64).Path
if (!$SkipX86) { $DemoX86 = (Resolve-Path -LiteralPath $DemoX86).Path }
$LoaderDir = (Resolve-Path -LiteralPath $LoaderDir).Path
$ShimDir = (Resolve-Path -LiteralPath $ShimDir).Path
. (Join-Path $PSScriptRoot 'Shared\LiveHarnessSupport.ps1')

function Write-ShimConfig {
    param(
        [string] $GameDir,
        [string] $DataDir,
        [bool] $HideModule,
        [bool] $Overlay,
        [string] $SpoofParent = 'explorer.exe',
        [hashtable] $LoaderExtra = @{}
    )
    $loaderLines = [Collections.Generic.List[string]]::new()
    $loaderLines.Add('SpoofParent=' + $SpoofParent)
    foreach ($key in ($LoaderExtra.Keys | Sort-Object)) {
        $loaderLines.Add("$key=$($LoaderExtra[$key])")
    }
    $hide = if ($HideModule) { 'true' } else { 'false' }
    $overlay = if ($Overlay) { 'true' } else { 'false' }
    $text = @"
[Main]
RealAppId=480
FakeAppId=480
Language=english
BuildId=4242
InstallDir=$GameDir
UnlockAllDLC=false
[Misc]
Overlay=$overlay
HideModule=$hide
[Interfaces]
Apps=true
User=true
Utils=true
Storage=true
UserStats=true
Friends=true
UGC=true
Inventory=true
AppTicket=true
[DLC]
110902=Aurora Pass
[Storage]
DataDirectory=$DataDir
SchemaCache=schema.json
[UGC]
42=Shim Test Workshop
[ShimTest]
Enable=true
FlagOn=true
FlagOff=false
DlcCount=1
StatInt=ShimTestInt
StatFloat=ShimTestFloat
Achievement=ShimTestAch
AchievementName=Shim Test Achievement
AchievementDescription=Tested by SteamShim
Leaderboard=ShimTestBoard
FilePrefix=shimtest
InventoryDefinitionId=100
InventoryDefinitionName=Alpha
InventoryProperty=shimtest
InventoryValue=tested
WorkshopId=42
WorkshopTitle=Shim Test Workshop
WorkshopCount=1
WorkshopSize=3
[Loader]
$($loaderLines -join "`n")
"@
    [IO.File]::WriteAllText(
        (Join-Path $GameDir 'SteamShim.ini'),
        $text,
        [Text.UTF8Encoding]::new($false)
    )
}

function Assert-StealthReport {
    param(
        [string] $Scenario,
        [string] $Architecture,
        $Report,
        [switch] $ExpectDetected
    )
    $errors = [Collections.Generic.List[string]]::new()
    if ($ExpectDetected) {
        if ($Report.status -cne 'integrityFailed') { $errors.Add("status=$($Report.status)") }
        if ($Report.exitCode -ne 3) { $errors.Add("exitCode=$($Report.exitCode)") }
        if ($Report.playable -ne $false) { $errors.Add('playable is not false') }
        if ($Report.integrity.passed -ne $false) { $errors.Add('integrity.passed is not false') }
        if ($Report.integrity.failure -cne 'dllInjection') { $errors.Add("failure=$($Report.integrity.failure)") }
        if ($Report.integrity.dllInjection -cne 'detected') { $errors.Add("dllInjection=$($Report.integrity.dllInjection)") }
        if ([string]$Report.integrity.protectionFinding -notmatch [regex]::Escape('unexpectedAppModule:SteamShim.dll')) {
            $errors.Add("protectionFinding=$($Report.integrity.protectionFinding)")
        }
        if ($null -ne $Report.shim) { $errors.Add('shim report should be null') }
        if ($null -ne $Report.steam) { $errors.Add('steam report should be null') }
    } else {
        if ($Report.status -cne 'ready') { $errors.Add("status=$($Report.status)") }
        if ($Report.playable -ne $true) { $errors.Add('playable is not true') }
        if ($Report.exitCode -ne 0) { $errors.Add("exitCode=$($Report.exitCode)") }
        if ($Report.integrity.passed -ne $true) { $errors.Add('integrity.passed is not true') }
        if ($Report.integrity.failure -ne $null) { $errors.Add("failure=$($Report.integrity.failure)") }
        if ($Report.integrity.nativeDebugger -cne 'clear') { $errors.Add("nativeDebugger=$($Report.integrity.nativeDebugger)") }
        if ($Report.integrity.hooking -cne 'clear') { $errors.Add("hooking=$($Report.integrity.hooking)") }
        if ($Report.integrity.dllInjection -cne 'clear') { $errors.Add("dllInjection=$($Report.integrity.dllInjection)") }
        if ($Report.integrity.codeIntegrity -cne 'clear') { $errors.Add("codeIntegrity=$($Report.integrity.codeIntegrity)") }
        if ($Report.integrity.steamApiSignature -cne 'valid') { $errors.Add("steamApiSignature=$($Report.integrity.steamApiSignature)") }
        if ($Report.integrity.emulator -cne 'clear') { $errors.Add("emulator=$($Report.integrity.emulator)") }
        if ($Report.integrity.protectionFinding -ne $null) { $errors.Add("protectionFinding=$($Report.integrity.protectionFinding)") }
        if ($null -ne $Report.shim) { $errors.Add('shim report should be null without --shim-test') }
        if ($null -eq $Report.steam) {
            $errors.Add('steam report is null')
        } else {
            if ($Report.steam.appId -ne 480) { $errors.Add("steam.appId=$($Report.steam.appId)") }
            if ($Report.steam.buildId -ne 4242) { $errors.Add("steam.buildId=$($Report.steam.buildId)") }
            if ($Report.steam.language -cne 'english') { $errors.Add("steam.language=$($Report.steam.language)") }
        }
    }
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    if ($errors.Count -gt 0) {
        throw ("Report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

function Test-PreExistingLocalArtifactFailure {
    param([string] $Detail, [string[]] $AllowedTokens = @())
    if ($AllowedTokens.Count -eq 0 -or [string]::IsNullOrEmpty($Detail)) { return $false }
    $prefix = 'Local SteamShim artifact(s) are visible: '
    if (!$Detail.StartsWith($prefix, [StringComparison]::Ordinal) -or !$Detail.EndsWith('.')) {
        return $false
    }
    $body = $Detail.Substring($prefix.Length, $Detail.Length - $prefix.Length - 1)
    $parts = @($body -split '; ')
    if ($parts.Count -eq 0) { return $false }
    foreach ($part in $parts) {
        if ($part -match '^\+\d+$') { return $false }
        if ($AllowedTokens -notcontains $part) { return $false }
    }
    return $true
}

function Assert-CleanAuditReport {
    param(
        [string] $Scenario,
        [string] $Architecture,
        $Report,
        [string[]] $AllowedLocalArtifactTokens = @()
    )
    $errors = [Collections.Generic.List[string]]::new()
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    $classifiedHostLocalArtifacts = $false
    $property = $Report.integrity.PSObject.Properties['checks']
    if ($null -eq $property) {
        $errors.Add('integrity.checks is missing; the exposure audit did not run')
    } else {
        $checks = @($property.Value)
        if ($checks.Count -ne $expectedAuditChecks.Count) {
            $errors.Add("integrity.checks count=$($checks.Count), expected $($expectedAuditChecks.Count)")
        }
        foreach ($name in $expectedAuditChecks) {
            $check = @($checks | Where-Object { $_.name -ceq $name })
            if ($check.Count -ne 1) {
                $errors.Add("audit check $name count=$($check.Count), expected 1")
            } elseif ($check[0].status -cne 'passed') {
                $classifiedLocalArtifacts =
                    $name -ceq 'exposure.local-artifacts' -and
                    (Test-PreExistingLocalArtifactFailure -Detail $check[0].detail -AllowedTokens $AllowedLocalArtifactTokens)
                if ($classifiedLocalArtifacts) {
                    $classifiedHostLocalArtifacts = $true
                } else {
                    $errors.Add("audit check $name=$($check[0].status): $($check[0].detail)")
                }
            }
        }
    }
    if ($classifiedHostLocalArtifacts) {
        # Pre-existing host Library data is the only accepted failure: the report
        # must show the corresponding exposure block, and every other check
        # (including hidden-image/interface-origin/overlay-thread) still passed.
        if ($Report.status -cne 'integrityFailed') { $errors.Add("status=$($Report.status)") }
        if ($Report.playable -ne $false) { $errors.Add('playable is not false') }
        if ($Report.exitCode -ne 3) { $errors.Add("exitCode=$($Report.exitCode)") }
        if ($Report.integrity.passed -ne $false) { $errors.Add('integrity.passed is not false') }
        if ($Report.integrity.failure -cne 'exposure') { $errors.Add("integrity.failure=$($Report.integrity.failure)") }
    } else {
        if ($Report.status -cne 'ready') { $errors.Add("status=$($Report.status)") }
        if ($Report.playable -ne $true) { $errors.Add('playable is not true') }
        if ($Report.exitCode -ne 0) { $errors.Add("exitCode=$($Report.exitCode)") }
        if ($Report.integrity.passed -ne $true) { $errors.Add('integrity.passed is not true') }
        if ($null -ne $Report.integrity.failure) { $errors.Add("integrity.failure=$($Report.integrity.failure)") }
    }
    if ($errors.Count -gt 0) {
        throw ("Clean audit report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

function Assert-AuditNegativeReport {
    param([string] $Scenario, [string] $Architecture, $Report)
    $errors = [Collections.Generic.List[string]]::new()
    if ($Report.status -cne 'integrityFailed') { $errors.Add("status=$($Report.status)") }
    if ($Report.playable -ne $false) { $errors.Add('playable is not false') }
    if ($Report.exitCode -ne 3) { $errors.Add("exitCode=$($Report.exitCode)") }
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    if ($Report.integrity.passed -ne $false) { $errors.Add('integrity.passed is not false') }
    if ($Report.integrity.failure -cne 'exposure') { $errors.Add("integrity.failure=$($Report.integrity.failure)") }
    if ($Report.integrity.dllInjection -cne 'clear') {
        $errors.Add("dllInjection=$($Report.integrity.dllInjection); the hidden module must not be in the module list")
    }
    $property = $Report.integrity.PSObject.Properties['checks']
    if ($null -eq $property) {
        $errors.Add('integrity.checks is missing; the exposure audit did not run')
    } else {
        $checks = @($property.Value)
        if ($checks.Count -ne $expectedAuditChecks.Count) {
            $errors.Add("integrity.checks count=$($checks.Count), expected $($expectedAuditChecks.Count)")
        }
        foreach ($name in $expectedAuditChecks) {
            $check = @($checks | Where-Object { $_.name -ceq $name })
            if ($check.Count -ne 1) {
                $errors.Add("audit check $name count=$($check.Count), expected 1")
            }
        }
        # A hidden shim must surface the mapped image, the shim-owned interface
        # provenance and the shim-owned threads. Other checks can legitimately
        # fail as well in a shimmed normal run, so only these are required.
        foreach ($required in $hiddenShimAuditFailures) {
            $check = @($checks | Where-Object { $_.name -ceq $required })
            if ($check.Count -eq 1 -and $check[0].status -cne 'failed') {
                $errors.Add("$required=$($check[0].status): $($check[0].detail)")
            }
        }
        if (@($checks | Where-Object { $_.status -cne 'passed' }).Count -eq 0) {
            $errors.Add('no audit check reported a failure')
        }
    }
    if ($errors.Count -gt 0) {
        throw ("Exposure audit negative report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

function Assert-FunctionalReport {
    param(
        [string] $Scenario,
        [string] $Architecture,
        [string] $GameDir,
        [string] $DataDir,
        $Report
    )
    $errors = [Collections.Generic.List[string]]::new()
    if ($Report.status -cne 'ready') { $errors.Add("status=$($Report.status)") }
    if ($Report.playable -ne $true) { $errors.Add('playable is not true') }
    if ($Report.exitCode -ne 0) { $errors.Add("exitCode=$($Report.exitCode)") }
    if ($Report.integrity.passed -ne $true) { $errors.Add('integrity.passed is not true') }
    if ($Report.integrity.failure -ne $null) { $errors.Add("failure=$($Report.integrity.failure)") }
    if ($Report.integrity.dllInjection -cne 'clear') { $errors.Add("dllInjection=$($Report.integrity.dllInjection)") }
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    if ($null -eq $Report.shim) {
        $errors.Add('shim report is null')
    } else {
        if ($Report.shim.passed -ne $true) { $errors.Add('shim.passed is not true') }
        if ($Report.shim.failedCount -ne 0) { $errors.Add("shim.failedCount=$($Report.shim.failedCount)") }
        $checks = @($Report.shim.checks)
        if ($Report.shim.passedCount -ne $checks.Count) {
            $errors.Add("shim.passedCount=$($Report.shim.passedCount) of $($checks.Count)")
        }
        foreach ($name in $expectedChecks) {
            $check = @($checks | Where-Object { $_.name -ceq $name })
            if ($check.Count -eq 0) {
                $errors.Add("missing check $name")
            } elseif (@($check | Where-Object { $_.status -cne 'passed' }).Count -gt 0) {
                $errors.Add("check $name=$($check[0].status): $($check[0].detail)")
            }
        }
        $expectedModule = [IO.Path]::GetFullPath((Join-Path $GameDir 'SteamShim.dll'))
        if (![string]::Equals([IO.Path]::GetFullPath([string]$Report.shim.module), $expectedModule, [StringComparison]::OrdinalIgnoreCase)) {
            $errors.Add("shim.module=$($Report.shim.module)")
        }
        $expectedData = [IO.Path]::GetFullPath($DataDir)
        if (![string]::Equals([IO.Path]::GetFullPath([string]$Report.shim.dataDirectory), $expectedData, [StringComparison]::OrdinalIgnoreCase)) {
            $errors.Add("shim.dataDirectory=$($Report.shim.dataDirectory)")
        }
    }
    if ($null -eq $Report.steam) {
        $errors.Add('steam report is null')
    } else {
        if ($Report.steam.appId -ne 480) { $errors.Add("steam.appId=$($Report.steam.appId)") }
        if ($Report.steam.buildId -ne 4242) { $errors.Add("steam.buildId=$($Report.steam.buildId)") }
        if ($Report.steam.language -cne 'english') { $errors.Add("steam.language=$($Report.steam.language)") }
    }
    if ($errors.Count -gt 0) {
        throw ("Functional report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

foreach ($name in $demoX64Files) {
    if (!(Test-Path -LiteralPath (Join-Path $DemoX64 $name) -PathType Leaf)) {
        throw "Missing x64 demo file: $(Join-Path $DemoX64 $name). Run ./steam.ps1 demo first."
    }
}
if (!$SkipX86) {
    foreach ($name in $demoX86Files) {
        if (!(Test-Path -LiteralPath (Join-Path $DemoX86 $name) -PathType Leaf)) {
            throw "Missing x86 demo file: $(Join-Path $DemoX86 $name). Run ./steam.ps1 demo first."
        }
    }
}

$loaderX64 = Join-Path $LoaderDir 'SteamShim.Loader.exe'
if (!(Test-Path -LiteralPath $loaderX64 -PathType Leaf)) {
    throw "Missing x64 loader: $loaderX64. Run ./build.ps1 first."
}
$loaderX86 = $null
foreach ($candidate in @(
        (Join-Path $LoaderDir 'SteamShim.Loader.x86.exe'),
        (Join-Path $LoaderDir 'x86/SteamShim.Loader.exe')
    )) {
    if (Test-Path -LiteralPath $candidate -PathType Leaf) {
        $loaderX86 = $candidate
        break
    }
}
if (!$SkipX86 -and !$loaderX86) {
    throw "Missing x86 loader sibling under $LoaderDir."
}

$shimX64 = Join-Path $ShimDir 'SteamShim.dll'
$overlayX64 = Join-Path $ShimDir 'SteamShim.Overlay.dll'
$license = Join-Path $ShimDir 'MinHook-LICENSE.txt'
$shimX86 = Join-Path $ShimDir 'x86/SteamShim.dll'
$overlayX86 = Join-Path $ShimDir 'x86/SteamShim.Overlay.dll'
foreach ($file in @($shimX64, $overlayX64, $license)) {
    if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
        throw "Missing SteamShim file: $file. Run ./build.ps1 first."
    }
}
if (!$SkipX86) {
    foreach ($file in @($shimX86, $overlayX86)) {
        if (!(Test-Path -LiteralPath $file -PathType Leaf)) {
            throw "Missing x86 SteamShim file: $file. Run ./build.ps1 first."
        }
    }
}

if (!(Get-Process -Name steam -ErrorAction SilentlyContinue)) {
    throw 'Steam is not running. Start the Steam client, sign in, and retry.'
}

$script:ExplorerAvailable =
    $null -ne (Get-Process -Name explorer -ErrorAction SilentlyContinue)

function Get-MethodLabel([string] $Method) {
    switch ($Method) {
        'auto' { return 'LoadLibraryW via CreateRemoteThread' }
        'loadlib' { return 'LoadLibraryW via CreateRemoteThread' }
        'nt' { return 'LoadLibraryW via NtCreateThreadEx' }
        'apc' { return 'LoadLibraryW via QueueUserAPC' }
        'hijack' { return 'LoadLibraryW via Thread-Hijack' }
        default { return $null }
    }
}

function Assert-LoaderOutput {
    param(
        [string] $Scenario,
        [string] $Output,
        [int] $ExitCode,
        [string] $Method,
        [string] $Architecture,
        [string] $LoaderArchitecture,
        [bool] $Watch,
        [bool] $Attach,
        [bool] $SpoofParentOn,
        [bool] $Verified = $true,
        [switch] $ExpectDetected
    )
    $errors = [Collections.Generic.List[string]]::new()
    $expectedExit = if ($ExpectDetected) { 3 } else { 0 }
    if ($ExitCode -ne $expectedExit) {
        $errors.Add("loader exit code $ExitCode (expected $expectedExit)")
    }
    if ($Output -notmatch [regex]::Escape('Injected:')) {
        $errors.Add("missing 'Injected:'")
    }
    if ($Verified -and $Output -notmatch [regex]::Escape("Verified: 'SteamShim.dll' is loaded in the target")) {
        $errors.Add("missing 'Verified: SteamShim.dll is loaded'")
    }
    $label = Get-MethodLabel $Method
    if ($label -and $Output -notmatch [regex]::Escape($label)) {
        $errors.Add("method label '$label' missing")
    }
    if ($Architecture -eq 'x86' -and $LoaderArchitecture -eq 'x64' -and
        $Output -notmatch [regex]::Escape('delegating the entire launch to')) {
        $errors.Add('x64 loader did not delegate the x86 target')
    }

    # x64 direct launches ( not watch / attach ) use the module-initializer
    # bootstrap with the readiness handshake. x86 and the attach/watch paths
    # still call SteamShim_Attach explicitly.
    $explicitBootstrap = $Architecture -eq 'x86' -or $LoaderArchitecture -eq 'x86' -or $Watch -or $Attach
    if ($explicitBootstrap) {
        if ($Output -notmatch [regex]::Escape("Bootstrap: 'SteamShim_Attach' executed in the target (return value 1)")) {
            $errors.Add("missing explicit SteamShim_Attach bootstrap")
        }
    } else {
        if ($Output -notmatch [regex]::Escape("Bootstrap: 'SteamShim.dll' module-initializer completed in the target")) {
            $errors.Add('missing module-initializer bootstrap confirmation')
        }
        if ($Output -match [regex]::Escape("Bootstrap: 'SteamShim_Attach' executed")) {
            $errors.Add('loader called SteamShim_Attach although the direct launch should use the self-bootstrap')
        }
    }

    $parent = $null
    $matches = [regex]::Matches($Output, 'before CreateProcessW:.*?parent=0x([0-9A-Fa-f]+)')
    if ($matches.Count -gt 0) {
        $parent = $matches[$matches.Count - 1].Groups[1].Value
    }
    if ($SpoofParentOn) {
        if ($null -ne $parent -and [Convert]::ToInt64($parent, 16) -eq 0 -and $script:ExplorerAvailable) {
            $errors.Add('SpoofParent=on but the loader started the target without a parent handle')
        }
    } elseif ($null -ne $parent -and [Convert]::ToInt64($parent, 16) -ne 0) {
        $errors.Add('SpoofParent=off but the loader supplied a parent handle')
    }

    if ($Output -match 'Verification failed') {
        $errors.Add("loader reported a verification failure")
    }
    if ($Output -match 'Injection into .* failed') {
        $errors.Add('loader reported a failed injection')
    }

    if ($errors.Count -gt 0) {
        $tail = ($Output -split "`r?`n" | Select-Object -Last 30) -join "`n"
        throw ("Loader output validation failed for '$Scenario':`n - " + ($errors -join "`n - ") + "`n--- loader output (tail) ---`n$tail")
    }
}

function Invoke-DemoScenario {
    param(
        [string] $Name,
        [string] $Architecture,
        [string] $LoaderArchitecture,
        [string] $Mode,                    # stealth | detected | functional | watch
        [string] $Method = 'auto',
        [bool] $HideModule = $true,
        [bool] $Overlay = $true,
        [bool] $SpoofParent = $true,
        [bool] $Verify = $true,
        [bool] $NoWait = $false,
        [string] $Bootstrap = 'default',
        [bool] $SuppressAudit = $true,
        [string[]] $ExtraLoaderArgs = @()
    )
    $root = Join-Path $work "scenarios/$Name"
    $dataDir = Join-Path $root 'data'
    $null = New-Item -ItemType Directory -Path $dataDir -Force
    $reportPath = Join-Path $root 'report.json'
    $tracePath = Join-Path $root 'demo.log'
    $shimTrace = Join-Path $root 'shim.log'
    $gameDir = if ($Architecture -eq 'x64') { $gameX64 } else { $gameX86 }
    $loader = if ($LoaderArchitecture -eq 'x64') { $loaderX64 } else { $loaderX86 }
    $demo = Join-Path $gameDir 'SteamShim.Demo.exe'
    $shim = Join-Path $gameDir 'SteamShim.dll'
    $ini = Join-Path $gameDir 'SteamShim.ini'
    $spoofText = if ($SpoofParent) { 'explorer.exe' } else { 'off' }
    Write-ShimConfig $gameDir $dataDir $HideModule $Overlay $spoofText
    $null = Remove-Item -LiteralPath $reportPath -Force -ErrorAction SilentlyContinue
    $null = Remove-Item -LiteralPath $tracePath -Force -ErrorAction SilentlyContinue
    $null = Remove-Item -LiteralPath $shimTrace -Force -ErrorAction SilentlyContinue
    Stop-DemoProcesses $work

    $loaderArgs = [Collections.Generic.List[string]]::new()
    $loaderArgs.Add($demo)
    $loaderArgs.Add('--dll'); $loaderArgs.Add($shim)
    $loaderArgs.Add('--ini'); $loaderArgs.Add($ini)
    $loaderArgs.Add('--method'); $loaderArgs.Add($Method)
    if ($Verify) { $loaderArgs.Add('--verify') }
    if ($NoWait) { $loaderArgs.Add('--no-wait') }
    if ($Bootstrap -eq 'off') { $loaderArgs.Add('--bootstrap'); $loaderArgs.Add('off') }
    if (!$SpoofParent) { $loaderArgs.Add('--spoof-parent'); $loaderArgs.Add('off') }
    foreach ($arg in $ExtraLoaderArgs) { $loaderArgs.Add($arg) }
    $loaderArgs.Add('--verbose')
    $loaderArgs.Add('--args')

    $demoArgs = [Collections.Generic.List[string]]::new()
    # Functional and stealth scenarios suppress the exposure audit; the
    # dedicated audit scenario sets SuppressAudit=false.
    $demoArgs.Add('--report'); $demoArgs.Add($reportPath)
    if ($Mode -eq 'functional' -or $Mode -eq 'watch') {
        $demoArgs.Add('--shim-test')
        $demoArgs.Add('--probe')
    } else {
        $demoArgs.Add('--probe')
    }
    foreach ($arg in $demoArgs) { $loaderArgs.Add($arg) }

    $capture = $null
    $output = ''
    try {
        $debugPath = if ($SuppressAudit) { $shimTrace } else { '' }
        $capture = Start-CapturedProcess $loader $loaderArgs.ToArray() $gameDir $tracePath -DebugPath $debugPath -TimeoutMs 120000 -SuppressExposureAudit:$SuppressAudit -CleanExposureEnvironment:(!$SuppressAudit)
        if ($capture.TimedOut) { throw 'Loader timed out.' }
        $output = (Get-TaskText $capture.StandardOutputTask) + "`n" + (Get-TaskText $capture.StandardErrorTask)
        if ($Mode -eq 'watch') {
            # In watch mode the loader waits for the root and the watcher; the
            # demo report is written before it exits.
            $report = Wait-ForReport $reportPath 5000
            if ($null -eq $report) { throw 'Watch-mode demo did not write a report.' }
        } elseif ($NoWait) {
            if (Test-Path -LiteralPath $reportPath -PathType Leaf) {
                throw 'The loader waited for the demo although --no-wait was requested.'
            }
            $report = Wait-ForReport $reportPath 60000
            if ($null -eq $report) { throw 'The no-wait demo did not write a report.' }
            if (!(Wait-ForDemoExit $work 15000)) { throw 'The no-wait demo did not exit.' }
        } else {
            # A HideModule direct launch detaches the loader after injection;
            # the target may still be starting or running its probe.
            $report = Wait-ForReport $reportPath 30000
            if ($null -eq $report) { throw 'The demo did not write a report.' }
        }
        if ($null -eq $report) { throw 'No demo report is available.' }

        $loaderArch = $LoaderArchitecture
        Assert-LoaderOutput $Name $output $capture.ExitCode $Method $Architecture $loaderArch ($Mode -eq 'watch') $false $SpoofParent $Verify -ExpectDetected:($Mode -eq 'detected')
        if ($Mode -eq 'detected') {
        Assert-StealthReport $Name $Architecture $report -ExpectDetected
        } elseif ($Mode -eq 'audit') {
            Assert-AuditNegativeReport $Name $Architecture $report
        } elseif ($Mode -eq 'functional' -or $Mode -eq 'watch') {
            Assert-FunctionalReport $Name $Architecture $gameDir $dataDir $report
        } else {
        Assert-StealthReport $Name $Architecture $report
        }
        $checkCount = if ($null -ne $report.shim) { @($report.shim.checks).Count } else { 0 }
        $auditState = if ($SuppressAudit) { 'skipped' } else { 'enforced' }
        Write-Output "PASS: $Name (mode=$Mode, architecture=$Architecture, method=$Method, loader exit=$($capture.ExitCode), shim checks=$checkCount, exposure audit=$auditState)"
    } catch {
        Stop-DemoProcesses $work
        $failure = $_.Exception.Message
        $loaderOut = ''
        $loaderErr = ''
        if ($null -ne $capture) {
            $loaderOut = Get-TaskText $capture.StandardOutputTask 5000
            $loaderErr = Get-TaskText $capture.StandardErrorTask 5000
        }
        $traceTail = ''
        if (Test-Path -LiteralPath $tracePath -PathType Leaf) {
            $traceTail = (Get-Content -LiteralPath $tracePath -Tail 20) -join "`n"
        }
        $message = "Scenario '$Name' failed: $failure"
        if ($loaderOut) { $message += "`n--- loader stdout ---`n$loaderOut" }
        if ($loaderErr) { $message += "`n--- loader stderr ---`n$loaderErr" }
        if ($traceTail) { $message += "`n--- demo trace (tail) ---`n$traceTail" }
        throw $message
    }
}

function Invoke-AttachScenario {
    param(
        [string] $Name,
        [string] $Architecture
    )
    $root = Join-Path $work "scenarios/$Name"
    $dataDir = Join-Path $root 'data'
    $null = New-Item -ItemType Directory -Path $dataDir -Force
    $reportPath = Join-Path $root 'report.json'
    $tracePath = Join-Path $root 'demo.log'
    $shimTrace = Join-Path $root 'shim.log'
    $gameDir = if ($Architecture -eq 'x64') { $gameX64 } else { $gameX86 }
    $loader = if ($Architecture -eq 'x64') { $loaderX64 } else { $loaderX86 }
    $demo = Join-Path $gameDir 'SteamShim.Demo.exe'
    $shim = Join-Path $gameDir 'SteamShim.dll'
    $ini = Join-Path $gameDir 'SteamShim.ini'
    Write-ShimConfig $gameDir $dataDir $false $false 'off'
    $null = Remove-Item -LiteralPath $reportPath -Force -ErrorAction SilentlyContinue
    $null = Remove-Item -LiteralPath $tracePath -Force -ErrorAction SilentlyContinue
    $null = Remove-Item -LiteralPath $shimTrace -Force -ErrorAction SilentlyContinue
    Stop-DemoProcesses $work

    $psi = [Diagnostics.ProcessStartInfo]::new($demo)
    # --wait-shim only proves the DLL is mapped; the loader runs the explicit
    # SteamShim_Attach call after the injection thread returns. Leave it time
    # to install the hooks before Steam initializes.
    foreach ($argument in @('--probe', '--shim-test', '--wait-shim', '15000', '--start-delay', '2000', '--report', $reportPath)) {
        $psi.ArgumentList.Add($argument)
    }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $gameDir
    $psi.Environment['STEAMSHIM_QUIET'] = '1'
    $psi.Environment['SHIM_TEST_LOG'] = $tracePath
    $psi.Environment['SHIM_DEBUG_LOG'] = $shimTrace
    Set-ExposureAuditSuppression $psi 'functional attach scenario'
    foreach ($name in @('STEAMSHIM_DISABLE_SELF_BOOTSTRAP', 'STEAMSHIM_READY_EVENT', 'STEAMSHIM_EARLY_CLOAK')) {
        $psi.Environment.Remove($name) | Out-Null
    }
    $demoProcess = $null
    $capture = $null
    $output = ''
    try {
        $demoProcess = [Diagnostics.Process]::Start($psi)
        $demoOut = $demoProcess.StandardOutput.ReadToEndAsync()
        $demoErr = $demoProcess.StandardError.ReadToEndAsync()
        Start-Sleep -Milliseconds 400
        $loaderArgs = @(
            '--attach', [string]$demoProcess.Id,
            '--dll', $shim,
            '--ini', $ini,
            '--verify', '--verbose'
        )
        $capture = Start-CapturedProcess $loader $loaderArgs $gameDir $tracePath -DebugPath $shimTrace -TimeoutMs 30000 -SuppressExposureAudit
        if ($capture.TimedOut) { throw 'Loader timed out during --attach.' }
        $output = (Get-TaskText $capture.StandardOutputTask) + "`n" + (Get-TaskText $capture.StandardErrorTask)
        if (!$demoProcess.WaitForExit(30000)) { throw 'The demo did not exit after the attach.' }
        $null = Get-TaskText $demoOut 5000
        $null = Get-TaskText $demoErr 5000
        if ($demoProcess.ExitCode -ne 0) {
            throw "The attached demo exited with code $($demoProcess.ExitCode)."
        }
        $report = Wait-ForReport $reportPath 5000
        if ($null -eq $report) { throw 'The attached demo did not write a report.' }
        Assert-LoaderOutput $Name $output $capture.ExitCode 'loadlib' $Architecture $Architecture $false $true $false
        Assert-FunctionalReport $Name $Architecture $gameDir $dataDir $report
        Write-Output "PASS: $Name (mode=attach, architecture=$Architecture, loader exit=$($capture.ExitCode), exposure audit=skipped)"
    } catch {
        Stop-DemoProcesses $work
        $failure = $_.Exception.Message
        if ($null -ne $demoProcess -and !$demoProcess.HasExited) {
            try { $demoProcess.Kill($true) } catch { }
        }
        $loaderOut = ''
        if ($null -ne $capture) { $loaderOut = Get-TaskText $capture.StandardOutputTask 5000 }
        $message = "Attach scenario '$Name' failed: $failure"
        if ($loaderOut) { $message += "`n--- loader stdout ---`n$loaderOut" }
        throw $message
    }
}

function Get-HostLocalArtifactTokens {
    # Host Library data under %LOCALAPPDATA%\SteamShim is not created by this
    # clean package run. Record exactly what exists beforehand so the audit may
    # classify only those pre-existing entries; any new file, window, local
    # directory or welcome marker is still a failure.
    $localRoot = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData)) 'SteamShim'
    $tokens = [Collections.Generic.List[string]]::new()
    if (Test-Path -LiteralPath $localRoot -PathType Container) {
        $tokens.Add("localData:$localRoot")
        foreach ($marker in @(Get-ChildItem -LiteralPath $localRoot -Recurse -Filter 'welcome.mark' -File -ErrorAction SilentlyContinue)) {
            $tokens.Add("welcomeMarker:$($marker.FullName)")
        }
    }
    return $tokens
}

function Invoke-CleanAuditScenario {
    param([string] $Name)
    $root = Join-Path $work "scenarios/$Name"
    $gameDir = Join-Path $root 'game'
    $reportPath = Join-Path $root 'report.json'
    $tracePath = Join-Path $root 'clean.log'
    $null = New-Item -ItemType Directory -Path $gameDir -Force
    foreach ($file in $demoX64Files) {
        Copy-Item -LiteralPath (Join-Path $DemoX64 $file) -Destination $gameDir -Force
    }
    Write-Fixture $gameDir
    $demo = Join-Path $gameDir 'SteamShim.Demo.exe'
    $null = Remove-Item -LiteralPath $reportPath, $tracePath -Force -ErrorAction SilentlyContinue
    Stop-DemoProcesses $work
    $preExistingTokens = @(Get-HostLocalArtifactTokens)
    $capture = $null
    try {
        # No shim, no loader and no suppression: the mandatory audit must run
        # against the real Steam client. Pre-existing host Library data may be
        # classified separately; every other check must pass.
        $capture = Start-CapturedProcess $demo @('--probe', '--report', $reportPath) $gameDir $tracePath -TimeoutMs 90000 -CleanExposureEnvironment
        if ($capture.TimedOut) { throw 'Clean audit demo timed out.' }
        $output = (Get-TaskText $capture.StandardOutputTask) + "`n" + (Get-TaskText $capture.StandardErrorTask)
        $report = Wait-ForReport $reportPath 5000
        if ($null -eq $report) { throw "The clean audit demo did not write a report.`n$output" }
        Assert-CleanAuditReport $Name 'x64' $report -AllowedLocalArtifactTokens $preExistingTokens
        if ($capture.ExitCode -ne $report.exitCode) {
            throw "The clean audit demo exited with code $($capture.ExitCode), report exitCode=$($report.exitCode).`n$output"
        }
        $localCheck = @($report.integrity.checks | Where-Object { $_.name -ceq 'exposure.local-artifacts' })
        $classifiedHostLocalArtifacts =
            $preExistingTokens.Count -gt 0 -and
            $localCheck.Count -eq 1 -and
            $localCheck[0].status -cne 'passed'
        if ($classifiedHostLocalArtifacts) {
            Write-Output "  exposure.local-artifacts: pre-existing host artifacts classified: $($preExistingTokens -join '; ')"
        }
        Write-Output "PASS: $Name (mode=clean-audit, architecture=x64, exposure audit=enforced, checks=$($expectedAuditChecks.Count), classifiedHostLocalArtifacts=$classifiedHostLocalArtifacts, demo exit=$($capture.ExitCode))"
    } catch {
        Stop-DemoProcesses $work
        $failure = $_.Exception.Message
        $out = ''
        if ($null -ne $capture) { $out = Get-TaskText $capture.StandardOutputTask 5000 }
        $message = "Clean audit scenario '$Name' failed: $failure"
        if ($out) { $message += "`n--- demo stdout ---`n$out" }
        throw $message
    }
}

$work = [IO.Directory]::CreateTempSubdirectory('SteamShim-Stealth-').FullName
$gameX64 = Join-Path $work 'game-x64'
$gameX86 = Join-Path $work 'game-x86'
$failed = $false
try {
    $null = New-Item -ItemType Directory -Path $gameX64 -Force
    foreach ($name in $demoX64Files) {
        Copy-Item -LiteralPath (Join-Path $DemoX64 $name) -Destination $gameX64 -Force
    }
    foreach ($file in @($shimX64, $overlayX64, $license)) {
        Copy-Item -LiteralPath $file -Destination $gameX64 -Force
    }
    Write-Fixture $gameX64
    if (!$SkipX86) {
        $null = New-Item -ItemType Directory -Path $gameX86 -Force
        foreach ($name in $demoX86Files) {
            Copy-Item -LiteralPath (Join-Path $DemoX86 $name) -Destination $gameX86 -Force
        }
        foreach ($file in @($shimX86, $overlayX86)) {
            Copy-Item -LiteralPath $file -Destination $gameX86 -Force
        }
        Copy-Item -LiteralPath $license -Destination $gameX86 -Force
        Write-Fixture $gameX86
    }

    $scenarios = [Collections.Generic.List[hashtable]]::new()
    foreach ($method in @('auto', 'loadlib', 'nt', 'apc', 'hijack')) {
        $scenarios.Add(@{
            Name = "x64-$method"; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
            Method = $method; HideModule = $true; Overlay = $true; SpoofParent = $true
        })
    }
    $scenarios.Add(@{
        Name = 'x64-loadlib-no-overlay'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
        Method = 'loadlib'; HideModule = $true; Overlay = $false; SpoofParent = $true
    })
    $scenarios.Add(@{
        Name = 'x64-loadlib-bootstrap-off'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
        Method = 'loadlib'; HideModule = $true; Overlay = $true; Bootstrap = 'off'
    })
    $scenarios.Add(@{
        Name = 'x64-loadlib-no-wait'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
        Method = 'loadlib'; HideModule = $true; Overlay = $true; NoWait = $true
    })
    $scenarios.Add(@{
        Name = 'x64-loadlib-verify-off'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
        Method = 'loadlib'; HideModule = $true; Overlay = $true; Verify = $false
    })
    $scenarios.Add(@{
        Name = 'x64-loadlib-spoof-off'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'stealth'
        Method = 'loadlib'; HideModule = $true; Overlay = $true; SpoofParent = $false
    })
    $scenarios.Add(@{
        Name = 'x64-loadlib-visible'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'detected'
        Method = 'loadlib'; HideModule = $false; Overlay = $false; SpoofParent = $true
    })
    $scenarios.Add(@{
        Name = 'x64-exposure-audit'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'audit'
        Method = 'loadlib'; HideModule = $true; Overlay = $true; SpoofParent = $true; SuppressAudit = $false
    })
    if (!$SkipFunctional) {
        $scenarios.Add(@{
            Name = 'x64-loadlib-shimtest'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'functional'
            Method = 'loadlib'; HideModule = $false; Overlay = $false; SpoofParent = $false
        })
        $scenarios.Add(@{
            Name = 'x64-loadlib-watch'; Architecture = 'x64'; LoaderArchitecture = 'x64'; Mode = 'watch'
            Method = 'loadlib'; HideModule = $false; Overlay = $false; SpoofParent = $false
            ExtraLoaderArgs = @('--inject', 'SteamShim.Demo.exe', '--pollms', '25', '--linger', '0')
        })
    }
    if (!$SkipX86) {
        foreach ($method in @('auto', 'loadlib', 'nt', 'apc', 'hijack')) {
            $scenarios.Add(@{
                Name = "x86-$method"; Architecture = 'x86'; LoaderArchitecture = 'x86'; Mode = 'stealth'
                Method = $method; HideModule = $true; Overlay = $true; SpoofParent = $true
            })
        }
        $scenarios.Add(@{
            Name = 'x86-delegate'; Architecture = 'x86'; LoaderArchitecture = 'x64'; Mode = 'stealth'
            Method = 'loadlib'; HideModule = $true; Overlay = $true; SpoofParent = $true
        })
        $scenarios.Add(@{
            Name = 'x86-loadlib-no-wait'; Architecture = 'x86'; LoaderArchitecture = 'x86'; Mode = 'stealth'
            Method = 'loadlib'; HideModule = $true; Overlay = $true; NoWait = $true
        })
        $scenarios.Add(@{
            Name = 'x86-loadlib-visible'; Architecture = 'x86'; LoaderArchitecture = 'x86'; Mode = 'detected'
            Method = 'loadlib'; HideModule = $false; Overlay = $false; SpoofParent = $true
        })
        $scenarios.Add(@{
            Name = 'x86-exposure-audit'; Architecture = 'x86'; LoaderArchitecture = 'x86'; Mode = 'audit'
            Method = 'loadlib'; HideModule = $true; Overlay = $true; SpoofParent = $true; SuppressAudit = $false
        })
        if (!$SkipFunctional) {
            $scenarios.Add(@{
                Name = 'x86-loadlib-shimtest'; Architecture = 'x86'; LoaderArchitecture = 'x86'; Mode = 'functional'
                Method = 'loadlib'; HideModule = $false; Overlay = $false; SpoofParent = $false
            })
        }
    }

    foreach ($scenario in $scenarios) {
        Invoke-DemoScenario @scenario
    }

    Invoke-CleanAuditScenario 'x64-clean-audit'

    if (!$SkipFunctional) {
        Invoke-AttachScenario 'x64-attach' 'x64'
        if (!$SkipX86) { Invoke-AttachScenario 'x86-attach' 'x86' }
    }

    # Zero-argument start: the loader is copied next to the game and reads
    # everything from SteamShim.ini ( Exe, Dll, Method, Verify, Args, WorkDir,
    # Log, SpoofParent, Verbose ).
    $iniOnlyName = 'x64-ini-only'
    $iniOnlyRoot = Join-Path $work "scenarios/$iniOnlyName"
    $iniOnlyData = Join-Path $iniOnlyRoot 'data'
    $null = New-Item -ItemType Directory -Path $iniOnlyData -Force
    $iniOnlyReport = Join-Path $iniOnlyRoot 'report.json'
    $iniOnlyLog = Join-Path $iniOnlyRoot 'loader.log'
    $iniOnlyTrace = Join-Path $iniOnlyRoot 'demo.log'
    $iniOnlyShimTrace = Join-Path $iniOnlyRoot 'shim.log'
    $iniOnlyLoader = Join-Path $gameX64 'SteamShim.Loader.exe'
    Copy-Item -LiteralPath $loaderX64 -Destination $iniOnlyLoader -Force
    $iniOnlyExtra = @{
        Exe = 'SteamShim.Demo.exe'
        Dll = 'SteamShim.dll'
        Method = 'auto'
        Bootstrap = 'SteamShim_Attach'
        Verify = 'true'
        Args = "--probe --report `"$iniOnlyReport`""
        WorkDir = $gameX64
        Log = $iniOnlyLog
        Verbose = 'true'
    }
    Write-ShimConfig $gameX64 $iniOnlyData $true $true 'explorer.exe' $iniOnlyExtra
    $null = Remove-Item -LiteralPath $iniOnlyReport, $iniOnlyLog, $iniOnlyTrace, $iniOnlyShimTrace -Force -ErrorAction SilentlyContinue
    Stop-DemoProcesses $work
    try {
        $capture = Start-CapturedProcess $iniOnlyLoader @() $gameX64 $iniOnlyTrace -DebugPath $iniOnlyShimTrace -TimeoutMs 120000 -SuppressExposureAudit
        if ($capture.TimedOut) { throw 'INI-only loader timed out.' }
        $iniOutput = (Get-TaskText $capture.StandardOutputTask) + "`n" + (Get-TaskText $capture.StandardErrorTask)
        $iniReport = Wait-ForReport $iniOnlyReport 30000
        if ($null -eq $iniReport) { throw 'The INI-only demo did not write a report.' }
        Assert-LoaderOutput $iniOnlyName $iniOutput $capture.ExitCode 'auto' 'x64' 'x64' $false $false $true
    Assert-StealthReport $iniOnlyName 'x64' $iniReport
        if (!(Test-Path -LiteralPath $iniOnlyLog -PathType Leaf)) {
            throw 'The INI-only loader did not write its Log file.'
        }
        if ((Get-Content -LiteralPath $iniOnlyLog -Raw) -notmatch 'Injected:') {
            throw 'The INI-only loader log does not contain the injection.'
        }
        Write-Output "PASS: $iniOnlyName (mode=stealth, architecture=x64, INI-driven start, loader exit=$($capture.ExitCode), exposure audit=skipped)"
    } catch {
        Stop-DemoProcesses $work
        $failure = $_.Exception.Message
        $loaderOut = ''
        if ($null -ne $capture) { $loaderOut = Get-TaskText $capture.StandardOutputTask 5000 }
        $message = "Scenario '$iniOnlyName' failed: $failure"
        if ($loaderOut) { $message += "`n--- loader stdout ---`n$loaderOut" }
        throw $message
    } finally {
        # The extra loader copy must not linger in the shared game folder for
        # the ( already finished ) scenarios above; nothing else uses it.
        Remove-Item -LiteralPath $iniOnlyLoader -Force -ErrorAction SilentlyContinue
    }

    Write-Output 'PASS: all SteamShim demo stealth scenarios'
} catch {
    $failed = $true
    Write-Output "Work directory kept: $work"
    throw
} finally {
    Stop-DemoProcesses $work
    if (!$failed -and !$KeepWork) {
        $temp = Get-Item -LiteralPath $work -Force
        if ($temp.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
            $temp.Name -like 'SteamShim-Stealth-*' -and
            !($temp.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    } elseif ($KeepWork) {
        Write-Output "Work directory kept: $work"
    }
}
