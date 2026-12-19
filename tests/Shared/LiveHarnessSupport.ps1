#requires -Version 7.0

# Helpers shared by the live shim and stealth harnesses: process lifecycle,
# report polling, fixture files and the expected base-check contract.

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

$demoX64Files = @(
    'SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
    'steam_api64.dll', 'raylib.dll', 'steam_appid.txt'
)
$demoX86Files = @(
    'SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
    'steam_api.dll', 'raylib.dll', 'steam_appid.txt'
)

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

function Get-TaskText($Task, [int] $TimeoutMs = 10000) {
    try {
        if ($Task.Wait($TimeoutMs)) { return $Task.Result }
    } catch {
        return '<output unavailable>'
    }
    return '<output unavailable>'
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

function Stop-DemoProcesses([string] $Root) {
    $prefix = $Root.TrimEnd('\') + '\'
    foreach ($process in @(Get-Process -Name 'SteamShim.Demo' -ErrorAction SilentlyContinue)) {
        try {
            if ($process.Path -and $process.Path.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
                $process.Kill()
            }
        } catch {
            # The process may have exited between enumeration and Kill.
        }
    }
}

function Wait-ForDemoExit([string] $Root, [int] $TimeoutMs) {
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

function Start-CapturedProcess {
    param(
        [string] $FilePath,
        [string[]] $Arguments,
        [string] $WorkingDirectory,
        [string] $TracePath,
        [int] $TimeoutMs = 30000,
        [string] $DebugPath = '',
        [switch] $SkipTestEnvironment
    )
    $psi = [Diagnostics.ProcessStartInfo]::new($FilePath)
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $WorkingDirectory
    # Functional harness: exercise shim/demo behavior, not the exposure audit.
    $psi.Environment['STEAMSHIM_TEST_NO_EXPOSURE_AUDIT'] = '1'
    if (!$SkipTestEnvironment) {
        $psi.Environment['STEAMSHIM_QUIET'] = '1'
        $psi.Environment['SHIM_TEST_LOG'] = $TracePath
    }
    if ($DebugPath) { $psi.Environment['SHIM_DEBUG_LOG'] = $DebugPath }
    # The test controls the loader's own bootstrap path; never inherit a stale
    # diagnostic switch from the caller's shell.
    foreach ($name in @('STEAMSHIM_DISABLE_SELF_BOOTSTRAP', 'STEAMSHIM_READY_EVENT', 'STEAMSHIM_EARLY_CLOAK')) {
        $psi.Environment.Remove($name) | Out-Null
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
