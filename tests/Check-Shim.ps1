#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $DemoX64 = '',
    [string] $DemoX86 = '',
    [string] $LoaderDir = '',
    [string] $ShimDir = '',
    [switch] $SkipX86,
    [switch] $KeepWork
)

# Live end-to-end checks for the SteamShim demo, Core, Native and Loader.
# This script starts real Steamworks clients and injects SteamShim.dll through
# SteamShim.Loader.exe. It needs a running, signed-in Steam client.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$repo = Split-Path -Parent $PSScriptRoot
if (!$DemoX64) { $DemoX64 = Join-Path $repo 'artifacts/demo' }
if (!$DemoX86) { $DemoX86 = Join-Path $repo 'artifacts/demo-x86' }
if (!$LoaderDir) { $LoaderDir = Join-Path $repo 'artifacts/loader-dist' }
if (!$ShimDir) { $ShimDir = Join-Path $repo 'artifacts/steamshim-dist' }
$DemoX64 = (Resolve-Path -LiteralPath $DemoX64).Path
if (!$SkipX86) { $DemoX86 = (Resolve-Path -LiteralPath $DemoX86).Path }
$LoaderDir = (Resolve-Path -LiteralPath $LoaderDir).Path
$ShimDir = (Resolve-Path -LiteralPath $ShimDir).Path

function Stop-ShimTestGames([string] $Root) {
    $prefix = $Root.TrimEnd('\') + '\'
    foreach ($process in @(Get-Process -Name 'SteamShim.Demo' -ErrorAction SilentlyContinue)) {
        try {
            if ($process.Path -and $process.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                $process.Kill()
            }
        } catch {
            # The process may have exited between the enumeration and Kill.
        }
    }
}

function Wait-ForGameExit([string] $Root, [int] $TimeoutMs) {
    $prefix = $Root.TrimEnd('\') + '\'
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        $running = $false
        foreach ($process in @(Get-Process -Name 'SteamShim.Demo' -ErrorAction SilentlyContinue)) {
            try {
                if ($process.Path -and $process.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                    $running = $true
                    break
                }
            } catch {
                # Ignore processes that vanished during the check.
            }
        }
        if (!$running) { return $true }
        Start-Sleep -Milliseconds 100
    }
    return $false
}

function Get-TaskText($Task, [int] $TimeoutMs = 10000) {
    try {
        if ($Task.Wait($TimeoutMs)) { return $Task.Result }
    } catch {
        return '<output unavailable>'
    }
    return '<output unavailable>'
}

function Start-CapturedProcess {
    param(
        [string] $FilePath,
        [string[]] $Arguments,
        [string] $WorkingDirectory,
        [string] $TracePath,
        [int] $TimeoutMs,
        [switch] $CleanExposureEnvironment
    )
    $psi = [Diagnostics.ProcessStartInfo]::new($FilePath)
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $WorkingDirectory
    # With HideModule=true the promoted exposure.client-path-env check requires
    # a process environment free of product-named test instrumentation.
    if (!$CleanExposureEnvironment) {
        $psi.Environment['STEAMSHIM_QUIET'] = '1'
        $psi.Environment['SHIM_TEST_LOG'] = $TracePath
    }
    $process = [Diagnostics.Process]::Start($psi)
    $outTask = $process.StandardOutput.ReadToEndAsync()
    $errTask = $process.StandardError.ReadToEndAsync()
    $exited = $process.WaitForExit($TimeoutMs)
    if (!$exited) {
        try { $process.Kill($true) } catch { }
        $process.WaitForExit()
    }
    return [pscustomobject]@{
        Process = $process
        StandardOutputTask = $outTask
        StandardErrorTask = $errTask
        TimedOut = !$exited
        ExitCode = $process.ExitCode
    }
}

function Wait-ForReport([string] $Path, [int] $TimeoutMs) {
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path -LiteralPath $Path -PathType Leaf) {
            try {
                $report = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
                if ($report.schemaVersion -eq 1) { return $report }
            } catch {
                # The demo replaces the report atomically; retry on a partial read.
            }
        }
        Start-Sleep -Milliseconds 100
    }
    return $null
}

function Get-ShimConfigText(
    [string] $GameDir,
    [string] $DataDir,
    [string[]] $DisabledInterfaces = @(),
    [bool] $HideModule = $false
) {
    $interfaceNames = 'Apps', 'User', 'Utils', 'Storage', 'UserStats', 'Friends', 'UGC', 'Inventory', 'AppTicket'
    $interfaceLines = foreach ($name in $interfaceNames) {
        $value = if ($DisabledInterfaces -contains $name) { 'false' } else { 'true' }
        "$name=$value"
    }
    $hideModuleText = if ($HideModule) { 'true' } else { 'false' }
    $text = @"
[Main]
RealAppId=480
FakeAppId=480
Language=english
BuildId=4242
InstallDir=$GameDir
UnlockAllDLC=false
[Misc]
Overlay=false
HideModule=$hideModuleText
[Interfaces]
$($interfaceLines -join "`n")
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
SpoofParent=off
"@
    return $text
}

function Write-ShimConfig(
    [string] $GameDir,
    [string] $DataDir,
    [string[]] $DisabledInterfaces = @(),
    [bool] $HideModule = $false
) {
    [IO.File]::WriteAllText(
        (Join-Path $GameDir 'SteamShim.ini'),
        (Get-ShimConfigText $GameDir $DataDir $DisabledInterfaces $HideModule),
        [Text.UTF8Encoding]::new($false)
    )
}

function New-IniMap([string] $Text) {
    $payload = [Text.Encoding]::UTF8.GetBytes($Text)
    $capacity = 8 + $payload.Length
    $name = 'Local\' + [Guid]::NewGuid().ToString('N')
    $file = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($name, $capacity)
    $view = $file.CreateViewAccessor(
        0,
        $capacity,
        [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite
    )
    $header = [byte[]]::new(8)
    [BitConverter]::GetBytes([int]$payload.Length).CopyTo($header, 0)
    $view.WriteArray(0, $header, 0, 8)
    $view.WriteArray(8, $payload, 0, $payload.Length)
    $view.Flush()
    return [pscustomobject]@{ Name = $name; File = $file; View = $view }
}

function Close-IniMap($Map) {
    if ($null -eq $Map) { return }
    $Map.View.Dispose()
    $Map.File.Dispose()
}

function Quote-GameArguments([string[]] $Arguments) {
    $quoted = foreach ($argument in $Arguments) {
        if ($argument -match '[\s"]') {
            '"' + ($argument -replace '"', '\"') + '"'
        } else {
            $argument
        }
    }
    return ($quoted -join ' ')
}

function Write-Fixture([string] $GameDir) {
    $schema = '{"game":{"availableGameStats":{"stats":[{"name":"ShimTestInt"},{"name":"ShimTestFloat"}],"achievements":[{"name":"ShimTestAch","displayName":"Shim Test Achievement","description":"Tested by SteamShim","hidden":0}]}}}'
    $inventory = '{"item_definition_ids":[100,200],"items_count":2,"100":{"name":"Alpha","available_properties":"name"},"200":{"name":"Beta","available_properties":"name"}}'
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText((Join-Path $GameDir 'schema.json'), $schema, $utf8)
    [IO.File]::WriteAllText((Join-Path $GameDir 'inventory.json'), $inventory, $utf8)
    $workshop = Join-Path $GameDir 'Workshop/42'
    $null = New-Item -ItemType Directory -Path $workshop -Force
    [IO.File]::WriteAllBytes((Join-Path $workshop 'content.bin'), [byte[]](1, 2, 3))
}

$demoX64Files = @(
    'SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
    'steam_api64.dll', 'raylib.dll', 'steam_appid.txt'
)
$demoX86Files = @(
    'SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
    'steam_api.dll', 'raylib.dll', 'steam_appid.txt'
)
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

$expectedChecks = @(
    'setup.module', 'setup.fixture', 'setup.steam',
    'native.exports', 'native.attach', 'native.vtable', 'native.initialize',
    'native.config-string', 'native.config-flag', 'native.convert-utf8',
    'native.data-directory', 'native.module-range', 'native.memory-write',
    'native.hook', 'native.hide-module-guard', 'native.resolve-export',
    'native.steam-id', 'native.persona', 'native.generic-interface',
    'detection.environment', 'detection.ini-map',
    'apps.app-id', 'apps.build-id', 'apps.language', 'apps.subscribed',
    'apps.real-app', 'apps.unowned', 'apps.dlc-count', 'apps.dlc-entry', 'apps.ticket',
    'appticket.ownership',
    'storage.quota', 'storage.roundtrip', 'storage.async', 'storage.stream', 'storage.safety',
    'stats.values', 'stats.achievement', 'stats.user', 'stats.store', 'stats.clear',
    'stats.schema', 'stats.leaderboard', 'stats.leaderboard-download',
    'stats.leaderboard-upload', 'stats.leaderboard-ugc',
    'inventory.definitions', 'inventory.prices', 'inventory.all-items',
    'inventory.serialize', 'inventory.update',
    'workshop.subscriptions', 'workshop.install', 'workshop.query',
    'workshop.details', 'workshop.details-query',
    'callbacks.api-results', 'callbacks.local-events'
)

$conditionallyRequiredExposureChecks = @(
    'exposure.client-path-env',
    'exposure.registry-redirect',
    'exposure.steam-app-id',
    'exposure.client-signature',
    'exposure.client-exports',
    'exposure.client-handle',
    'exposure.hooks'
)

$permanentlyOptionalExposureChecks = @(
    'exposure.interface-origin',
    'exposure.hidden-image',
    'exposure.overlay-thread',
    'exposure.local-artifacts',
    'exposure.loader'
)

function Assert-LoaderSuccess {
    param($Scenario, [string] $Output, [int] $ExitCode)
    if ($ExitCode -ne 0) {
        throw "Loader exited with code $ExitCode."
    }
    foreach ($needle in @('Injected:', "Verified: 'SteamShim.dll' is loaded in the target")) {
        if ($Output -notmatch [regex]::Escape($needle)) {
            throw "Loader output is missing '$needle'."
        }
    }
    if ($Scenario.BootstrapOff) {
        if ($Output -match "Bootstrap: 'SteamShim_Attach' executed") {
            throw 'The loader called SteamShim_Attach although --bootstrap off was requested.'
        }
    }

    # The x64 direct launch uses the module initializer ( announced through the
    # loader's readiness event ); x86 and --attach still call the export
    # explicitly. Both paths must report a completed bootstrap.
    $selfBootstrap =
        ($Scenario.Architecture -eq 'x64') -and
        ($Scenario.Loader -eq 'x64') -and
        (!$Scenario.Attach)
    if ($selfBootstrap) {
        if ($Output -notmatch "Bootstrap: 'SteamShim\.dll' module-initializer completed in the target") {
            throw 'Loader output does not report the module-initializer bootstrap.'
        }
        if ($Output -match "Bootstrap: 'SteamShim_Attach' executed") {
            throw 'The loader called SteamShim_Attach although the direct launch uses the self-bootstrap.'
        }
    } elseif ($Output -notmatch "Bootstrap: 'SteamShim_Attach' executed in the target \(return value 1\)") {
        throw 'Loader output does not report the SteamShim_Attach bootstrap.'
    }
    if ($Scenario.Architecture -eq 'x86' -and $Scenario.Loader -eq 'x64' -and
        $Output -notmatch 'delegating the entire launch to') {
        throw 'The x64 loader did not delegate the x86 launch to its sibling.'
    }
}

function Assert-LoaderReject {
    param($Scenario, [string] $Output, [int] $ExitCode)
    if ($ExitCode -ne 3) {
        throw "Expected loader exit code 3 for the protected demo, got $ExitCode."
    }
    if ($Output -notmatch 'Target exited \(exit code 3\)') {
        throw 'Loader output does not report the protected demo exit code 3.'
    }
}

function Assert-SuccessReport {
    param(
        [string] $Scenario,
        [string] $Architecture,
        [string] $GameDir,
        [string] $DataDir,
        $Report,
        [bool] $HideModule = $false
    )
    $errors = [Collections.Generic.List[string]]::new()
    if ($Report.status -cne 'ready') { $errors.Add("status=$($Report.status)") }
    if ($Report.playable -ne $true) { $errors.Add('playable is not true') }
    if ($Report.exitCode -ne 0) { $errors.Add("exitCode=$($Report.exitCode)") }
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    if ($Report.integrity.passed -ne $true) { $errors.Add('integrity.passed is not true') }
    if ($Report.integrity.failure -ne $null) { $errors.Add("integrity.failure=$($Report.integrity.failure)") }
    if ($Report.integrity.dllInjection -cne 'clear') { $errors.Add("dllInjection=$($Report.integrity.dllInjection)") }
    if ($Report.integrity.protectionFinding -ne $null) { $errors.Add("protectionFinding=$($Report.integrity.protectionFinding)") }
    if ($null -eq $Report.shim) {
        $errors.Add('shim report is null')
    } else {
        if ($Report.shim.passed -ne $true) { $errors.Add('shim.passed is not true') }
        if ($Report.shim.failedCount -ne 0) { $errors.Add("shim.failedCount=$($Report.shim.failedCount)") }
        $checks = @($Report.shim.checks)
        if ($Report.shim.passedCount -ne $checks.Count) {
            $errors.Add("shim.passedCount=$($Report.shim.passedCount) of $($checks.Count)")
        }
        $requiredChecks = if ($HideModule) {
            @($expectedChecks + $conditionallyRequiredExposureChecks)
        } else {
            $expectedChecks
        }
        $optionalExposureChecks = if ($HideModule) {
            $permanentlyOptionalExposureChecks
        } else {
            @($conditionallyRequiredExposureChecks + $permanentlyOptionalExposureChecks)
        }
        foreach ($name in $requiredChecks) {
            $check = @($checks | Where-Object { $_.name -ceq $name })
            if ($check.Count -ne 1) {
                $errors.Add("check $name count=$($check.Count), expected 1")
            } elseif (@($check | Where-Object { $_.status -cne 'passed' }).Count -gt 0) {
                $errors.Add("check $name=$($check[0].status): $($check[0].detail)")
            }
        }
        $optional = @($Report.shim.optionalChecks)
        if ($optional.Count -ne $optionalExposureChecks.Count) {
            $errors.Add("optionalChecks count=$($optional.Count), expected $($optionalExposureChecks.Count)")
        }
        foreach ($name in $optionalExposureChecks) {
            $optionalCount = @($optional | Where-Object { $_.name -ceq $name }).Count
            if ($optionalCount -ne 1) {
                $errors.Add("optional exposure check $name count=$optionalCount, expected 1")
            }
        }
        if ($HideModule) {
            foreach ($name in $conditionallyRequiredExposureChecks) {
                if (@($optional | Where-Object { $_.name -ceq $name }).Count -ne 0) {
                    $errors.Add("conditionally required exposure check $name must not be optional")
                }
            }
        }
        foreach ($check in $optional) {
            if ($check.category -cne 'exposure') {
                $errors.Add("optional check $($check.name) has category $($check.category)")
            }
            if ($requiredChecks -contains $check.name) {
                $errors.Add("optional check $($check.name) is also registered as required")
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
    $statsFile = Join-Path $DataDir 'Stats/Stats.ini'
    $inventoryFile = Join-Path $DataDir 'inventory.json'
    if (!(Test-Path -LiteralPath $statsFile -PathType Leaf)) {
        $errors.Add("missing $statsFile")
    } else {
        $statsText = Get-Content -LiteralPath $statsFile -Raw
        if ($statsText -notmatch 'ShimTestInt' -or $statsText -notmatch 'ShimTestFloat') {
            $errors.Add('Stats.ini does not contain the test stats')
        }
    }
    if (!(Test-Path -LiteralPath $inventoryFile -PathType Leaf)) {
        $errors.Add("missing $inventoryFile")
    } else {
        $inventoryText = Get-Content -LiteralPath $inventoryFile -Raw
        if ($inventoryText -notmatch 'shimtest' -or $inventoryText -notmatch 'tested') {
            $errors.Add('inventory.json does not contain the test property')
        }
    }
    $saves = Join-Path $DataDir 'Saves'
    if (Test-Path -LiteralPath $saves -PathType Container) {
        $leftover = @(Get-ChildItem -LiteralPath $saves -Recurse -File -ErrorAction SilentlyContinue)
        if ($leftover.Count -gt 0) {
            $errors.Add("storage files were left behind: $($leftover.Name -join ', ')")
        }
    }
    if ($errors.Count -gt 0) {
        throw ("Report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

function Assert-RejectReport {
    param([string] $Scenario, [string] $Architecture, $Report)
    $errors = [Collections.Generic.List[string]]::new()
    if ($Report.status -cne 'integrityFailed') { $errors.Add("status=$($Report.status)") }
    if ($Report.exitCode -ne 3) { $errors.Add("exitCode=$($Report.exitCode)") }
    if ($Report.playable -ne $false) { $errors.Add('playable is not false') }
    if ($Report.architecture -cne $Architecture) { $errors.Add("architecture=$($Report.architecture)") }
    if ($Report.integrity.passed -ne $false) { $errors.Add('integrity.passed is not false') }
    if ($Report.integrity.failure -cne 'dllInjection') { $errors.Add("integrity.failure=$($Report.integrity.failure)") }
    if ($Report.integrity.dllInjection -cne 'detected') { $errors.Add("dllInjection=$($Report.integrity.dllInjection)") }
    if ([string]$Report.integrity.protectionFinding -notmatch 'unexpectedAppModule:SteamShim\.dll') {
        $errors.Add("protectionFinding=$($Report.integrity.protectionFinding)")
    }
    if ($null -ne $Report.shim) { $errors.Add('shim report should be null') }
    if ($null -ne $Report.steam) { $errors.Add('steam report should be null') }
    if ($errors.Count -gt 0) {
        throw ("Rejection report validation failed for '$Scenario':`n - " + ($errors -join "`n - "))
    }
}

$work = [IO.Directory]::CreateTempSubdirectory('SteamShim-ShimTests-').FullName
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
    if (!$SkipX86) {
        $null = New-Item -ItemType Directory -Path $gameX86 -Force
        foreach ($name in $demoX86Files) {
            Copy-Item -LiteralPath (Join-Path $DemoX86 $name) -Destination $gameX86 -Force
        }
        foreach ($file in @($shimX86, $overlayX86, $license)) {
            Copy-Item -LiteralPath $file -Destination $gameX86 -Force
        }
    }
    Write-Fixture $gameX64
    if (!$SkipX86) { Write-Fixture $gameX86 }

    # APC and hijack complete the bootstrap asynchronously after the target
    # starts. Give the demo time to sleep before it initializes Steam; otherwise
    # a protected demo can fail fast while the loader is still attaching.
    $scenarios = @(
        [pscustomobject]@{ Name = 'x64-loadlib'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0 }
        [pscustomobject]@{ Name = 'x64-loadlib-map'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; UseMap = $true }
        [pscustomobject]@{ Name = 'x64-loadlib-map-hidden'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; UseMap = $true; HideModule = $true }
        [pscustomobject]@{ Name = 'x64-nt'; Architecture = 'x64'; Loader = 'x64'; Method = 'nt'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0 }
        [pscustomobject]@{ Name = 'x64-apc'; Architecture = 'x64'; Loader = 'x64'; Method = 'apc'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 4000 }
        [pscustomobject]@{ Name = 'x64-apc-map-hidden'; Architecture = 'x64'; Loader = 'x64'; Method = 'apc'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 4000; UseMap = $true; HideModule = $true }
        [pscustomobject]@{ Name = 'x64-hijack'; Architecture = 'x64'; Loader = 'x64'; Method = 'hijack'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 4000 }
        [pscustomobject]@{ Name = 'x64-no-wait'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $true; BootstrapOff = $false; Attach = $false; StartDelay = 3000 }
        [pscustomobject]@{ Name = 'x64-bootstrap-off'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $true; Attach = $false; StartDelay = 3500 }
        [pscustomobject]@{ Name = 'x64-attach'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $true; StartDelay = 2000 }
        # AppTicket disabled: the original interface must be passed through and
        # the shim must not substitute FakeAppId for the caller's probe app id.
        [pscustomobject]@{ Name = 'x64-appticket-off'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; DisabledInterfaces = @('AppTicket') }
        [pscustomobject]@{ Name = 'x64-reject-normal'; Architecture = 'x64'; Loader = 'x64'; Method = 'loadlib'; Mode = 'reject'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0 }
        [pscustomobject]@{ Name = 'x86-delegate'; Architecture = 'x86'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0 }
        [pscustomobject]@{ Name = 'x86-delegate-map'; Architecture = 'x86'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; UseMap = $true }
        [pscustomobject]@{ Name = 'x86-delegate-map-hidden'; Architecture = 'x86'; Loader = 'x64'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; UseMap = $true; HideModule = $true }
        [pscustomobject]@{ Name = 'x86-direct-loadlib'; Architecture = 'x86'; Loader = 'x86'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0 }
        [pscustomobject]@{ Name = 'x86-appticket-off'; Architecture = 'x86'; Loader = 'x86'; Method = 'loadlib'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 0; DisabledInterfaces = @('AppTicket') }
        [pscustomobject]@{ Name = 'x86-direct-hijack'; Architecture = 'x86'; Loader = 'x86'; Method = 'hijack'; Mode = 'shim'; NoWait = $false; BootstrapOff = $false; Attach = $false; StartDelay = 4000 }
    )
    if ($SkipX86) {
        $scenarios = @($scenarios | Where-Object { $_.Architecture -eq 'x64' })
    }

    foreach ($scenario in $scenarios) {
        $scenarioRoot = Join-Path $work "scenarios/$($scenario.Name)"
        $dataDir = Join-Path $scenarioRoot 'data'
        $null = New-Item -ItemType Directory -Path $dataDir -Force
        $context = [pscustomobject]@{
            Root = $scenarioRoot
            DataDir = $dataDir
            Report = Join-Path $scenarioRoot 'report.json'
            Trace = Join-Path $scenarioRoot 'test.log'
        }
        $gameDir = if ($scenario.Architecture -eq 'x64') { $gameX64 } else { $gameX86 }
        $loader = if ($scenario.Loader -eq 'x64') { $loaderX64 } else { $loaderX86 }
        $demo = Join-Path $gameDir 'SteamShim.Demo.exe'
        $shim = Join-Path $gameDir 'SteamShim.dll'
        $ini = Join-Path $gameDir 'SteamShim.ini'
        $disabledInterfaces =
            if ($scenario.PSObject.Properties['DisabledInterfaces']) { @($scenario.DisabledInterfaces) }
            else { @() }
        $null = Remove-Item -LiteralPath $context.Report -Force -ErrorAction SilentlyContinue
        $null = Remove-Item -LiteralPath $context.Trace -Force -ErrorAction SilentlyContinue
        Stop-ShimTestGames $work

        $demoArgs = [Collections.Generic.List[string]]::new()
        # Functional harness: --compat opts out of the default strict/all-required
        # exposure profile and keeps the legacy 7/5 split under HideModule=true.
        $demoArgs.Add('--probe')
        $demoArgs.Add('--compat')
        if ($scenario.Mode -eq 'shim') { $demoArgs.Add('--shim-test') }
        if ($scenario.Attach) { $demoArgs.Add('--wait-shim'); $demoArgs.Add('15000') }
        if ($scenario.StartDelay -gt 0) {
            $demoArgs.Add('--start-delay')
            $demoArgs.Add([string]$scenario.StartDelay)
        }
        $demoArgs.Add('--report')
        $demoArgs.Add($context.Report)

        $useMap = $false
        if ($scenario.PSObject.Properties['UseMap']) { $useMap = [bool]$scenario.UseMap }
        $hideModule = $false
        if ($scenario.PSObject.Properties['HideModule']) { $hideModule = [bool]$scenario.HideModule }
        $map = $null
        if ($useMap) {
            if ($scenario.Attach -or $scenario.NoWait -or $scenario.BootstrapOff) {
                throw "Scenario '$($scenario.Name)' uses the managed map path with unsupported options."
            }
            $null = Remove-Item -LiteralPath $ini -Force -ErrorAction SilentlyContinue
            $gameArguments = Quote-GameArguments $demoArgs.ToArray()
            $mapText =
                (Get-ShimConfigText $gameDir $dataDir $disabledInterfaces $hideModule).TrimEnd() +
                "`nVerify=true`nMethod=$($scenario.Method)`nArgs=$gameArguments`n"
            $map = New-IniMap $mapText
        } else {
            Write-ShimConfig $gameDir $dataDir $disabledInterfaces $hideModule
        }

        $loaderCapture = $null
        $demoProcess = $null
        $demoOutTask = $null
        $demoErrTask = $null
        $report = $null
        try {
            if ($scenario.Attach) {
                $demoPsi = [Diagnostics.ProcessStartInfo]::new($demo)
                foreach ($argument in $demoArgs) { $demoPsi.ArgumentList.Add($argument) }
                $demoPsi.UseShellExecute = $false
                $demoPsi.RedirectStandardOutput = $true
                $demoPsi.RedirectStandardError = $true
                $demoPsi.WorkingDirectory = $gameDir
                if (!$hideModule) {
                    $demoPsi.Environment['STEAMSHIM_QUIET'] = '1'
                    $demoPsi.Environment['SHIM_TEST_LOG'] = $context.Trace
                }
                $demoProcess = [Diagnostics.Process]::Start($demoPsi)
                $demoOutTask = $demoProcess.StandardOutput.ReadToEndAsync()
                $demoErrTask = $demoProcess.StandardError.ReadToEndAsync()
                Start-Sleep -Milliseconds 400
                $loaderArguments = @(
                    '--attach', [string]$demoProcess.Id,
                    '--dll', $shim,
                    '--ini', $ini,
                    '--verify', '--verbose'
                )
                $loaderCapture = Start-CapturedProcess $loader $loaderArguments $gameDir $context.Trace 30000 -CleanExposureEnvironment:$hideModule
                if ($loaderCapture.TimedOut) { throw 'Loader timed out during --attach.' }
                $loaderOut = Get-TaskText $loaderCapture.StandardOutputTask
                $loaderErr = Get-TaskText $loaderCapture.StandardErrorTask
                if ($loaderCapture.ExitCode -ne 0) {
                    throw "Loader attach exited with code $($loaderCapture.ExitCode)."
                }
                Assert-LoaderSuccess $scenario $loaderOut $loaderCapture.ExitCode
                if (!$demoProcess.WaitForExit(30000)) { throw 'The demo did not exit after the attach.' }
                $null = Get-TaskText $demoOutTask 5000
                $null = Get-TaskText $demoErrTask 5000
                if ($demoProcess.ExitCode -ne 0) {
                    throw "The attached demo exited with code $($demoProcess.ExitCode)."
                }
                $report = Wait-ForReport $context.Report 5000
                if ($null -eq $report) { throw 'The attached demo did not write a report.' }
            } else {
                $loaderArguments = [Collections.Generic.List[string]]::new()
                if ($useMap) {
                    $loaderArguments.Add('--exe'); $loaderArguments.Add($demo)
                    $loaderArguments.Add('--dll'); $loaderArguments.Add($shim)
                    $loaderArguments.Add('--ini-map'); $loaderArguments.Add($map.Name)
                } else {
                    $loaderArguments.Add($demo)
                    $loaderArguments.Add('--dll'); $loaderArguments.Add($shim)
                    $loaderArguments.Add('--ini'); $loaderArguments.Add($ini)
                    $loaderArguments.Add('--method'); $loaderArguments.Add($scenario.Method)
                    $loaderArguments.Add('--verify'); $loaderArguments.Add('--verbose')
                    if ($scenario.BootstrapOff) { $loaderArguments.Add('--bootstrap'); $loaderArguments.Add('off') }
                    if ($scenario.NoWait) { $loaderArguments.Add('--no-wait') }
                    $loaderArguments.Add('--args')
                    foreach ($argument in $demoArgs) { $loaderArguments.Add($argument) }
                }
                $loaderCapture = Start-CapturedProcess $loader $loaderArguments.ToArray() $gameDir $context.Trace 60000 -CleanExposureEnvironment:$hideModule
                if ($loaderCapture.TimedOut) { throw 'Loader timed out.' }
                if ($scenario.NoWait) {
                    if ($loaderCapture.ExitCode -ne 0) { throw "Loader exited with code $($loaderCapture.ExitCode)." }
                    if (Test-Path -LiteralPath $context.Report -PathType Leaf) {
                        throw 'The loader waited for the demo although --no-wait was requested.'
                    }
                    $report = Wait-ForReport $context.Report 60000
                    if ($null -eq $report) { throw 'The no-wait demo did not write a report.' }
                    if (!(Wait-ForGameExit $work 15000)) { throw 'The no-wait demo did not exit.' }
                    $loaderOut = Get-TaskText $loaderCapture.StandardOutputTask
                    $loaderErr = Get-TaskText $loaderCapture.StandardErrorTask
                } else {
                    $loaderOut = Get-TaskText $loaderCapture.StandardOutputTask
                    $loaderErr = Get-TaskText $loaderCapture.StandardErrorTask
                    $expectedExit = if ($scenario.Mode -eq 'reject') { 3 } else { 0 }
                    if ($loaderCapture.ExitCode -ne $expectedExit) {
                        throw "Loader exited with code $($loaderCapture.ExitCode); expected $expectedExit."
                    }
                    # HideModule direct launches let the loader detach after
                    # injection; allow the target to finish its test run.
                    $report = Wait-ForReport $context.Report 30000
                    if ($null -eq $report) { throw 'The demo did not write a report.' }
                }
                if ($scenario.Mode -eq 'reject') {
                    Assert-LoaderReject $scenario $loaderOut $loaderCapture.ExitCode
                } else {
                    Assert-LoaderSuccess $scenario $loaderOut $loaderCapture.ExitCode
                }
            }

            if ($null -eq $report) { throw 'No demo report is available.' }
            if ($scenario.Mode -eq 'reject') {
                Assert-RejectReport $scenario.Name $scenario.Architecture $report
            } else {
                Assert-SuccessReport $scenario.Name $scenario.Architecture $gameDir $context.DataDir $report -HideModule $hideModule
            }
            if ($useMap) {
                $detectionCheck = @($report.shim.checks | Where-Object { $_.name -ceq 'detection.ini-map' })
                $expectedDetectionDetail =
                    if ($hideModule) { 'configuration mapping is hidden' } else { 'STEAMSHIM_INI_MAP' }
                if (
                    $detectionCheck.Count -ne 1 -or
                    $detectionCheck[0].status -cne 'passed' -or
                    [string]$detectionCheck[0].detail -notmatch $expectedDetectionDetail
                ) {
                    throw "The map detection audit did not report the expected result ('$expectedDetectionDetail')."
                }
                if (Test-Path -LiteralPath $ini -PathType Leaf) {
                    throw 'The map-based scenario wrote SteamShim.ini.'
                }
                Write-Output "  detection.ini-map: $($detectionCheck[0].detail)"
            }
            $checkCount = if ($null -ne $report.shim) { @($report.shim.checks).Count } else { 0 }
            if ($null -ne $report.shim) {
                $optional = @($report.shim.optionalChecks)
                if ($optional.Count -gt 0) {
                    $optionalSummary = (
                        $optional | ForEach-Object {
                            $shortName = $_.name -replace '^exposure\.', ''
                            $detail = if ($_.status -eq 'passed') { '' } else { " [$($_.detail)]" }
                            "$shortName=$($_.status)$detail"
                        }
                    ) -join ', '
                    Write-Output "  exposure: $optionalSummary"
                }
            }
            Write-Output "PASS: $($scenario.Name) (architecture=$($scenario.Architecture), loader exit=$($loaderCapture.ExitCode), shim checks=$checkCount)"
        } catch {
            Stop-ShimTestGames $work
            $failure = $_.Exception.Message
            $loaderOut = ''
            $loaderErr = ''
            if ($null -ne $loaderCapture) {
                $loaderOut = Get-TaskText $loaderCapture.StandardOutputTask 5000
                $loaderErr = Get-TaskText $loaderCapture.StandardErrorTask 5000
            }
            $traceTail = ''
            if (Test-Path -LiteralPath $context.Trace -PathType Leaf) {
                $traceTail = (Get-Content -LiteralPath $context.Trace -Tail 30) -join "`n"
            }
            $message = "Scenario '$($scenario.Name)' failed: $failure"
            if ($loaderOut) { $message += "`n--- loader stdout ---`n$loaderOut" }
            if ($loaderErr) { $message += "`n--- loader stderr ---`n$loaderErr" }
            if ($traceTail) { $message += "`n--- shim test trace (tail) ---`n$traceTail" }
            throw $message
        } finally {
            Close-IniMap $map
        }
    }
    Write-Output "PASS: $($scenarios.Count) SteamShim Core/Native/Loader scenarios"
} catch {
    $failed = $true
    Write-Output "Work directory kept: $work"
    throw
} finally {
    Stop-ShimTestGames $work
    if (!$failed -and !$KeepWork) {
        $temp = Get-Item -LiteralPath $work -Force
        if ($temp.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
            $temp.Name -like 'SteamShim-ShimTests-*' -and
            !($temp.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $work -Recurse -Force
        }
    } elseif ($KeepWork) {
        Write-Output "Work directory kept: $work"
    }
}
