# End-to-end checks for SteamShim.Loader.
# Publishes the loader (x64/x86) plus test targets, assembles artifacts/loader-dist
# and runs injection scenarios. Exit code 0 = all scenarios passed.

param(
    [string]$Configuration = "Release",
    [string]$Tfm = "net11.0",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$binMan = Join-Path $repo "artifacts\managed\bin"
$dist = Join-Path $repo "artifacts\loader-dist"
$distTests64 = Join-Path $dist "tests\x64"
$distTests86 = Join-Path $dist "tests\x86"
$distTestsIni = Join-Path $dist "tests\ini"
$markerDir = Join-Path $env:TEMP "SteamShim.Loader.Tests"

# NativeAOT link environment: locate the classic VC.Tools component via vswhere; if
# it is not registered (e.g. MSVC from a VS Insiders instance), the environment is
# assembled manually from the MSVC instance found + the Windows SDK.
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$hasClassicVc = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
if (-not $hasClassicVc) {
    $msvcLink = & $vswhere -latest -prerelease -products * -find 'VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe' |
        Sort-Object -Descending | Select-Object -First 1
    if (-not $msvcLink) { throw 'No MSVC (link.exe) found - please install the C++ workload.' }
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
    if ($script:MsvcRoot) {
        $arch = if ($Rid -eq 'win-x86') { 'x86' } else { 'x64' }
        $env:PATH = "$($script:MsvcRoot)\bin\Hostx64\x64;$env:PATH"
        $env:LIB = "$($script:MsvcRoot)\lib\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\ucrt\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\um\$arch"
        $env:INCLUDE = "$($script:MsvcRoot)\include;$($script:SdkRoot)\Include\$($script:SdkVer)\ucrt;$($script:SdkRoot)\Include\$($script:SdkVer)\um;$($script:SdkRoot)\Include\$($script:SdkVer)\shared;$($script:SdkRoot)\Include\$($script:SdkVer)\winrt;$($script:SdkRoot)\Include\$($script:SdkVer)\cppwinrt"
        Invoke-Dotnet @('publish', (Join-Path $repo $Project), '-c', $Configuration, '-r', $Rid, '-p:IlcUseEnvironmentalTools=true')
    }
    else {
        Invoke-Dotnet @('publish', (Join-Path $repo $Project), '-c', $Configuration, '-r', $Rid)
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
    Publish-Aot 'tests\SteamShim.Loader.Tests\AttributeRepro' 'win-x64'
}

function Get-PubDir([string]$ProjectName, [string]$Rid) {
    Join-Path $binMan "$ProjectName\$Configuration\$Tfm\$Rid\publish"
}

New-Item -ItemType Directory -Force -Path $dist, $distTests64, $distTests86, $distTestsIni | Out-Null

Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x86') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.x86.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x64') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x64') 'LoaderTestTarget.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestLauncher' 'win-x64') 'LoaderTestLauncher.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestGui' 'win-x64') 'LoaderTestGui.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestDll' 'win-x64') 'LoaderTestDll.dll') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x86') 'LoaderTestTarget.exe') $distTests86 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestDll' 'win-x86') 'LoaderTestDll.dll') $distTests86 -Force

# INI scenario: loader + target + DLL + SteamShim.ini in one folder.
Copy-Item (Join-Path $dist 'SteamShim.Loader.exe') $distTestsIni -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsIni -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsIni -Force
@"
[Main]
RealAppId=480

[Loader]
Exe=LoaderTestTarget.exe
Dll=LoaderTestDll.dll
Verify=true
Linger=1
"@ | Set-Content (Join-Path $distTestsIni 'SteamShim.ini') -Encoding UTF8

$loader = Join-Path $dist 'SteamShim.Loader.exe'
$loader86 = Join-Path $dist 'SteamShim.Loader.x86.exe'
$script:Failed = 0

function Reset-Markers {
    if (Test-Path $markerDir) { Remove-Item $markerDir -Recurse -Force }
    New-Item -ItemType Directory -Path $markerDir | Out-Null
}

function Invoke-Scenario {
    param(
        [string]$Name,
        [scriptblock]$Body,
        [string[]]$ExpectInOutput = @(),
        [string[]]$ExpectMarkers = @(),
        [int]$MinInjects = 0,
        [int]$MaxInjects = -1,
        [int]$ExpectExitCode = 0
    )
    Reset-Markers
    Write-Host ""
    Write-Host "== Scenario: $Name ==" -ForegroundColor Cyan
    $out = (& $Body 2>&1 | Out-String)
    $exit = $LASTEXITCODE
    Write-Host $out.TrimEnd()
    $ok = $true
    foreach ($e in $ExpectInOutput) {
        if ($out -notmatch [regex]::Escape($e)) {
            Write-Host "  FAIL: output does not contain '$e'" -ForegroundColor Red
            $ok = $false
        }
    }
    foreach ($m in $ExpectMarkers) {
        if (-not (Get-ChildItem $markerDir -Filter $m -ErrorAction SilentlyContinue)) {
            Write-Host "  FAIL: missing marker '$m'" -ForegroundColor Red
            $ok = $false
        }
    }
    $n = ([regex]::Matches($out, 'Injected')).Count
    if ($MinInjects -gt 0 -and $n -lt $MinInjects) {
        Write-Host "  FAIL: only $n injection(s), expected >= $MinInjects" -ForegroundColor Red
        $ok = $false
    }
    if ($MaxInjects -ge 0 -and $n -gt $MaxInjects) {
        Write-Host "  FAIL: $n injection(s), expected <= $MaxInjects" -ForegroundColor Red
        $ok = $false
    }
    if ($exit -ne $ExpectExitCode) {
        Write-Host "  FAIL: exit code $exit (expected $ExpectExitCode)" -ForegroundColor Red
        $ok = $false
    }
    if ($ok) { Write-Host "  PASS" -ForegroundColor Green } else { $script:Failed++ }
}

# Up-front single check (no scenario body with the loader): the parent-spoofing
# attribute list must work on this machine, otherwise scenario J cannot pass.
# Mode 3 = explorer.exe as parent, CREATE_SUSPENDED.
Invoke-Scenario 'AttributeRepro: parent attribute list (mode 3)' {
    & (Join-Path (Get-PubDir 'AttributeRepro' 'win-x64') 'AttributeRepro.exe') 3
} -ExpectInOutput @('CreateProcessW ok=True')

# A: direct start (x64), verification enabled
Invoke-Scenario 'A: direct start (x64) with --verify' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify'
} -ExpectInOutput @('Injected:', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# B: launcher -> game, inject ONLY into the named target
Invoke-Scenario 'B: launcher with --inject target (poll watch)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('Launcher started', 'Injection target detected', 'Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# C: same chain in --debug mode (earliest possible injection)
Invoke-Scenario 'C: launcher with --inject target in --debug mode' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--debug' '--verbose'
} -ExpectInOutput @('Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# D: x86 target started by the x64 loader (delegation to SteamShim.Loader.x86.exe)
Invoke-Scenario 'D: x86 target via x64 loader (bitness delegation)' {
    & $loader "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('delegating the entire launch to SteamShim.Loader.x86.exe', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# E: x86 loader directly on an x86 target
Invoke-Scenario 'E: x86 loader directly on an x86 target' {
    & $loader86 "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# F/G/H: alternative injection methods on a direct start
Invoke-Scenario 'F: --method nt (NtCreateThreadEx)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify' '--method=nt'
} -ExpectInOutput @('via NtCreateThreadEx', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

Invoke-Scenario 'G: --method apc (QueueUserAPC)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify' '--method=apc'
} -ExpectInOutput @('via QueueUserAPC', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

Invoke-Scenario 'H: --method hijack (thread context hijack)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify' '--method=hijack'
} -ExpectInOutput @('via Thread-Hijack', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# I: zero-argument start driven by SteamShim.ini ([Loader] section)
Invoke-Scenario 'I: zero-args start via SteamShim.ini' {
    Push-Location $distTestsIni
    try { & (Join-Path $distTestsIni 'SteamShim.Loader.exe') }
    finally { Pop-Location }
} -ExpectInOutput @('Injected:', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# J: GUI target (WinExe) - default parent spoofing must kick in (GUI subsystem)
Invoke-Scenario 'J: GUI target with default parent spoofing' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestGui.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verbose'
} -ExpectInOutput @('Parent process spoofed as') -ExpectMarkers @('gui_*.txt')

Write-Host ""
if ($script:Failed -gt 0) {
    Write-Host "RESULT: $script:Failed scenario(s) FAILED" -ForegroundColor Red
    exit 1
}
Write-Host "RESULT: all scenarios passed" -ForegroundColor Green
exit 0
