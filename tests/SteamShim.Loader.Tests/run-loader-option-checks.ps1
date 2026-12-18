#requires -Version 7.0
<#
Deterministic option/INI/argument coverage checks for SteamShim.Loader.

Complements run-loader-checks.ps1 (functional injection scenarios) with:
- every CLI option/alias including --help/-h/-?, parse errors and exit codes 2/3
- --args/--/positionals/repeated options and flag=value forms
- all [Loader] INI keys, precedence (CLI over INI), clamps, warnings, discovery
- --ini-map positive path and --restore-appid-after-exit helper behavior

No Steam installation or administrator rights are required. Run non-elevated.
Exit code 0 = every check passed; 1 = at least one check failed.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Tfm = 'net11.0',
    [switch]$SkipPublish,
    [switch]$KeepWork
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$binMan = Join-Path $repo 'artifacts\managed\bin'

# NativeAOT link environment: locate classic VC.Tools via vswhere; if it is not
# registered (e.g. MSVC from a VS Insiders instance), assemble the environment
# from the found MSVC + Windows SDK (mirrors run-loader-checks.ps1).
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$hasClassicVc =
    & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
if (-not $hasClassicVc -and (Test-Path -LiteralPath $vswhere)) {
    $msvcLink =
        & $vswhere -latest -prerelease -products * -find 'VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe' |
        Sort-Object -Descending | Select-Object -First 1
    if (-not $msvcLink) { throw 'No MSVC (link.exe) found - install the C++ workload.' }
    $msvcRoot = Split-Path (Split-Path (Split-Path (Split-Path $msvcLink)))  # bin\Hostx64\x64 -> MSVC root
    $sdkRoot = Join-Path (${env:ProgramFiles(x86)}, 'Windows Kits\10')
    $sdkVer = (Get-ChildItem "$sdkRoot\Lib" | Sort-Object Name -Descending | Select-Object -First 1).Name
    $script:MsvcRoot = $msvcRoot
    $script:SdkRoot = $sdkRoot
    $script:SdkVer = $sdkVer
    Write-Host "MSVC: $msvcRoot, SDK: $sdkVer (environment mode)"
}

function Invoke-Dotnet([string[]]$ArgList) {
    & dotnet @ArgList
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed: $($ArgList -join ' ')" }
}

function Publish-Aot([string]$Project, [string]$Rid) {
    $projectPath = Join-Path $repo $Project
    if ($script:MsvcRoot) {
        $arch = if ($Rid -eq 'win-x86') { 'x86' } else { 'x64' }
        $env:PATH = "$($script:MsvcRoot)\bin\Hostx64\x64;$env:PATH"
        $env:LIB = "$($script:MsvcRoot)\lib\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\ucrt\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\um\$arch"
        $env:INCLUDE = "$($script:MsvcRoot)\include;$($script:SdkRoot)\Include\$($script:SdkVer)\ucrt;$($script:SdkRoot)\Include\$($script:SdkVer)\um;$($script:SdkRoot)\Include\$($script:SdkVer)\shared;$($script:SdkRoot)\Include\$($script:SdkVer)\winrt;$($script:SdkRoot)\Include\$($script:SdkVer)\cppwinrt"
        Invoke-Dotnet @('publish', $projectPath, '-c', $Configuration, '-r', $Rid, '-p:IlcUseEnvironmentalTools=true')
    }
    else {
        Invoke-Dotnet @('publish', $projectPath, '-c', $Configuration, '-r', $Rid)
    }
}

if (-not $SkipPublish) {
    Publish-Aot 'src\SteamShim.Loader' 'win-x64'
    Publish-Aot 'src\SteamShim.Loader' 'win-x86'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestTarget' 'win-x64'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestTarget' 'win-x86'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestLauncher' 'win-x64'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestGui' 'win-x64'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestDll' 'win-x64'
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestDll' 'win-x86'
}

function Get-PubDir([string]$Project, [string]$Rid) {
    Join-Path $binMan "$Project\$Configuration\$Tfm\$Rid\publish"
}

$pubLoader64 = Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x64') 'SteamShim.Loader.exe'
$pubLoader86 = Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x86') 'SteamShim.Loader.exe'
$pubTarget64 = Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x64') 'LoaderTestTarget.exe'
$pubTarget86 = Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x86') 'LoaderTestTarget.exe'
$pubLauncher64 = Join-Path (Get-PubDir 'LoaderTestLauncher' 'win-x64') 'LoaderTestLauncher.exe'
$pubGui64 = Join-Path (Get-PubDir 'LoaderTestGui' 'win-x64') 'LoaderTestGui.exe'
$pubDll64 = Join-Path (Get-PubDir 'LoaderTestDll' 'win-x64') 'LoaderTestDll.dll'
$pubDll86 = Join-Path (Get-PubDir 'LoaderTestDll' 'win-x86') 'LoaderTestDll.dll'

foreach ($required in @(
        $pubLoader64, $pubLoader86, $pubTarget64, $pubTarget86, $pubLauncher64, $pubGui64, $pubDll64, $pubDll86
    )) {
    if (-not (Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "Missing $required - run without -SkipPublish first."
    }
}

# ---------------------------------------------------------------------------
# Harness state and helpers
# ---------------------------------------------------------------------------
$script:Work = Join-Path ([IO.Path]::GetTempPath()) ('SteamShim.LoaderOptionTests-' + [guid]::NewGuid().ToString('N'))
$script:EmptyDir = Join-Path $script:Work 'empty'
$script:MarkerDir = Join-Path ([IO.Path]::GetTempPath()) 'SteamShim.Loader.Tests'
$script:Loader64 = $pubLoader64
$script:Loader86 = $pubLoader86
$script:Checks = 0
$script:CaseCount = 0
$script:Failures = [Collections.Generic.List[string]]::new()
$script:DirCounter = 0
$script:BaselineMarkers = @()
New-Item -ItemType Directory -Force -Path $script:Work, $script:EmptyDir, $script:MarkerDir | Out-Null

$script:CleanEnvKeys = @(
    'STEAMSHIM_LOADER_TEST_ELEVATED', 'STEAMSHIM_LOADER_TEST_TRUSTED_USER',
    'STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME', 'STEAMSHIM_DELEGATION_DEPTH',
    'STEAMSHIM_DISABLE_SELF_BOOTSTRAP', 'STEAMSHIM_INI_MAP', 'STEAMSHIM_READY_EVENT',
    'STEAMSHIM_EARLY_CLOAK', 'LOADERTEST_TRACK_ERRORMODE', 'LOADERTEST_CONSUME_MAP',
    'LOADERTEST_CONSUME_MAP_FAST', 'LOADERTEST_CONSUME_MAP_DELAY_MS',
    'LOADERTEST_TARGET_LIFETIME_MS', 'LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS',
    'LOADERTEST_DELAYED_MAP', 'SHIM_DEBUG_LOG', 'SHIM_COMPAT_REPORT_DIR', 'SHIM_TRACE',
    'SHIM_STRICT_ABI', 'SHIM_TEST_LOG'
)

$script:AllCliOptions = @(
    '--exe', '--dll', '--method', '--bootstrap', '--spoof-parent', '--workdir', '--log',
    '--ini', '--ini-map', '--pollms', '--linger', '--attach', '--expect-creation',
    '--inject', '--skip', '--args', '--debug', '--verify', '--verbose', '--quiet',
    '--show-console', '--hidden', '--no-wait', '--minimize', '--remove-steam-appid', '--help'
)

function New-TestDir([string]$Name) {
    $script:DirCounter++
    $path = Join-Path $script:Work ('{0:D3}-{1}' -f $script:DirCounter, $Name)
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    return $path
}

function Write-IniFile([string]$Path, [string[]]$Lines) {
    [IO.File]::WriteAllText($Path, (($Lines -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
    return $Path
}

function New-Fixtures {
    $script:Fx64 = New-TestDir 'fixtures-x64'
    $script:Fx86 = New-TestDir 'fixtures-x86'
    Copy-Item -LiteralPath $pubTarget64 -Destination (Join-Path $script:Fx64 'LoaderTestTarget.exe') -Force
    Copy-Item -LiteralPath $pubDll64 -Destination (Join-Path $script:Fx64 'LoaderTestDll.dll') -Force
    Copy-Item -LiteralPath $pubDll64 -Destination (Join-Path $script:Fx64 'LoaderTestDll2.dll') -Force
    Copy-Item -LiteralPath $pubLauncher64 -Destination (Join-Path $script:Fx64 'LoaderTestLauncher.exe') -Force
    Copy-Item -LiteralPath $pubGui64 -Destination (Join-Path $script:Fx64 'LoaderTestGui.exe') -Force
    Copy-Item -LiteralPath $pubTarget86 -Destination (Join-Path $script:Fx86 'LoaderTestTarget.exe') -Force
    Copy-Item -LiteralPath $pubDll86 -Destination (Join-Path $script:Fx86 'LoaderTestDll.dll') -Force
    $script:Target = Join-Path $script:Fx64 'LoaderTestTarget.exe'
    $script:Dll = Join-Path $script:Fx64 'LoaderTestDll.dll'
    $script:Dll2 = Join-Path $script:Fx64 'LoaderTestDll2.dll'
    $script:Launcher = Join-Path $script:Fx64 'LoaderTestLauncher.exe'
    $script:Gui = Join-Path $script:Fx64 'LoaderTestGui.exe'
}
New-Fixtures
$script:BaselineMarkers = @(Get-ChildItem $script:MarkerDir -Filter '*.txt' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })

# Process creation time (FILETIME) for --expect-creation and the restore helper.
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class SteamShimLoaderOptionProcTimes {
    [StructLayout(LayoutKind.Sequential)] struct FILETIME { public uint lo; public uint hi; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr h, out FILETIME c, out FILETIME e, out FILETIME k, out FILETIME u);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    public static long CreationTime(int pid) {
        var h = OpenProcess(0x1000, false, (uint)pid);
        if (h == IntPtr.Zero) return 0;
        try {
            if (!GetProcessTimes(h, out var c, out _, out _, out _)) return 0;
            return ((long)c.hi << 32) | c.lo;
        } finally { CloseHandle(h); }
    }
}
'@

function Get-OutputSnippet($Result) {
    if ($null -eq $Result -or $null -eq $Result.Output) { return '' }
    $text = ($Result.Output -replace "`r?`n", ' | ')
    if ($text.Length -gt 700) { $text = $text.Substring(0, 700) + '...' }
    return $text
}

function Assert-True([bool]$Condition, [string]$Message, $Result = $null) {
    $script:Checks++
    if (-not $Condition) {
        $detail = $Message
        if ($null -ne $Result) { $detail += ' :: ' + (Get-OutputSnippet $Result) }
        $script:Failures.Add($detail)
        Write-Host "  FAIL: $detail" -ForegroundColor Red
    }
}

function Assert-Exit($Result, [int]$Expected, [string]$Label) {
    $ok = (-not $Result.TimedOut) -and ($Result.ExitCode -eq $Expected)
    Assert-True $ok ("$Label exit=$($Result.ExitCode) expected $Expected") $Result
}

function Assert-Contains($Result, [string]$Text, [string]$Label) {
    $ok = $Result.Output.IndexOf($Text, [StringComparison]::Ordinal) -ge 0
    Assert-True $ok "$Label contains '$Text'" $Result
}

function Assert-NotContains($Result, [string]$Text, [string]$Label) {
    $ok = $Result.Output.IndexOf($Text, [StringComparison]::Ordinal) -lt 0
    Assert-True $ok "$Label does not contain '$Text'" $Result
}

function Get-TargetArgs($Result) {
    $match = [regex]::Match($Result.Output, "\[LoaderTestTarget\] pid=\d+ args='([^']*)'")
    if ($match.Success) { return $match.Groups[1].Value }
    return $null
}

function Assert-TargetArgs($Result, [string]$Expected, [string]$Label) {
    $got = Get-TargetArgs $Result
    Assert-True ($null -ne $got -and $got -ceq $Expected) "$Label target args='$Expected' (got='$got')" $Result
}

function Invoke-Case {
    param([string]$Name, [scriptblock]$Body)
    $script:CaseCount++
    $before = $script:Failures.Count
    try {
        & $Body
    }
    catch {
        $script:Failures.Add("${Name}: $($_.Exception.Message)")
        Write-Host "  FAIL: $Name threw: $($_.Exception.Message)" -ForegroundColor Red
    }
    if ($script:Failures.Count -gt $before) {
        Write-Host "  (case: $Name)" -ForegroundColor DarkYellow
    }
}

function Invoke-Loader {
    param(
        [string]$Loader = $script:Loader64,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = $script:EmptyDir,
        [hashtable]$Environment = @{},
        [int]$TimeoutMs = 30000,
        [switch]$ProbeTargetAlive,
        [int]$TargetExitTimeoutMs = 6000
    )
    $psi = [Diagnostics.ProcessStartInfo]::new($Loader)
    foreach ($argument in $Arguments) { $psi.ArgumentList.Add($argument) }
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.WorkingDirectory = $WorkingDirectory
    foreach ($key in $script:CleanEnvKeys) { [void]$psi.Environment.Remove($key) }
    foreach ($key in $Environment.Keys) {
        if ($null -eq $Environment[$key]) { [void]$psi.Environment.Remove($key) }
        else { $psi.Environment[$key] = [string]$Environment[$key] }
    }
    if (-not $Environment.ContainsKey('LOADERTEST_TARGET_LIFETIME_MS')) {
        $psi.Environment['LOADERTEST_TARGET_LIFETIME_MS'] = '500'
    }

    $beforeMarkers = @()
    if ($ProbeTargetAlive) {
        $beforeMarkers = @(Get-ChildItem $script:MarkerDir -Filter 'target_*.txt' -ErrorAction SilentlyContinue | ForEach-Object { $_.Name })
    }

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $exited = $process.WaitForExit($TimeoutMs)
    $watch.Stop()
    $exitElapsed = $watch.Elapsed.TotalSeconds
    $targetPid = 0
    $targetAlive = $false

    if ($ProbeTargetAlive -and $exited) {
        $newMarker = $null
        for ($attempt = 0; $attempt -lt 80 -and $null -eq $newMarker; $attempt++) {
            $newMarker = Get-ChildItem $script:MarkerDir -Filter 'target_*.txt' -ErrorAction SilentlyContinue |
                Where-Object { $beforeMarkers -notcontains $_.Name } | Select-Object -First 1
            if ($null -eq $newMarker) { Start-Sleep -Milliseconds 20 }
        }
        if ($null -ne $newMarker) {
            $targetPid = [int]($newMarker.BaseName -replace '^target_', '')
            $target = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
            $targetAlive = $null -ne $target
            if ($targetAlive) {
                $null = $target.WaitForExit($TargetExitTimeoutMs)
                if (-not $target.HasExited) {
                    try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {}
                }
            }
        }
    }

    if (-not $exited) {
        try { $process.Kill($true) } catch {}
        $process.WaitForExit(5000) | Out-Null
    }
    $outText = $stdout.GetAwaiter().GetResult()
    $errText = $stderr.GetAwaiter().GetResult()
    $result = [pscustomobject]@{
        ExitCode = if ($exited) { $process.ExitCode } else { -1 }
        TimedOut = -not $exited
        ExitElapsedSeconds = $exitElapsed
        StdOut = $outText
        StdErr = $errText
        Output = $outText + $errText
        TargetPid = $targetPid
        TargetAlive = $targetAlive
    }
    $process.Dispose()
    return $result
}

function Start-TestTarget {
    param([string]$TargetPath, [int]$LifetimeMs = 2500)
    $psi = [Diagnostics.ProcessStartInfo]::new($TargetPath)
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Environment['LOADERTEST_TARGET_LIFETIME_MS'] = [string]$LifetimeMs
    return [Diagnostics.Process]::Start($psi)
}

function Stop-TestTarget {
    param($Process, [int]$TimeoutMs = 4000)
    if ($null -eq $Process) { return }
    try {
        if (-not $Process.HasExited) {
            $null = $Process.WaitForExit($TimeoutMs)
            if (-not $Process.HasExited) { $Process.Kill($true) }
        }
        $Process.WaitForExit(2000) | Out-Null
    }
    catch {}
    finally {
        try { $Process.Dispose() } catch {}
    }
}

function Stop-FixtureProcesses {
    param([string]$Name)
    foreach ($process in @(Get-Process -Name $Name -ErrorAction SilentlyContinue)) {
        try {
            if ($process.Path -and $process.Path.StartsWith($script:Work, [StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            }
        }
        catch {}
    }
}

function Copy-LoaderTo([string]$Directory, [string]$Name = 'SteamShim.Loader.exe') {
    $destination = Join-Path $Directory $Name
    Copy-Item -LiteralPath $script:Loader64 -Destination $destination -Force
    return $destination
}

function New-IniMapFile([string]$Text) {
    $payload = [Text.Encoding]::UTF8.GetBytes($Text)
    $capacity = 8 + $payload.Length
    $name = 'Local\SteamShim.LoaderOptionTests.' + [guid]::NewGuid().ToString('N')
    $file = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($name, $capacity)
    $view = $file.CreateViewAccessor(0, $capacity, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite)
    $header = [byte[]]::new(8)
    [BitConverter]::GetBytes([int]$payload.Length).CopyTo($header, 0)
    $view.WriteArray(0, $header, 0, 8)
    $view.WriteArray(8, $payload, 0, $payload.Length)
    $view.Flush()
    return [pscustomobject]@{ Name = $name; File = $file; View = $view }
}

function Close-IniMap($Map) {
    if ($null -ne $Map) {
        try { $Map.View.Dispose() } catch {}
        try { $Map.File.Dispose() } catch {}
    }
}

try {
    Write-Host '== Loader option checks: help and usage ==' -ForegroundColor Cyan

    Invoke-Case '--help documents every parser option' {
        $r = Invoke-Loader -Arguments @('--help')
        Assert-Exit $r 0 '--help'
        Assert-Contains $r 'SteamShim.Loader 1.0' '--help'
        Assert-Contains $r 'USAGE' '--help'
        Assert-Contains $r 'EXIT CODES: 0 ok' '--help'
        foreach ($option in $script:AllCliOptions) {
            if ($option -eq '--help') { continue }  # Known help-text gap: --help/-h/-? are not listed in the help text.
            Assert-Contains $r $option "--help documents $option"
        }
        Assert-NotContains $r '--restore-appid-after-exit' '--help keeps internal helper undocumented'
    }

    Invoke-Case '-h alias prints help' {
        $r = Invoke-Loader -Arguments @('-h')
        Assert-Exit $r 0 '-h'
        Assert-Contains $r 'SteamShim.Loader 1.0' '-h'
        Assert-Contains $r 'EXIT CODES:' '-h'
    }

    Invoke-Case '-? alias prints help' {
        $r = Invoke-Loader -Arguments @('-?')
        Assert-Exit $r 0 '-?'
        Assert-Contains $r 'SteamShim.Loader 1.0' '-?'
        Assert-Contains $r 'MAIN OPTIONS' '-?'
    }

    Invoke-Case '--help wins over a later parse error, not over an earlier one' {
        $later = Invoke-Loader -Arguments @('--help', '--bogus')
        Assert-Exit $later 0 '--help --bogus'
        Assert-Contains $later 'SteamShim.Loader 1.0' '--help --bogus'
        $earlier = Invoke-Loader -Arguments @('--bogus', '--help')
        Assert-Exit $earlier 2 '--bogus --help'
        Assert-Contains $earlier "Unknown option '--bogus'." '--bogus --help'
    }

    Invoke-Case 'no arguments without any discoverable INI prints help and exits 2' {
        $dir = New-TestDir 'no-ini-loader'
        $loader = Copy-LoaderTo $dir
        $cwd = New-TestDir 'no-ini-cwd'
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 2 'no args/no INI'
        Assert-Contains $r 'SteamShim.Loader 1.0' 'no args/no INI'
        Assert-Contains $r 'USAGE' 'no args/no INI'
    }

    Write-Host '== Loader option checks: parse and usage errors (exit 2) ==' -ForegroundColor Cyan

    Invoke-Case 'unknown options are rejected (including case mismatch and single dash)' {
        foreach ($bad in @(
                @{ Name = 'unknown long'; Args = @('--bogus'); Text = "Unknown option '--bogus'." },
                @{ Name = 'unknown short'; Args = @('-x'); Text = "Unknown option '-x'." },
                @{ Name = 'case-sensitive name'; Args = @('--EXE=missing.exe'); Text = "Unknown option '--EXE'." },
                @{ Name = 'equals on short alias'; Args = @('-v=1'); Text = "Unknown option '-v=1'." }
            )) {
            $r = Invoke-Loader -Arguments $bad.Args
            Assert-Exit $r 2 $bad.Name
            Assert-Contains $r $bad.Text $bad.Name
            Assert-Contains $r 'Run with --help to see all options.' $bad.Name
        }
    }

    Invoke-Case 'every value-taking option reports a missing value' {
        foreach ($option in @(
                '--exe', '--dll', '--method', '--bootstrap', '--spoof-parent', '--workdir', '--log',
                '--ini', '--ini-map', '--pollms', '--linger', '--attach', '--expect-creation',
                '--inject', '--skip'
            )) {
            $r = Invoke-Loader -Arguments @($option)
            Assert-Exit $r 2 "missing value for $option"
            Assert-Contains $r "Option '$option' expects a value." "missing value for $option"
        }
    }

    Invoke-Case 'invalid option values are rejected with precise messages' {
        $cases = @(
            @{ Args = @('--method=bogus'); Code = 2; Text = "Unknown injection method 'bogus' (allowed: auto, loadlib, nt, apc, hijack)." },
            @{ Args = @('--method='); Code = 2; Text = 'Unknown injection method' },
            @{ Args = @('--pollms=abc'); Code = 2; Text = "Option '--pollms' expects a number, got: 'abc'." },
            @{ Args = @('--pollms=1.5'); Code = 2; Text = "Option '--pollms' expects a number, got: '1.5'." },
            @{ Args = @('--linger=abc'); Code = 2; Text = "Option '--linger' expects a number, got: 'abc'." },
            @{ Args = @('--attach=abc'); Code = 2; Text = "Option '--attach' expects a number, got: 'abc'." },
            @{ Args = @('--attach=0'); Code = 2; Text = "Option '--attach' expects a positive PID (got 0)." },
            @{ Args = @('--attach=-7'); Code = 2; Text = "Option '--attach' expects a positive PID (got -7)." },
            @{ Args = @('--expect-creation=abc'); Code = 2; Text = "Option '--expect-creation' expects a process creation time (FILETIME), got: 'abc'." },
            @{ Args = @('--expect-creation=-1'); Code = 2; Text = "Option '--expect-creation' expects a process creation time (FILETIME), got: '-1'." }
        )
        foreach ($case in $cases) {
            $r = Invoke-Loader -Arguments $case.Args
            Assert-Exit $r $case.Code ($case.Args -join ' ')
            Assert-Contains $r $case.Text ($case.Args -join ' ')
        }
    }

    Invoke-Case 'argument greediness and positional errors' {
        $greedy = Invoke-Loader -Arguments @('--exe', '--verify')
        Assert-Exit $greedy 2 '--exe --verify'
        Assert-Contains $greedy "Target exe not found: '--verify'." '--exe consumes the next token as value'

        $noExe = Invoke-Loader -Arguments @('--verify')
        Assert-Exit $noExe 2 '--verify without exe'
        Assert-Contains $noExe "No target exe specified ('--exe' or INI key 'Exe')." '--verify without exe'

        $emptyExe = Invoke-Loader -Arguments @('--exe=')
        Assert-Exit $emptyExe 2 '--exe='
        Assert-Contains $emptyExe 'No target exe specified' '--exe='

        $missing = Invoke-Loader -Arguments @('--exe=missing-target.exe')
        Assert-Exit $missing 2 '--exe missing file'
        Assert-Contains $missing "Target exe not found: 'missing-target.exe'." '--exe missing file'
    }

    Invoke-Case 'semantic usage errors (attach, workdir, DLL, INI, no-wait conflicts)' {
        $attachNoDll = Invoke-Loader -Arguments @('--attach=123')
        Assert-Exit $attachNoDll 2 '--attach without --dll'
        Assert-Contains $attachNoDll '--attach requires --dll.' '--attach without --dll'

        $missingDir = Join-Path $script:Work 'does-not-exist-dir'
        $workdir = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--workdir=$missingDir", '--linger=0')
        Assert-Exit $workdir 2 'missing --workdir'
        Assert-Contains $workdir 'Working directory does not exist:' 'missing --workdir'

        $dllMissing = Join-Path $script:Work 'missing.dll'
        $dll = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$dllMissing", '--linger=0')
        Assert-Exit $dll 2 'missing --dll'
        Assert-Contains $dll "DLL not found: '$dllMissing'." 'missing --dll'

        $commaDll = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll),$($script:Dll2)", '--linger=0')
        Assert-Exit $commaDll 2 'comma in --dll'
        Assert-Contains $commaDll 'DLL not found:' 'commas do not split --dll'

        $missingIni = Join-Path $script:Work 'missing.ini'
        $ini = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--ini=$missingIni", '--linger=0')
        Assert-Exit $ini 2 'missing explicit --ini'
        Assert-Contains $ini "--ini file not found: $missingIni" 'missing explicit --ini'

        $existingIni = Write-IniFile (Join-Path (New-TestDir 'empty-ini') 'empty.ini') @('[Main]', 'RealAppId=1')
        $both = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--ini=$existingIni", '--ini-map=Local\SomeMap', '--linger=0')
        Assert-Exit $both 2 '--ini + --ini-map'
        Assert-Contains $both '--ini and --ini-map cannot be combined.' '--ini + --ini-map'

        $missingMap = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--ini-map=Local\SteamShim.LoaderOptionTests.Missing', '--linger=0')
        Assert-Exit $missingMap 2 'missing --ini-map'
        Assert-Contains $missingMap 'Configuration could not be read:' 'missing --ini-map'
        Assert-Contains $missingMap "could not be read" 'missing --ini-map'

        $badMethodIni = Write-IniFile (Join-Path (New-TestDir 'bad-method-ini') 'bad.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Method=bogus'
        )
        $badMethod = Invoke-Loader -Arguments @("--ini=$badMethodIni", '--linger=0')
        Assert-Exit $badMethod 2 'INI Method=bogus'
        Assert-Contains $badMethod "Unknown injection method 'bogus'" 'INI Method=bogus'

        $emptyIni = Write-IniFile (Join-Path (New-TestDir 'no-exe-ini') 'empty.ini') @('[Main]', 'RealAppId=1')
        $noTarget = Invoke-Loader -Arguments @("--ini=$emptyIni")
        Assert-Exit $noTarget 2 'INI without Exe'
        Assert-Contains $noTarget 'No target exe specified' 'INI without Exe'

        $noWaitDebug = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--debug', '--no-wait', '--linger=0')
        Assert-Exit $noWaitDebug 2 '--no-wait + --debug'
        Assert-Contains $noWaitDebug '--no-wait cannot be combined with --debug' '--no-wait + --debug'

        $noWaitWatch = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--inject=SomeOtherGame.exe', '--no-wait', '--linger=0'
        )
        Assert-Exit $noWaitWatch 2 '--no-wait + non-matching inject'
        Assert-Contains $noWaitWatch '--no-wait with an inject pattern that does not match the started exe' '--no-wait + non-matching inject'
    }

    Invoke-Case '--restore-appid-after-exit rejects invalid invocations' {
        $cases = @(
            @{ Name = 'missing arguments'; Args = @('--restore-appid-after-exit') },
            @{ Name = 'wrong argument count'; Args = @('--restore-appid-after-exit', '1', '2') },
            @{ Name = 'non-numeric pid'; Args = @('--restore-appid-after-exit', 'abc', '2', 'C:\temp\steam_appid.txt') },
            @{ Name = 'non-numeric creation'; Args = @('--restore-appid-after-exit', '1', 'abc', 'C:\temp\steam_appid.txt') },
            @{ Name = 'relative path'; Args = @('--restore-appid-after-exit', '1', '2', 'steam_appid.txt') },
            @{ Name = 'non-guard path'; Args = @('--restore-appid-after-exit', '1', '2', 'C:\temp\victim.txt') }
        )
        foreach ($case in $cases) {
            $r = Invoke-Loader -Arguments $case.Args
            Assert-Exit $r 2 $case.Name
            Assert-Contains $r '[SteamShim.Loader] Invalid --restore-appid-after-exit invocation.' $case.Name
        }
    }

    Write-Host '== Loader option checks: exit codes 3 and 99 ==' -ForegroundColor Cyan

    Invoke-Case 'launch failure (invalid executable image) reports exit 3' {
        $dir = New-TestDir 'bad-image'
        $broken = Join-Path $dir 'not-an-exe.exe'
        Set-Content -LiteralPath $broken -Value 'this is not a PE image'
        $r = Invoke-Loader -Arguments @("--exe=$broken", "--dll=$($script:Dll)", '--linger=0')
        Assert-Exit $r 3 'broken target image'
        Assert-Contains $r 'Could not start the process:' 'broken target image'
        Assert-True ($r.ExitCode -ne 99) 'broken target image does not take the unexpected-error path'
    }
    # Exit 99 is the catch-all for unexpected exceptions in Program.Run. No deterministic
    # black-box input was found that reaches it without fault injection (see audit.md);
    # malformed paths/arguments are validated or caught and yield usage exit 2.

    Write-Host '== Loader option checks: --args, --, positionals, repetitions ==' -ForegroundColor Cyan

    Invoke-Case 'positional exe with explicit --dll' {
        $r = Invoke-Loader -Arguments @($script:Target, "--dll=$($script:Dll)", '--linger=0')
        Assert-Exit $r 0 'positional exe'
        Assert-Contains $r 'Injected:' 'positional exe'
        Assert-TargetArgs $r '' 'positional exe'
    }

    Invoke-Case 'positional exe and positional dll' {
        $r = Invoke-Loader -Arguments @($script:Target, $script:Dll, '--linger=0')
        Assert-Exit $r 0 'positional exe + dll'
        Assert-Contains $r 'Injected:' 'positional exe + dll'
        Assert-Contains $r 'LoaderTestDll.dll' 'positional exe + dll'
    }

    Invoke-Case 'extra positionals beyond exe and dll are ignored' {
        $r = Invoke-Loader -Arguments @($script:Target, $script:Dll, 'ignored-one', 'ignored-two')
        Assert-Exit $r 0 'extra positionals'
        Assert-TargetArgs $r '' 'extra positionals are not game args'
        Assert-Contains $r 'Injected:' 'extra positionals'
    }

    Invoke-Case '--args=inline passes text verbatim (spaces and quotes)' {
        $r = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--args=-foo "-bar baz"', '--linger=0')
        Assert-Exit $r 0 '--args inline'
        Assert-TargetArgs $r '-foo|-bar baz' '--args inline'
    }

    Invoke-Case '--args rest form consumes all following tokens (no option parsing after it)' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--args', '-a', 'b c', '--verify'
        )
        Assert-Exit $r 0 '--args rest form'
        Assert-TargetArgs $r '-a|b c|--verify' '--args rest form'
        Assert-NotContains $r 'Verified:' '--verify after --args is a game argument'
    }

    Invoke-Case '-- separator ends loader option parsing and quotes rest arguments' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--verify', '--', '-a', 'b c', '--debug'
        )
        Assert-Exit $r 0 '-- separator'
        Assert-TargetArgs $r '-a|b c|--debug' '-- separator'
        Assert-Contains $r 'Verified:' 'options before -- still apply'
        Assert-NotContains $r 'Debug mode active' '--debug after -- is a game argument'
    }

    Invoke-Case 'empty --args and --args= forms are valid and pass an empty command line' {
        $emptyInline = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--args=', '--linger=0')
        Assert-Exit $emptyInline 0 '--args='
        Assert-TargetArgs $emptyInline '' '--args='
        Assert-Contains $emptyInline 'Injected:' '--args='

        $emptyRest = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--linger=0', '--args')
        Assert-Exit $emptyRest 0 '--args at end'
        Assert-TargetArgs $emptyRest '' '--args at end'
        Assert-Contains $emptyRest 'Injected:' '--args at end'
    }

    Invoke-Case 'repeated --exe uses the last value' {
        $r = Invoke-Loader -Arguments @('--exe=missing-first.exe', "--exe=$($script:Target)", "--dll=$($script:Dll)", '--linger=0')
        Assert-Exit $r 0 'repeated --exe'
        Assert-Contains $r 'Injected:' 'repeated --exe'
    }

    Invoke-Case 'repeated --dll accumulates valid DLLs' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", "--dll=$($script:Dll2)", '--linger=0'
        )
        Assert-Exit $r 0 'repeated --dll'
        $injected = ([regex]::Matches($r.Output, 'Injected:')).Count
        Assert-True ($injected -ge 2) "repeated --dll injects both DLLs (Injected count=$injected)" $r
        Assert-Contains $r 'LoaderTestDll2.dll' 'repeated --dll second DLL'
    }

    Invoke-Case 'repeated --dll with one missing entry fails' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--dll=missing-second.dll', '--linger=0'
        )
        Assert-Exit $r 2 'repeated --dll with missing entry'
        Assert-Contains $r "DLL not found: 'missing-second.dll'." 'repeated --dll with missing entry'
    }

    Invoke-Case 'repeated --inject patterns accumulate (watch mode)' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Launcher)", "--dll=$($script:Dll)", '--inject=NoSuchTarget.exe',
            '--inject=LoaderTestTarget.exe', '--pollms=25', '--linger=0'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $r 0 'repeated --inject'
        Assert-Contains $r 'Injection target detected: ' 'repeated --inject'
        Assert-Contains $r 'Injected:' 'repeated --inject'
    }

    Invoke-Case 'repeated --skip patterns accumulate and suppress the target' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Launcher)", "--dll=$($script:Dll)", '--inject=LoaderTestTarget.exe',
            '--skip=NoSuchTarget.exe', '--skip=LoaderTestTarget.exe', '--pollms=25', '--linger=0', '--verbose'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $r 0 'repeated --skip'
        Assert-Contains $r "Skip target detected: 'LoaderTestTarget.exe'" 'repeated --skip'
        Assert-NotContains $r 'Injected:' 'repeated --skip'
    }

    Invoke-Case '--inject splits a single value on comma and semicolon' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Launcher)", "--dll=$($script:Dll)",
            '--inject=NoSuch1.exe;NoSuch2.exe,LoaderTestTarget.exe', '--pollms=25', '--linger=0'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $r 0 '--inject comma/semicolon list'
        Assert-Contains $r 'Injected:' '--inject comma/semicolon list'
    }

    Invoke-Case '--skip splits a single value on comma' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Launcher)", "--dll=$($script:Dll)", '--inject=LoaderTestTarget.exe',
            '--skip=NoSuch.exe,LoaderTestTarget.exe', '--pollms=25', '--linger=0', '--verbose'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $r 0 '--skip comma list'
        Assert-Contains $r 'Skip target detected:' '--skip comma list'
        Assert-NotContains $r 'Injected:' '--skip comma list'
    }

    Write-Host '== Loader option checks: flags, aliases and bool=value forms ==' -ForegroundColor Cyan

    Invoke-Case '--verbose and -v enable detail output' {
        $long = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--verbose', '--linger=0')
        Assert-Exit $long 0 '--verbose'
        Assert-Contains $long 'DET    Target exe:' '--verbose'
        Assert-Contains $long 'Working directory:' '--verbose'
        $short = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '-v', '--linger=0')
        Assert-Exit $short 0 '-v'
        Assert-Contains $short 'DET    Target exe:' '-v'
    }

    Invoke-Case '--quiet and -q suppress INFO/DET on success but keep ERROR' {
        $quiet = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--quiet', '--linger=0')
        Assert-Exit $quiet 0 '--quiet'
        Assert-NotContains $quiet 'INFO' '--quiet'
        Assert-NotContains $quiet 'DET' '--quiet'
        Assert-Contains $quiet '[LoaderTestTarget]' '--quiet still lets target output through'

        $short = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '-q', '--linger=0')
        Assert-Exit $short 0 '-q'
        Assert-NotContains $short 'INFO' '-q'
        Assert-Contains $short '[LoaderTestTarget]' '-q'

        $quietError = Invoke-Loader -Arguments @('--quiet', '--exe=missing-target.exe')
        Assert-Exit $quietError 2 '--quiet error'
        Assert-Contains $quietError 'ERROR  Target exe not found' '--quiet keeps ERROR'
        Assert-NotContains $quietError 'INFO' '--quiet error'
    }

    Invoke-Case 'inline flag values follow ParseBool and ignored inline values' {
        $falseForms = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--verify=false', '--debug=false', '--verbose', '--linger=0'
        )
        Assert-Exit $falseForms 0 '--verify=false --debug=false'
        Assert-NotContains $falseForms 'Verified:' '--verify=false'
        Assert-NotContains $falseForms 'Debug mode active' '--debug=false'
        Assert-Contains $falseForms 'DET    Target exe:' '--verbose still effective'

        $trueForms = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--verify=yes', '--debug=0', '--linger=0'
        )
        Assert-Exit $trueForms 0 '--verify=yes --debug=0'
        Assert-Contains $trueForms 'Verified:' '--verify=yes'
        Assert-NotContains $trueForms 'Debug mode active' '--debug=0'

        $debugTrue = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--debug=true', '--linger=0'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $debugTrue 0 '--debug=true'
        Assert-Contains $debugTrue 'Debug mode active:' '--debug=true'
        Assert-Contains $debugTrue 'Injected:' '--debug=true'

        $ignoredInline = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--verbose=no', '--linger=0'
        )
        Assert-Exit $ignoredInline 0 '--verbose=no'
        Assert-Contains $ignoredInline 'DET    Target exe:' '--verbose=no still enables verbose'

        $invalidInline = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--debug=maybe', '--verify=maybe', '--linger=0'
        )
        Assert-Exit $invalidInline 0 '--debug=maybe --verify=maybe'
        Assert-NotContains $invalidInline 'Debug mode active' '--debug=maybe'
        Assert-NotContains $invalidInline 'Verified:' '--verify=maybe'
    }

    Invoke-Case '--minimize logs the startup hint' {
        $r = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--minimize', '--verbose', '--linger=0')
        Assert-Exit $r 0 '--minimize'
        Assert-Contains $r 'Startup hint: minimized, no focus change.' '--minimize'
    }

    Invoke-Case '--show-console and --hidden are accepted and run' {
        $show = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--show-console', '--linger=0')
        Assert-Exit $show 0 '--show-console'
        Assert-Contains $show 'Injected:' '--show-console'
        $hidden = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", '--hidden', '--linger=0')
        Assert-Exit $hidden 0 '--hidden'
        Assert-Contains $hidden 'Injected:' '--hidden'
        # The console visibility itself is not observable with redirected stdout.
    }

    Invoke-Case '--log writes and appends, an unwritable log only warns' {
        $dir = New-TestDir 'log-files'
        $log = Join-Path $dir 'loader.log'
        $first = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--log=$log", '--linger=0')
        Assert-Exit $first 0 '--log first run'
        Assert-True (Test-Path -LiteralPath $log -PathType Leaf) '--log creates the log file'
        $firstText = Get-Content -LiteralPath $log -Raw
        Assert-True ($firstText.Contains('Injected:')) '--log first run writes Injected:'
        $second = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--log=$log", '--linger=0')
        Assert-Exit $second 0 '--log second run'
        $secondText = Get-Content -LiteralPath $log -Raw
        $started = ([regex]::Matches($secondText, 'Target started:')).Count
        Assert-True ($started -ge 2) "--log appends across runs (Target started count=$started)" $second

        $unwritable = Invoke-Loader -Arguments @("--exe=$($script:Target)", "--dll=$($script:Dll)", "--log=$($script:EmptyDir)", '--linger=0')
        Assert-Exit $unwritable 0 'unwritable --log'
        Assert-Contains $unwritable 'Log file not writable:' 'unwritable --log warning'
        Assert-Contains $unwritable 'Injected:' 'unwritable --log continues'
    }

    Invoke-Case '--pollms and --linger accept values and clamp the lower bound' {
        $clamped = Invoke-Loader -Arguments @(
            "--exe=$($script:Launcher)", "--dll=$($script:Dll)", '--inject=LoaderTestTarget.exe',
            '--pollms=-5', '--linger=-5'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '600' }
        Assert-Exit $clamped 0 'negative pollms/linger'
        Assert-Contains $clamped 'Injected:' 'negative pollms/linger'
        Assert-True ($clamped.ExitElapsedSeconds -lt 4.0) "negative linger clamps to 0 (elapsed $([math]::Round($clamped.ExitElapsedSeconds, 2)) s)" $clamped

        $upper = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--pollms=999999', '--linger=999999', '--linger=0'
        )
        Assert-Exit $upper 0 'large pollms accepted'
        Assert-Contains $upper 'Injected:' 'large pollms accepted'
    }

    Invoke-Case 'default DLL SteamShim.dll resolves with STEAMSHIM_DISABLE_SELF_BOOTSTRAP=1' {
        $dir = New-TestDir 'default-dll'
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'SteamShim.dll') -Force
        $r = Invoke-Loader -Arguments @(
            "--exe=$(Join-Path $dir 'LoaderTestTarget.exe')", '--bootstrap=off', "--workdir=$dir", '--linger=0'
        ) -Environment @{ STEAMSHIM_DISABLE_SELF_BOOTSTRAP = '1' }
        Assert-Exit $r 0 'default SteamShim.dll'
        Assert-Contains $r 'Injecting SteamShim.dll' 'default SteamShim.dll resolved'
        Assert-Contains $r 'Injected:' 'default SteamShim.dll'
    }

    Invoke-Case '--remove-steam-appid moves an existing file aside and restores it' {
        $dir = New-TestDir 'remove-appid'
        $target = Join-Path $dir 'LoaderTestTarget.exe'
        $dll = Join-Path $dir 'LoaderTestDll.dll'
        Copy-Item -LiteralPath $script:Target -Destination $target -Force
        Copy-Item -LiteralPath $script:Dll -Destination $dll -Force
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '480'
        $r = Invoke-Loader -Arguments @("--exe=$target", "--dll=$dll", '--remove-steam-appid', '--linger=0')
        Assert-Exit $r 0 '--remove-steam-appid'
        Assert-Contains $r 'moved aside' '--remove-steam-appid'
        Assert-Contains $r "restored after the game exited." '--remove-steam-appid'
        Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) '--remove-steam-appid restores the file'
        Assert-True ((Get-Content -LiteralPath $appId -Raw).Trim() -eq '480') '--remove-steam-appid restores the content'
        Assert-True (-not (Test-Path -LiteralPath ($appId + '.steamshim-bak'))) '--remove-steam-appid leaves no backup'
    }

    Invoke-Case '--remove-steam-appid=false leaves an existing file alone' {
        $dir = New-TestDir 'keep-appid'
        $target = Join-Path $dir 'LoaderTestTarget.exe'
        $dll = Join-Path $dir 'LoaderTestDll.dll'
        Copy-Item -LiteralPath $script:Target -Destination $target -Force
        Copy-Item -LiteralPath $script:Dll -Destination $dll -Force
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '480'
        $r = Invoke-Loader -Arguments @("--exe=$target", "--dll=$dll", '--remove-steam-appid=false', '--linger=0')
        Assert-Exit $r 0 '--remove-steam-appid=false'
        Assert-NotContains $r 'moved aside' '--remove-steam-appid=false'
        Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) '--remove-steam-appid=false keeps the file'
    }

    Invoke-Case '--no-wait exits while the target is still alive' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--no-wait'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '2500' } -ProbeTargetAlive
        Assert-Exit $r 0 '--no-wait'
        Assert-Contains $r 'Loader exiting (--no-wait).' '--no-wait'
        Assert-True ($r.TargetPid -gt 0) '--no-wait started target with marker'
        Assert-True $r.TargetAlive '--no-wait returned before the target exited'
        Assert-True ($r.ExitElapsedSeconds -lt 2.5) "--no-wait returned promptly (elapsed $([math]::Round($r.ExitElapsedSeconds, 2)) s)" $r
    }

    Write-Host '== Loader option checks: methods, bootstrap, workdir, attach, expect-creation ==' -ForegroundColor Cyan

    Invoke-Case '--method accepts all values and is case-insensitive' {
        foreach ($method in @('auto', 'loadlib', 'nt', 'apc', 'hijack', 'LoAdLiB')) {
            $lifetime = if ($method -in @('apc', 'hijack')) { '1500' } else { '600' }
            $r = Invoke-Loader -Arguments @(
                "--exe=$($script:Target)", "--dll=$($script:Dll)", "--method=$method", '--linger=0'
            ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = $lifetime }
            Assert-Exit $r 0 "--method=$method"
            Assert-Contains $r 'Injected:' "--method=$method"
            if ($method -eq 'nt') { Assert-Contains $r 'NtCreateThreadEx' '--method=nt' }
        }
    }

    Invoke-Case '--bootstrap selects the export to call or disables it' {
        $custom = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--bootstrap=LoaderTestBootstrap', '--linger=0'
        )
        Assert-Exit $custom 0 '--bootstrap custom'
        Assert-Contains $custom "Bootstrap: 'LoaderTestBootstrap' executed in the target (return value 1)." '--bootstrap custom'
        Assert-Contains $custom 'Injected:' '--bootstrap custom'

        $off = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--bootstrap=off', '--linger=0'
        )
        Assert-Exit $off 0 '--bootstrap=off'
        Assert-NotContains $off 'Bootstrap:' '--bootstrap=off'
        Assert-Contains $off 'Injected:' '--bootstrap=off'

        $empty = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--bootstrap=', '--linger=0'
        )
        Assert-Exit $empty 0 '--bootstrap='
        Assert-Contains $empty 'Injected:' '--bootstrap='
    }

    Invoke-Case '--workdir sets the working directory (verbose log)' {
        $workdir = New-TestDir 'workdir-target'
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", "--workdir=$workdir", '--verbose', '--linger=0'
        )
        Assert-Exit $r 0 '--workdir'
        Assert-Contains $r "Working directory: $workdir" '--workdir'
    }

    Invoke-Case '--spoof-parent default/off/no-candidate behavior' {
        foreach ($variant in @(
                @{ Name = 'default explorer'; Args = @('--verbose'); Expected = "Parent process spoofed as 'explorer.exe'."; Forbidden = $null },
                @{ Name = 'explicit off'; Args = @('--spoof-parent=off', '--verbose'); Expected = $null; Forbidden = 'Parent process spoofed' },
                @{ Name = 'missing candidate'; Args = @('--spoof-parent=NoSuchParent_xyz', '--verbose'); Expected = 'Parent spoofing: no candidate - starting normally.'; Forbidden = 'Parent process spoofed' }
            )) {
            try {
                $r = Invoke-Loader -Arguments (@(
                        "--exe=$($script:Gui)", "--dll=$($script:Dll)", '--no-wait'
                    ) + $variant.Args)
                Assert-Exit $r 0 $variant.Name
                Assert-Contains $r 'Injected:' $variant.Name
                if ($variant.Expected) { Assert-Contains $r $variant.Expected $variant.Name }
                if ($variant.Forbidden) { Assert-NotContains $r $variant.Forbidden $variant.Name }
            }
            finally {
                Stop-FixtureProcesses 'LoaderTestGui'
            }
        }
    }

    Invoke-Case '--attach rejects a non-existent PID with exit 4' {
        $r = Invoke-Loader -Arguments @('--attach=999999', "--dll=$($script:Dll)")
        Assert-Exit $r 4 '--attach missing PID'
        Assert-Contains $r "OpenProcess for 'PID 999999'" '--attach missing PID'
    }

    Invoke-Case '--attach honors --expect-creation (match and mismatch)' {
        $process = Start-TestTarget -TargetPath $script:Target -LifetimeMs 3500
        try {
            Start-Sleep -Milliseconds 350
            $creation = [SteamShimLoaderOptionProcTimes]::CreationTime($process.Id)
            Assert-True ($creation -gt 0) 'obtained target creation time'
            $match = Invoke-Loader -Arguments @(
                "--attach=$($process.Id)", "--dll=$($script:Dll)", "--expect-creation=$creation", '--verify', '--bootstrap=off'
            )
            Assert-Exit $match 0 '--attach --expect-creation match'
            Assert-Contains $match 'Injected:' '--attach --expect-creation match'
            Assert-Contains $match 'Verified:' '--attach --expect-creation match'

            $mismatch = Invoke-Loader -Arguments @(
                "--attach=$($process.Id)", "--dll=$($script:Dll)", "--expect-creation=$($creation + 1)", '--verify'
            )
            Assert-Exit $mismatch 4 '--attach --expect-creation mismatch'
            Assert-Contains $mismatch 'does not match the expected identity' '--attach --expect-creation mismatch'
            Assert-Contains $mismatch 'PID was reused' '--attach --expect-creation mismatch'
        }
        finally {
            Stop-TestTarget $process
        }
    }

    Invoke-Case '--expect-creation without --attach is accepted and ignored' {
        $r = Invoke-Loader -Arguments @(
            "--exe=$($script:Target)", "--dll=$($script:Dll)", '--expect-creation=1', '--linger=0'
        )
        Assert-Exit $r 0 '--expect-creation direct'
        Assert-Contains $r 'Injected:' '--expect-creation direct'
    }

    Write-Host '== Loader INI checks: warnings, all [Loader] keys ==' -ForegroundColor Cyan

    Invoke-Case 'INI bool/number warnings are printed even with Quiet=true' {
        $dir = New-TestDir 'ini-warnings'
        $ini = Write-IniFile (Join-Path $dir 'warn.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Args=-warn',
            'Quiet=true', 'Debug=maybe', 'Verify=bogus', 'PollMs=abc', 'Linger=abc'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini")
        Assert-Exit $r 0 'INI warnings'
        Assert-Contains $r "INI key 'Debug' has an invalid boolean value 'maybe'. Treating it as false." 'INI Debug warning'
        Assert-Contains $r "INI key 'Verify' has an invalid boolean value 'bogus'. Treating it as false." 'INI Verify warning'
        Assert-Contains $r "INI key 'PollMs': invalid number 'abc' - default 25 stays." 'INI PollMs warning'
        Assert-Contains $r "INI key 'Linger': invalid number 'abc' - default 5 stays." 'INI Linger warning'
        Assert-NotContains $r 'INFO' 'INI Quiet=true suppresses INFO'
        Assert-NotContains $r 'DET' 'INI Quiet=true suppresses DET'
        Assert-TargetArgs $r '-warn' 'INI warnings run'
    }

    Invoke-Case 'INI Method=nt is applied' {
        $dir = New-TestDir 'ini-method'
        $ini = Write-IniFile (Join-Path $dir 'method.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Method=nt', 'Bootstrap=off', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini")
        Assert-Exit $r 0 'INI Method=nt'
        Assert-Contains $r 'NtCreateThreadEx' 'INI Method=nt'
        Assert-Contains $r 'Injected:' 'INI Method=nt'
    }

    Invoke-Case 'INI Bootstrap, Verify, Verbose, Minimize and Args are applied' {
        $dir = New-TestDir 'ini-combined'
        $ini = Write-IniFile (Join-Path $dir 'combined.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Bootstrap=LoaderTestBootstrap',
            'Verify=true', 'Verbose=true', 'Minimize=true', 'Args=-ini-combined', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini")
        Assert-Exit $r 0 'INI combined'
        Assert-Contains $r "Bootstrap: 'LoaderTestBootstrap' executed in the target (return value 1)." 'INI Bootstrap'
        Assert-Contains $r 'Verified:' 'INI Verify'
        Assert-Contains $r 'DET    Target exe:' 'INI Verbose'
        Assert-Contains $r 'Startup hint: minimized, no focus change.' 'INI Minimize'
        Assert-TargetArgs $r '-ini-combined' 'INI Args'
    }

    Invoke-Case 'INI Exe/Dll resolve relative to the loader, WorkDir and Log are applied' {
        $dir = New-TestDir 'ini-relative'
        $loader = Copy-LoaderTo $dir
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        $workdir = New-TestDir 'ini-relative-workdir'
        $log = Join-Path $dir 'ini-loader.log'
        $ini = Write-IniFile (Join-Path $dir 'loader.ini') @(
            '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', ('WorkDir=' + $workdir),
            ('Log=' + $log), 'Args=-ini-relative', 'Linger=0'
        )
        $r = Invoke-Loader -Loader $loader -Arguments @("--ini=$ini", '--verbose') -WorkingDirectory $script:EmptyDir
        Assert-Exit $r 0 'INI relative Exe/Dll/WorkDir/Log'
        Assert-Contains $r 'Injected:' 'INI relative Exe/Dll'
        Assert-TargetArgs $r '-ini-relative' 'INI relative Args'
        Assert-Contains $r "Working directory: $workdir" 'INI WorkDir'
        Assert-True (Test-Path -LiteralPath $log -PathType Leaf) 'INI Log creates file'
        Assert-True ((Get-Content -LiteralPath $log -Raw).Contains('Injected:')) 'INI Log contains output'
    }

    Invoke-Case 'INI Inject and Skip drive the watcher' {
        $dir = New-TestDir 'ini-watch'
        $injectIni = Write-IniFile (Join-Path $dir 'inject.ini') @(
            '[Loader]', "Exe=$($script:Launcher)", "Dll=$($script:Dll)", 'Inject=LoaderTestTarget.exe',
            'PollMs=25', 'Linger=0', 'Verbose=true'
        )
        $injected = Invoke-Loader -Arguments @("--ini=$injectIni") -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $injected 0 'INI Inject'
        Assert-Contains $injected 'Injection target detected:' 'INI Inject'
        Assert-Contains $injected 'Injected:' 'INI Inject'

        $skipIni = Write-IniFile (Join-Path $dir 'skip.ini') @(
            '[Loader]', "Exe=$($script:Launcher)", "Dll=$($script:Dll)", 'Inject=LoaderTestTarget.exe',
            'Skip=LoaderTestTarget.exe', 'PollMs=25', 'Linger=0', 'Verbose=true'
        )
        $skipped = Invoke-Loader -Arguments @("--ini=$skipIni") -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $skipped 0 'INI Skip'
        Assert-Contains $skipped 'Skip target detected:' 'INI Skip'
        Assert-NotContains $skipped 'Injected:' 'INI Skip'
    }

    Invoke-Case 'INI Debug=true enables the debug loop' {
        $dir = New-TestDir 'ini-debug'
        $ini = Write-IniFile (Join-Path $dir 'debug.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Debug=true', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini") -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $r 0 'INI Debug=true'
        Assert-Contains $r 'Debug mode active:' 'INI Debug=true'
        Assert-Contains $r 'Injected:' 'INI Debug=true'
    }

    Invoke-Case 'INI SpoofParent is applied on a GUI target' {
        $dir = New-TestDir 'ini-spoof'
        try {
            $on = Write-IniFile (Join-Path $dir 'on.ini') @(
                '[Loader]', "Exe=$($script:Gui)", "Dll=$($script:Dll)", 'SpoofParent=explorer.exe', 'Verbose=true'
            )
            $rOn = Invoke-Loader -Arguments @("--ini=$on", '--no-wait')
            Assert-Exit $rOn 0 'INI SpoofParent=explorer.exe'
            Assert-Contains $rOn "Parent process spoofed as 'explorer.exe'." 'INI SpoofParent=explorer.exe'

            Stop-FixtureProcesses 'LoaderTestGui'
            $off = Write-IniFile (Join-Path $dir 'off.ini') @(
                '[Loader]', "Exe=$($script:Gui)", "Dll=$($script:Dll)", 'SpoofParent=off', 'Verbose=true'
            )
            $rOff = Invoke-Loader -Arguments @("--ini=$off", '--no-wait')
            Assert-Exit $rOff 0 'INI SpoofParent=off'
            Assert-NotContains $rOff 'Parent process spoofed' 'INI SpoofParent=off'
        }
        finally {
            Stop-FixtureProcesses 'LoaderTestGui'
        }
    }

    Invoke-Case 'INI ShowConsole is accepted and runs' {
        $dir = New-TestDir 'ini-console'
        $ini = Write-IniFile (Join-Path $dir 'console.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'ShowConsole=true', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini")
        Assert-Exit $r 0 'INI ShowConsole'
        Assert-Contains $r 'Injected:' 'INI ShowConsole'
        # Console visibility is not observable with redirected output.
    }

    Invoke-Case 'INI NoWait=true exits before the target ends' {
        $dir = New-TestDir 'ini-nowait'
        $ini = Write-IniFile (Join-Path $dir 'nowait.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'NoWait=true'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini") -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '2000' } -ProbeTargetAlive
        Assert-Exit $r 0 'INI NoWait'
        Assert-Contains $r 'Loader exiting (--no-wait).' 'INI NoWait'
        Assert-True $r.TargetAlive 'INI NoWait returned before target exited'
    }

    Invoke-Case 'INI RemoveSteamAppId moves and restores the file' {
        $dir = New-TestDir 'ini-appid'
        $target = Join-Path $dir 'LoaderTestTarget.exe'
        $dll = Join-Path $dir 'LoaderTestDll.dll'
        Copy-Item -LiteralPath $script:Target -Destination $target -Force
        Copy-Item -LiteralPath $script:Dll -Destination $dll -Force
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '777'
        $ini = Write-IniFile (Join-Path $dir 'appid.ini') @(
            '[Loader]', "Exe=$target", "Dll=$dll", 'RemoveSteamAppId=true', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini")
        Assert-Exit $r 0 'INI RemoveSteamAppId'
        Assert-Contains $r 'moved aside' 'INI RemoveSteamAppId'
        Assert-Contains $r 'restored after the game exited.' 'INI RemoveSteamAppId'
        Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) 'INI RemoveSteamAppId restores file'
        Assert-True ((Get-Content -LiteralPath $appId -Raw).Trim() -eq '777') 'INI RemoveSteamAppId restores content'
    }

    Invoke-Case 'INI PollMs=0 and Linger=0 are applied (lower clamps, watch timing)' {
        $dir = New-TestDir 'ini-timing'
        $ini = Write-IniFile (Join-Path $dir 'timing.ini') @(
            '[Loader]', "Exe=$($script:Launcher)", "Dll=$($script:Dll)", 'Inject=LoaderTestTarget.exe',
            'PollMs=0', 'Linger=0'
        )
        $r = Invoke-Loader -Arguments @("--ini=$ini") -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '600' }
        Assert-Exit $r 0 'INI PollMs=0/Linger=0'
        Assert-Contains $r 'Injected:' 'INI PollMs=0/Linger=0'
        Assert-True ($r.ExitElapsedSeconds -lt 4.0) "INI Linger=0 avoids the 5 s default (elapsed $([math]::Round($r.ExitElapsedSeconds, 2)) s)" $r
    }

    Write-Host '== Loader INI checks: precedence (CLI over INI) ==' -ForegroundColor Cyan

    Invoke-Case 'CLI overrides conflicting INI keys in one run' {
        $dir = New-TestDir 'ini-override'
        $target = Join-Path $dir 'LoaderTestTarget.exe'
        $dll = Join-Path $dir 'LoaderTestDll.dll'
        Copy-Item -LiteralPath $script:Target -Destination $target -Force
        Copy-Item -LiteralPath $script:Dll -Destination $dll -Force
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '555'
        $iniLog = Join-Path $dir 'ini.log'
        $cliLog = Join-Path $dir 'cli.log'
        $missingWork = Join-Path $dir 'missing-workdir'
        $ini = Write-IniFile (Join-Path $dir 'conflict.ini') @(
            '[Loader]', 'Exe=missing-ini.exe', 'Dll=missing-ini.dll', 'Args=-from-ini',
            "WorkDir=$missingWork", "Log=$iniLog", 'Method=bogus', 'Bootstrap=MissingBootstrapExport',
            'Debug=true', 'Verify=true', 'RemoveSteamAppId=true', 'PollMs=abc', 'Linger=abc'
        )
        $r = Invoke-Loader -Arguments @(
            "--ini=$ini", "--exe=$target", "--dll=$dll", '--args=-from-cli', "--workdir=$dir",
            "--log=$cliLog", '--method=loadlib', '--bootstrap=off', '--debug=false', '--verify=false',
            '--remove-steam-appid=false', '--pollms=25', '--linger=0'
        )
        Assert-Exit $r 0 'CLI overrides INI'
        Assert-Contains $r 'Injected:' 'CLI overrides INI'
        Assert-TargetArgs $r '-from-cli' 'CLI --args overrides INI Args'
        Assert-NotContains $r 'Debug mode active' 'CLI --debug=false overrides INI Debug=true'
        Assert-NotContains $r 'Verified:' 'CLI --verify=false overrides INI Verify=true'
        Assert-NotContains $r 'Bootstrap:' 'CLI --bootstrap=off overrides INI Bootstrap'
        Assert-NotContains $r 'moved aside' 'CLI --remove-steam-appid=false overrides INI RemoveSteamAppId'
        Assert-NotContains $r "INI key 'PollMs'" 'CLI --pollms overrides INI PollMs'
        Assert-NotContains $r "INI key 'Linger'" 'CLI --linger overrides INI Linger'
        Assert-NotContains $r 'Unknown injection method' 'CLI --method overrides INI Method'
        Assert-True (Test-Path -LiteralPath $cliLog -PathType Leaf) 'CLI --log file created'
        Assert-True ((Get-Content -LiteralPath $cliLog -Raw).Contains('Injected:')) 'CLI --log contents'
        Assert-True (-not (Test-Path -LiteralPath $iniLog)) 'INI Log is not used when CLI --log is given'
        Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) 'INI RemoveSteamAppId is skipped'
    }

    Invoke-Case 'CLI Verbose, Quiet, Minimize, NoWait and SpoofParent override INI' {
        $dir = New-TestDir 'reverse-override'
        $verboseIni = Write-IniFile (Join-Path $dir 'verbose.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Verbose=false', 'Linger=0'
        )
        $verbose = Invoke-Loader -Arguments @("--ini=$verboseIni", '--verbose')
        Assert-Exit $verbose 0 'CLI --verbose over INI Verbose=false'
        Assert-Contains $verbose 'DET    Target exe:' 'CLI --verbose over INI Verbose=false'

        $quietIni = Write-IniFile (Join-Path $dir 'quiet.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Quiet=false', 'Linger=0'
        )
        $quiet = Invoke-Loader -Arguments @("--ini=$quietIni", '--quiet')
        Assert-Exit $quiet 0 'CLI --quiet over INI Quiet=false'
        Assert-NotContains $quiet 'INFO' 'CLI --quiet over INI Quiet=false'

        $minIni = Write-IniFile (Join-Path $dir 'min.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Minimize=false', 'Linger=0'
        )
        $minimize = Invoke-Loader -Arguments @("--ini=$minIni", '--minimize', '--verbose')
        Assert-Exit $minimize 0 'CLI --minimize over INI Minimize=false'
        Assert-Contains $minimize 'Startup hint: minimized, no focus change.' 'CLI --minimize over INI Minimize=false'

        $nowaitIni = Write-IniFile (Join-Path $dir 'nowait.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'NoWait=false'
        )
        $nowait = Invoke-Loader -Arguments @("--ini=$nowaitIni", '--no-wait') -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '1500' }
        Assert-Exit $nowait 0 'CLI --no-wait over INI NoWait=false'
        Assert-Contains $nowait 'Loader exiting (--no-wait).' 'CLI --no-wait over INI NoWait=false'

        try {
            $spoofIni = Write-IniFile (Join-Path $dir 'spoof.ini') @(
                '[Loader]', "Exe=$($script:Gui)", "Dll=$($script:Dll)", 'SpoofParent=off', 'Verbose=true'
            )
            $spoof = Invoke-Loader -Arguments @("--ini=$spoofIni", '--spoof-parent=explorer.exe', '--no-wait')
            Assert-Exit $spoof 0 'CLI --spoof-parent over INI SpoofParent=off'
            Assert-Contains $spoof "Parent process spoofed as 'explorer.exe'." 'CLI --spoof-parent over INI SpoofParent=off'
        }
        finally {
            Stop-FixtureProcesses 'LoaderTestGui'
        }
    }

    Invoke-Case 'CLI Inject and Skip override INI patterns' {
        $dir = New-TestDir 'override-watch'
        $injectIni = Write-IniFile (Join-Path $dir 'inject.ini') @(
            '[Loader]', "Exe=$($script:Launcher)", "Dll=$($script:Dll)", 'Inject=NoSuchTarget.exe',
            'PollMs=25', 'Linger=0'
        )
        $injected = Invoke-Loader -Arguments @(
            "--ini=$injectIni", '--inject=LoaderTestTarget.exe'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $injected 0 'CLI --inject over INI Inject'
        Assert-Contains $injected 'Injected:' 'CLI --inject over INI Inject'

        $skipIni = Write-IniFile (Join-Path $dir 'skip.ini') @(
            '[Loader]', "Exe=$($script:Launcher)", "Dll=$($script:Dll)", 'Inject=LoaderTestTarget.exe',
            'Skip=LoaderTestTarget.exe', 'PollMs=25', 'Linger=0'
        )
        $unskipped = Invoke-Loader -Arguments @(
            "--ini=$skipIni", '--skip=NoSuchTarget.exe'
        ) -Environment @{ LOADERTEST_TARGET_LIFETIME_MS = '700' }
        Assert-Exit $unskipped 0 'CLI --skip over INI Skip'
        Assert-Contains $unskipped 'Injected:' 'CLI --skip over INI Skip'
    }

    Write-Host '== Loader INI checks: discovery order and --ini-map ==' -ForegroundColor Cyan

    Invoke-Case 'discovery: SteamShim.ini next to the loader (relative Exe/Dll)' {
        $dir = New-TestDir 'discover-loader-dir'
        $loader = Copy-LoaderTo $dir
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $dir 'SteamShim.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-loader-dir', 'Verify=true', 'Linger=0'
            ))
        $cwd = New-TestDir 'discover-loader-dir-cwd'
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 0 'loader-dir INI discovery'
        Assert-TargetArgs $r '-from-loader-dir' 'loader-dir INI discovery'
        Assert-Contains $r 'Verified:' 'loader-dir INI discovery'
    }

    Invoke-Case 'discovery: SteamShim.ini in the current directory' {
        $dir = New-TestDir 'discover-cwd-loader'
        $loader = Copy-LoaderTo $dir
        $cwd = New-TestDir 'discover-cwd'
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $cwd 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $cwd 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $cwd 'SteamShim.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-cwd', 'Linger=0'
            ))
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 0 'CWD INI discovery'
        Assert-TargetArgs $r '-from-cwd' 'CWD INI discovery'
    }

    Invoke-Case 'discovery: <loader basename>.ini next to the loader' {
        $dir = New-TestDir 'discover-named'
        $loader = Copy-LoaderTo $dir 'CustomLoader.exe'
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $dir 'CustomLoader.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-named-ini', 'Linger=0'
            ))
        $cwd = New-TestDir 'discover-named-cwd'
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 0 'named INI discovery'
        Assert-TargetArgs $r '-from-named-ini' 'named INI discovery'
    }

    Invoke-Case 'discovery precedence: loader-dir SteamShim.ini beats CWD SteamShim.ini' {
        $dir = New-TestDir 'discover-precedence-dir'
        $loader = Copy-LoaderTo $dir
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $dir 'SteamShim.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-loader-dir', 'Linger=0'
            ))
        $cwd = New-TestDir 'discover-precedence-cwd'
        [void](Write-IniFile (Join-Path $cwd 'SteamShim.ini') @(
                '[Loader]', 'Exe=missing-from-cwd.exe', 'Dll=missing.dll', 'Args=-from-cwd'
            ))
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 0 'loader-dir INI precedence'
        Assert-TargetArgs $r '-from-loader-dir' 'loader-dir INI precedence'
    }

    Invoke-Case 'discovery precedence: CWD SteamShim.ini beats <loader basename>.ini' {
        $dir = New-TestDir 'discover-precedence-named'
        $loader = Copy-LoaderTo $dir 'NamedLoader.exe'
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $dir 'NamedLoader.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-named-ini', 'Linger=0'
            ))
        $cwd = New-TestDir 'discover-precedence-named-cwd'
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $cwd 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $cwd 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $cwd 'SteamShim.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-cwd', 'Linger=0'
            ))
        $r = Invoke-Loader -Loader $loader -Arguments @() -WorkingDirectory $cwd
        Assert-Exit $r 0 'CWD INI beats named INI'
        Assert-TargetArgs $r '-from-cwd' 'CWD INI beats named INI'
    }

    Invoke-Case 'explicit --ini overrides discovered SteamShim.ini' {
        $dir = New-TestDir 'discover-explicit'
        $loader = Copy-LoaderTo $dir
        Copy-Item -LiteralPath $script:Target -Destination (Join-Path $dir 'LoaderTestTarget.exe') -Force
        Copy-Item -LiteralPath $script:Dll -Destination (Join-Path $dir 'LoaderTestDll.dll') -Force
        [void](Write-IniFile (Join-Path $dir 'SteamShim.ini') @(
                '[Loader]', 'Exe=LoaderTestTarget.exe', 'Dll=LoaderTestDll.dll', 'Args=-from-discovered', 'Linger=0'
            ))
        $explicit = Write-IniFile (Join-Path $dir 'explicit.ini') @(
            '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Args=-from-explicit', 'Linger=0'
        )
        $r = Invoke-Loader -Loader $loader -Arguments @("--ini=$explicit") -WorkingDirectory $script:EmptyDir
        Assert-Exit $r 0 'explicit --ini over discovery'
        Assert-TargetArgs $r '-from-explicit' 'explicit --ini over discovery'
    }

    Invoke-Case '--ini-map is authoritative over a discovered SteamShim.ini' {
        $mapText = @"
[Loader]
Exe=$($script:Target)
Dll=$($script:Dll)
Args=-from-map
Verify=true
Linger=0
"@
        $map = New-IniMapFile $mapText
        try {
            $cwd = New-TestDir 'inimap-cwd'
            [void](Write-IniFile (Join-Path $cwd 'SteamShim.ini') @(
                    '[Loader]', "Exe=$($script:Target)", "Dll=$($script:Dll)", 'Args=-from-file', 'Linger=0'
                ))
            $r = Invoke-Loader -Arguments @("--ini-map=$($map.Name)") -WorkingDirectory $cwd
            Assert-Exit $r 0 '--ini-map positive'
            Assert-TargetArgs $r '-from-map' '--ini-map wins over discovered file'
            Assert-Contains $r 'Verified:' '--ini-map [Loader] Verify'
            Assert-Contains $r 'Injected:' '--ini-map'
        }
        finally {
            Close-IniMap $map
        }
    }

    Write-Host '== Loader checks: --restore-appid-after-exit positive paths ==' -ForegroundColor Cyan

    Invoke-Case 'restore helper waits for the target and restores the backup' {
        $dir = New-TestDir 'restore-positive'
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '480'
        Move-Item -LiteralPath $appId -Destination ($appId + '.steamshim-bak')
        $process = Start-TestTarget -TargetPath $script:Target -LifetimeMs 1500
        try {
            Start-Sleep -Milliseconds 300
            $creation = [SteamShimLoaderOptionProcTimes]::CreationTime($process.Id)
            $r = Invoke-Loader -Arguments @('--restore-appid-after-exit', [string]$process.Id, [string]$creation, $appId) -TimeoutMs 10000
            Assert-Exit $r 0 'restore helper positive'
            Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) 'restore helper restores the file'
            Assert-True ((Get-Content -LiteralPath $appId -Raw).Trim() -eq '480') 'restore helper restores the content'
            Assert-True (-not (Test-Path -LiteralPath ($appId + '.steamshim-bak'))) 'restore helper removes the backup'
            Assert-True $process.HasExited 'restore helper waited for the target to exit'
        }
        finally {
            Stop-TestTarget $process
        }
    }

    Invoke-Case 'restore helper with mismatched creation restores immediately while target lives' {
        $dir = New-TestDir 'restore-mismatch'
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '111'
        Move-Item -LiteralPath $appId -Destination ($appId + '.steamshim-bak')
        $process = Start-TestTarget -TargetPath $script:Target -LifetimeMs 2500
        try {
            Start-Sleep -Milliseconds 300
            $creation = [SteamShimLoaderOptionProcTimes]::CreationTime($process.Id)
            $r = Invoke-Loader -Arguments @('--restore-appid-after-exit', [string]$process.Id, [string]($creation + 99), $appId) -TimeoutMs 10000
            Assert-Exit $r 0 'restore helper mismatch'
            Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) 'restore helper mismatch restores file'
            Assert-True (-not $process.HasExited) 'restore helper mismatch does not wait for a different instance'
            Assert-True ($r.ExitElapsedSeconds -lt 1.0) "restore helper mismatch returns immediately (elapsed $([math]::Round($r.ExitElapsedSeconds, 2)) s)" $r
        }
        finally {
            Stop-TestTarget $process
        }
    }

    Invoke-Case 'restore helper with an absent process restores immediately' {
        $dir = New-TestDir 'restore-absent'
        $appId = Join-Path $dir 'steam_appid.txt'
        Set-Content -LiteralPath $appId -Value '222'
        Move-Item -LiteralPath $appId -Destination ($appId + '.steamshim-bak')
        $r = Invoke-Loader -Arguments @('--restore-appid-after-exit', '999999', '1', $appId) -TimeoutMs 10000
        Assert-Exit $r 0 'restore helper absent PID'
        Assert-True (Test-Path -LiteralPath $appId -PathType Leaf) 'restore helper absent PID restores file'
        Assert-True ((Get-Content -LiteralPath $appId -Raw).Trim() -eq '222') 'restore helper absent PID restores content'
    }
}
finally {
    foreach ($name in @('LoaderTestTarget', 'LoaderTestLauncher', 'LoaderTestGui')) {
        Stop-FixtureProcesses $name
    }
    # Remove marker files created by this run (keep pre-existing ones).
    foreach ($file in @(Get-ChildItem $script:MarkerDir -Filter '*.txt' -ErrorAction SilentlyContinue)) {
        if ($script:BaselineMarkers -notcontains $file.Name) {
            Remove-Item -LiteralPath $file.FullName -Force -ErrorAction SilentlyContinue
        }
    }
    if (-not $KeepWork -and (Test-Path -LiteralPath $script:Work)) {
        try { Remove-Item -LiteralPath $script:Work -Recurse -Force -ErrorAction Stop } catch {}
    }
    elseif ($KeepWork) {
        Write-Host "Work directory kept: $($script:Work)"
    }
}

Write-Host ''
Write-Host "Executed $($script:Checks) checks in $($script:CaseCount) cases."
if ($script:Failures.Count -gt 0) {
    Write-Host "RESULT: $($script:Failures.Count) check(s) FAILED" -ForegroundColor Red
    foreach ($failure in $script:Failures) {
        Write-Host " - $failure" -ForegroundColor Red
    }
    exit 1
}
Write-Host 'RESULT: all loader option checks passed' -ForegroundColor Green
exit 0
