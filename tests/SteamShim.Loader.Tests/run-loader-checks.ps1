# End-to-end checks for SteamShim.Loader.
# Publishes the loader (x64/x86) plus test targets, assembles artifacts/loader-dist
# and runs injection scenarios. Exit code 0 = all scenarios passed.
# Run this suite NON-ELEVATED: an elevated loader correctly refuses the
# user-writable artifacts/loader-dist fixtures. The elevated scenarios
# simulate an elevated token through STEAMSHIM_LOADER_TEST_ELEVATED=1 instead.
# The shim-sidecar scenarios also set STEAMSHIM_LOADER_TEST_TRUSTED_USER=1 so
# a private user-owned fixture directory can stand in for an
# administrator-owned one while elevation is simulated (never honored by a
# real elevated token).
# The suite enables the loader's test-only hooks explicitly through
# STEAMSHIM_LOADER_TEST_MODE=1; without it every hook is inert.

param(
    [string]$Configuration = "Release",
    [string]$Tfm = "net11.0",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$binMan = Join-Path $repo "artifacts\managed\bin"
. (Join-Path $repo 'build\BuildSupport.ps1')
. (Join-Path $repo 'tests\Shared\IniMapTestSupport.ps1')
$dist = Join-Path $repo "artifacts\loader-dist"
$distTests64 = Join-Path $dist "tests\x64"
$distTests86 = Join-Path $dist "tests\x86"
$distTestsIni = Join-Path $dist "tests\ini"
$distTestsSleep = Join-Path $dist "tests\siblingtimeout"
$distTestsW = Join-Path $dist "tests\workdir"
$distTestsW2 = Join-Path $dist "tests\workdir2"
$distTestsIni86 = Join-Path $dist "tests\ini86"
$distTestsAttach = Join-Path $dist "tests\attach"
$distTestsAppId = Join-Path $dist "tests\attachappid"
$distTestsChildDir = Join-Path $dist "tests\childdir"
$distTestsChildOther = Join-Path $dist "tests\childother"
$distTestsMissingSib = Join-Path $dist "tests\missingsib"
$distTestsRecover = Join-Path $dist "tests\recover"
$distTestsDecoy = Join-Path $dist "tests\decoy"
$distTestsFakeShim = Join-Path $dist "tests\fakeshim"
$distTestsHiddenMap = Join-Path $dist "tests\hiddenmap"
$distTestsHiddenSibling = Join-Path $dist "tests\hiddensibling"
$distTestsNoLog = Join-Path $dist "tests\nolog"
$distTestsSidecarHide = Join-Path $dist "tests\sidecarhide"
$distTestsLoaderIni = Join-Path $dist "tests\loaderini"
$markerDir = Join-Path $env:TEMP "SteamShim.Loader.Tests"
# Elevated scenarios: a trusted configuration file the unprivileged test
# user can read but not modify ( win.ini / hosts are owned by SYSTEM /
# Administrators, ACL read-only for Users ).
$trustedSystemIni = Join-Path $env:WINDIR "win.ini"
if (-not (Test-Path $trustedSystemIni)) {
    $trustedSystemIni = Join-Path $env:WINDIR "System32\drivers\etc\hosts"
}

Initialize-NativeAotEnvironment

# The loader's test-only environment hooks ( elevation simulation, forced APC
# thread / classic path, loader-lock timeout override, ... ) are inert unless
# this explicit mode is inherited by the loader process. The suite must run
# NON-ELEVATED: a real elevated loader never honors these hooks.
$env:STEAMSHIM_LOADER_TEST_MODE = '1'

function Publish-Aot([string]$Project, [string]$Rid) {
    [void](Invoke-NativeAotPublish -RepositoryRoot $repo -Project $Project -Rid $Rid -Configuration $Configuration)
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
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestSleep' 'win-x64'
}

function Get-PubDir([string]$ProjectName, [string]$Rid) {
    Join-Path $binMan "$ProjectName\$Configuration\$Tfm\$Rid\publish"
}

New-Item -ItemType Directory -Force -Path $dist, $distTests64, $distTests86, $distTestsIni, (Join-Path $distTestsSleep 'x86'), $distTestsW, $distTestsW2, $distTestsIni86, $distTestsAttach, $distTestsAppId, $distTestsChildDir, $distTestsChildOther, (Join-Path $distTestsMissingSib 'x86'), $distTestsRecover, $distTestsDecoy, $distTestsFakeShim, $distTestsHiddenMap, $distTestsHiddenSibling, $distTestsNoLog, $distTestsSidecarHide, $distTestsLoaderIni, (Join-Path $distTestsLoaderIni 'shim') | Out-Null

Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x86') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.x86.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x64') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x64') 'LoaderTestTarget.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestLauncher' 'win-x64') 'LoaderTestLauncher.exe') $distTests64 -Force
Copy-Item (Join-Path $distTests64 'LoaderTestLauncher.exe') $distTestsChildDir -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsChildOther -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestGui' 'win-x64') 'LoaderTestGui.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestDll' 'win-x64') 'LoaderTestDll.dll') $distTests64 -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTests64 'LoaderTestDll2.dll') -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsNoLog -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsNoLog -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x86') 'LoaderTestTarget.exe') $distTests86 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestDll' 'win-x86') 'LoaderTestDll.dll') $distTests86 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestSleep' 'win-x64') 'LoaderTestSleep.exe') (Join-Path $distTestsSleep 'x86\SteamShim.Loader.exe') -Force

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

# Sibling-timeout scenario: a fake x86 sibling ( sleeps, injects nothing ) in
# the x86\ subfolder - the watch path delegates the x86 child to it and must
# TERMINATE it after the 30 s timeout instead of leaving it running.
Copy-Item (Join-Path $dist 'SteamShim.Loader.exe') $distTestsSleep -Force
Copy-Item (Join-Path $distTests64 'LoaderTestLauncher.exe') $distTestsSleep -Force
Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $distTestsSleep -Force

# --workdir scenarios ( L7 ): W holds the DLL ( workDir resolution wins ),
# W2 stays EMPTY ( the DLL must then come from the folder of the started exe ).
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsW -Force

# Bitness-delegation-with-INI scenario ( L8 ): the x64 loader delegates the
# ENTIRE launch of the x86 target to the x86 sibling and passes the actually
# read --ini path along. The config file is named after the X64 loader
# ( SteamShim.Loader.ini ) - neither the sibling's own name candidates nor a
# SteamShim.ini in its folder/CWD match, so ONLY an --ini hand-over makes the
# INI-only key Verify=true reach the sibling ( it logs 'Verified:' ).
Remove-Item (Join-Path $distTestsIni86 'SteamShim.ini') -ErrorAction SilentlyContinue
Copy-Item (Join-Path $dist 'SteamShim.Loader.exe') $distTestsIni86 -Force
Copy-Item (Join-Path $dist 'SteamShim.Loader.x86.exe') (Join-Path $distTestsIni86 'SteamShim.Loader.x86.exe') -Force
Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $distTestsIni86 -Force
Copy-Item (Join-Path $distTests86 'LoaderTestDll.dll') $distTestsIni86 -Force
@"
[Loader]
Exe=LoaderTestTarget.exe
Dll=LoaderTestDll.dll
Verify=true
Linger=1
"@ | Set-Content (Join-Path $distTestsIni86 'SteamShim.Loader.ini') -Encoding UTF8

# --attach scenarios: a NOT-A-PE 'DLL' ( deterministic LoadLibraryW failure )
# and a folder with a steam_appid.txt for the RemoveSteamAppId defense.
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsAttach -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsAttach -Force
Set-Content (Join-Path $distTestsAttach 'NotAPe.dll') 'this is not a PE image'

# an x86-only layout. The x86 loader sits in an x86\ subfolder while
# the x64 sibling one level up is MISSING; resolving "the sibling" must never
# yield the running executable itself.
Copy-Item (Join-Path $dist 'SteamShim.Loader.x86.exe') (Join-Path $distTestsMissingSib 'x86\SteamShim.Loader.exe') -Force

# crash-recovery directory for a leftover steam_appid.txt backup.
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsRecover -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsRecover -Force

# invalid file whose base name equals the debugged root executable -
# the module list contains that name from the main EXE, which must not count as
# a successfully injected module.
Set-Content (Join-Path $distTestsDecoy 'LoaderTestTarget.exe') 'this is not a PE image'

# x86 DLL named SteamShim.dll without the required SteamShim_Attach
# export - the required bootstrap must fail.
Copy-Item (Join-Path $distTests86 'LoaderTestDll.dll') (Join-Path $distTestsFakeShim 'SteamShim.dll') -Force
Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $distTestsFakeShim -Force

# x64 fake SteamShim.dll that consumes the per-process HideModule
# mapping only after 2.1 s ( beyond the old 2 s release timeout ).
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTestsHiddenMap 'SteamShim.dll') -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsHiddenMap -Force

# cross-bitness sibling + HideModule + --verify. The x86 fake
# SteamShim.dll's LoaderTestHideModule bootstrap removes the module from the
# PEB loader lists ( the same effect as the real shim's HideModule cloak ); the
# adjacent SteamShim.ini opts in. The x64 loader attaches to the x86 target and
# delegates to the x86 sibling.
Copy-Item (Join-Path $distTests64 'LoaderTestLauncher.exe') $distTestsHiddenSibling -Force
Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $distTestsHiddenSibling -Force
Copy-Item (Join-Path $distTests86 'LoaderTestDll.dll') (Join-Path $distTestsHiddenSibling 'SteamShim.dll') -Force
@"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8

# sidecar-only HideModule: NO loader INI and no map exist, only the
# SteamShim.ini next to the injected SteamShim.dll enables [Misc] HideModule.
# The effective decision must detach the loader after a direct launch.
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsSidecarHide -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTestsSidecarHide 'SteamShim.dll') -Force
@"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsSidecarHide 'SteamShim.ini') -Encoding UTF8

# loader-INI-only HideModule: the loader's own SteamShim.Loader.ini says
# HideModule=true while the shim sidecar next to the injected SteamShim.dll
# ( in the shim subfolder ) says HideModule=false. The sidecar is authoritative
# for the shim and therefore for the early cloak and the auto-detach.
Copy-Item (Join-Path $dist 'SteamShim.Loader.exe') $distTestsLoaderIni -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsLoaderIni -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTestsLoaderIni 'shim\SteamShim.dll') -Force
@"
[Misc]
HideModule=false
"@ | Set-Content (Join-Path $distTestsLoaderIni 'shim\SteamShim.ini') -Encoding UTF8
@"
[Misc]
HideModule=true

[Loader]
Exe=LoaderTestTarget.exe
Dll=shim\SteamShim.dll
Bootstrap=LoaderTestBootstrap
Method=loadlib
Verify=true
Linger=1
"@ | Set-Content (Join-Path $distTestsLoaderIni 'SteamShim.Loader.ini') -Encoding UTF8

Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsAppId -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsAppId -Force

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
        [string[]]$ExpectAbsentInOutput = @(),
        [string[]]$ExpectAbsentMarkers = @(),
        [int]$MinInjects = 0,
        [int]$MaxInjects = -1,
        [int]$ExpectExitCode = 0,
        [double]$MaxSeconds = 0
    )
    Reset-Markers
    Write-Host ""
    Write-Host "== Scenario: $Name ==" -ForegroundColor Cyan
    $scenarioWatch = [Diagnostics.Stopwatch]::StartNew()
    $out = (& $Body 2>&1 | Out-String)
    $scenarioWatch.Stop()
    $exit = $LASTEXITCODE
    Write-Host $out.TrimEnd()
    $ok = $true
    foreach ($e in $ExpectInOutput) {
        if ($out -notmatch [regex]::Escape($e)) {
            Write-Host "  FAIL: output does not contain '$e'" -ForegroundColor Red
            $ok = $false
        }
    }
    foreach ($e in $ExpectAbsentInOutput) {
        if ($out -match [regex]::Escape($e)) {
            Write-Host "  FAIL: output unexpectedly contains '$e'" -ForegroundColor Red
            $ok = $false
        }
    }
    foreach ($m in $ExpectMarkers) {
        if (-not (Get-ChildItem $markerDir -Filter $m -ErrorAction SilentlyContinue)) {
            Write-Host "  FAIL: missing marker '$m'" -ForegroundColor Red
            $ok = $false
        }
    }
    foreach ($m in $ExpectAbsentMarkers) {
        if (Get-ChildItem $markerDir -Filter $m -ErrorAction SilentlyContinue) {
            Write-Host "  FAIL: unexpected marker '$m'" -ForegroundColor Red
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
    if ($MaxSeconds -gt 0 -and $scenarioWatch.Elapsed.TotalSeconds -gt $MaxSeconds) {
        Write-Host "  FAIL: elapsed $([math]::Round($scenarioWatch.Elapsed.TotalSeconds, 2)) s (expected <= $MaxSeconds s)" -ForegroundColor Red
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

# A-map: launcher-managed configuration transport. The complete INI lives in
# a named memory mapping instead of SteamShim.ini. The marker must show the
# arguments from that mapping and the readiness flag must be set by the loader.
$mapText = @"
[Main]
RealAppId=480

[Loader]
Exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')
Dll=$(Join-Path $distTests64 'LoaderTestDll.dll')
Args=-map-args
Verify=true
Linger=1
"@
$mapPayload = [Text.Encoding]::UTF8.GetBytes($mapText)
$mapCapacity = 8 + $mapPayload.Length
$mapName = 'Local\SteamShim.LoaderTests.' + [Guid]::NewGuid().ToString('N')
$mapFile = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew(
    $mapName,
    $mapCapacity
)
$mapView = $mapFile.CreateViewAccessor(
    0,
    $mapCapacity,
    [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite
)
$mapHeader = [byte[]]::new(8)
[BitConverter]::GetBytes([int]$mapPayload.Length).CopyTo($mapHeader, 0)
$mapView.WriteArray(0, $mapHeader, 0, 8)
$mapView.WriteArray(8, $mapPayload, 0, $mapPayload.Length)
$mapView.Flush()
try {
    Invoke-Scenario 'A-map: named in-memory configuration' {
        & $loader "--ini-map=$mapName"
    } -ExpectInOutput @('Injected:', 'Verified:', "args='-map-args'") -ExpectMarkers @('target_*.txt') -MaxInjects 1
    if ($mapView.ReadByte(4) -ne 1) {
        Write-Host '  FAIL: the loader did not mark the configuration mapping ready' -ForegroundColor Red
        $script:Failed++
    }
} finally {
    $mapView.Dispose()
    $mapFile.Dispose()
}

# A-map-x86: the x64 loader delegates the launch to the x86 sibling. The map
# name travels through the original command line, so the sibling sees the same
# Args/Verify values without any INI file.
$map86Text = @"
[Main]
RealAppId=480

[Loader]
Args=-map-x86-args
Verify=true
Linger=1
"@
$map86Payload = [Text.Encoding]::UTF8.GetBytes($map86Text)
$map86Capacity = 8 + $map86Payload.Length
$map86Name = 'Local\SteamShim.LoaderTests.' + [Guid]::NewGuid().ToString('N')
$map86File = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew(
    $map86Name,
    $map86Capacity
)
$map86View = $map86File.CreateViewAccessor(
    0,
    $map86Capacity,
    [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite
)
$map86Header = [byte[]]::new(8)
[BitConverter]::GetBytes([int]$map86Payload.Length).CopyTo($map86Header, 0)
$map86View.WriteArray(0, $map86Header, 0, 8)
$map86View.WriteArray(8, $map86Payload, 0, $map86Payload.Length)
$map86View.Flush()
try {
    Invoke-Scenario 'A-map-x86: delegated x86 launch reads the same map' {
        & $loader "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" "--ini-map=$map86Name" '--verify'
    } -ExpectInOutput @('delegating the entire launch to SteamShim.Loader.x86.exe', 'Injected:', 'Verified:', "args='-map-x86-args'") -ExpectMarkers @('target_*.txt') -MaxInjects 1
} finally {
    $map86View.Dispose()
    $map86File.Dispose()
}

# B: launcher -> game, inject ONLY into the named target
Invoke-Scenario 'B: launcher with --inject target (poll watch)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('Launcher started', 'Injection target detected', 'Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# B2: path pattern ( relative tail ) reaches child processes in watch mode too.
Invoke-Scenario 'B2: watch path pattern hits child process' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=tests\x64\LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('Launcher started', 'Injection target detected', 'Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# B3: child launched in a different folder: its steam_appid.txt must be
# guarded before injection and restored after all processes exited.
Invoke-Scenario 'B3: child in another folder gets the steam_appid guard' {
    Set-Content (Join-Path $distTestsChildOther 'steam_appid.txt') '480'
    & $loader "--exe=$(Join-Path $distTestsChildDir 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' "--args=$distTestsChildOther" '--linger=1' '--verbose'
    Write-Output "child-appid-restored=$(Test-Path (Join-Path $distTestsChildOther 'steam_appid.txt'))"
    Write-Output "child-backup-gone=$(-not (Test-Path (Join-Path $distTestsChildOther 'steam_appid.txt.steamshim-bak')))"
} -ExpectInOutput @('Injected:', 'child-appid-restored=True', 'child-backup-gone=True') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# C: same chain in --debug mode (earliest possible injection)
Invoke-Scenario 'C: launcher with --inject target in --debug mode' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--debug' '--verbose'
} -ExpectInOutput @('Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# C2: absolute path pattern reaches a child in --debug mode ( the debug loop
# resolves the child's image path instead of matching only its file name ).
Invoke-Scenario 'C2-path: debug absolute path pattern hits child process' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" "--inject=$(Join-Path $distTests64 'LoaderTestTarget.exe')" '--debug' '--verbose'
} -ExpectInOutput @('Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# D: x86 target started by the x64 loader (delegation to SteamShim.Loader.x86.exe)
Invoke-Scenario 'D: x86 target via x64 loader (bitness delegation)' {
    & $loader "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('delegating the entire launch to SteamShim.Loader.x86.exe', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# E: x86 loader directly on an x86 target
Invoke-Scenario 'E: x86 loader directly on an x86 target' {
    & $loader86 "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# E3: x86 custom bootstrap export must be cdecl ( LoaderTestBootstrap is
# explicitly declared cdecl and is called through the loader's x86 bridge ).
Invoke-Scenario 'E3: x86 custom cdecl bootstrap executes' {
    & $loader86 "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--bootstrap=LoaderTestBootstrap' '--verify' '--linger=1'
} -ExpectInOutput @('Bootstrap: ''LoaderTestBootstrap'' executed', 'Injected:', 'Verified:') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1

# E2: x86 hijack - the x86 stub saves XMM0-7 + the x87 control word around the
# call and releases stub + path block via the completion flag afterwards.
Invoke-Scenario 'E2: x86 loader, --method=hijack (XMM/x87-saving stub)' {
    & $loader86 "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--method=hijack' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('via Thread-Hijack', 'Verified:', 'Hijack DLL path block was released') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# F/G/H: alternative injection methods on a direct start
Invoke-Scenario 'F: --method nt (NtCreateThreadEx)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify' '--method=nt'
} -ExpectInOutput @('via NtCreateThreadEx', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

Invoke-Scenario 'G: --method apc (QueueUserAPC)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--linger=1' '--verify' '--method=apc' '--verbose'
} -ExpectInOutput @('via QueueUserAPC', 'Verified:', 'APC wait stub and completion flag were released after execution.') -ExpectMarkers @('target_*.txt') -MaxInjects 1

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

# K: --skip in the WATCH path: pattern LoaderTest*.exe matches the started
# launcher (direct root injection), the child LoaderTestTarget.exe matches the
# pattern too but is on the skip list - the skip decision is traced POSITIVELY
# ('Skip target detected') and no watch injection may happen. ( A pattern like
# *.exe would drag unrelated system processes into the run. )
Invoke-Scenario 'K: --skip is honored in the watch path' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTest*.exe' '--skip=LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('Target started:', 'Injected:', "Skip target detected: 'LoaderTestTarget.exe'") -ExpectAbsentInOutput @('Injection target detected') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MinInjects 1 -MaxInjects 1

# K2: --skip on the STARTED exe suppresses the direct root injection: the
# skip list wins over the inject pattern, nothing is injected at all ( the
# target still runs and the watched exit path is taken ).
Invoke-Scenario 'K2: --skip on the started exe suppresses the direct root injection' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--skip=LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('matches the skip list', 'All processes exited') -ExpectAbsentInOutput @('Injected:', 'Injection target detected') -ExpectMarkers @('target_*.txt') -MaxInjects 0

# L: --no-wait + watch pattern that does NOT match the started exe: nothing would
# be injected before the loader exits - must be rejected with exit code 2.
Invoke-Scenario 'L: --no-wait + --inject (pattern misses the started exe) is rejected' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=SomeOtherGame.exe' '--no-wait'
} -ExpectInOutput @('--no-wait') -ExpectExitCode 2

# L2: --no-wait + --debug: the debug loop would never run - rejected with exit 2.
Invoke-Scenario 'L2: --no-wait + --debug is rejected' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--no-wait'
} -ExpectInOutput @('--no-wait', '--debug') -ExpectExitCode 2

# M: mixed DLL list (x64 + x86 DLL): the wrong bitness is FILTERED OUT with a
# log hint instead of being fatal; the matching DLL is injected.
Invoke-Scenario 'M: mixed x64/x86 DLL list - wrong bitness filtered, not fatal' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll');$(Join-Path $distTests86 'LoaderTestDll.dll')" '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('bitness mismatch', 'Injected:', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# N: '--args=<text>' inline form: the value after '=' is the game command line
# verbatim ( previously the inline value was silently dropped ).
Invoke-Scenario 'N: --args= inline value reaches the game' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--args=-hello world' '--linger=1'
} -ExpectInOutput @("args='-hello|world'") -ExpectMarkers @('target_*.txt')

# C2: --debug with --method=nt: the debug loop honors the configured method
# ( previously it always used CreateRemoteThread ).
Invoke-Scenario 'C2: --debug with --method=nt' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=nt' '--linger=1'
} -ExpectInOutput @('via NtCreateThreadEx', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# C3: --debug with --method=apc ( special user APC on the stopped event thread,
# completion checked via the module list ).
Invoke-Scenario 'C3: --debug with --method=apc' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=apc' '--linger=1'
} -ExpectInOutput @('via QueueUserAPC (debug loop)', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# C4: --debug with --method=hijack ( context hijack of the stopped event thread;
# the completion flag releases stub + path block in the target afterwards ).
Invoke-Scenario 'C4: --debug with --method=hijack' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=hijack' '--linger=1' '--verbose'
} -ExpectInOutput @('via Thread-Hijack (debug loop)', 'Hijack DLL path block was released') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# Debug auto fallback with a forced APC stage failure: the shared DLL path
# block must stay intact for the hijack stage. The hijack stub reads the path
# and loads the DLL; a block released by the failed APC stage would crash the
# target or lose the load. The auto chain is first forced through the two
# earlier stages so the APC stage is actually reached.
Invoke-Scenario 'debug auto falls back to hijack after a failed APC stub build' {
    $previous = $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES
    $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = 'loadlib,nt,apc-stub'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=auto' '--bootstrap=LoaderTestBootstrap' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
    }
    finally {
        if ($null -eq $previous) { Remove-Item Env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = $previous }
    }
    $loaderExit
} -ExpectInOutput @('APC completion stub could not be prepared: test-only stage failure', 'trying hijack as fallback', 'via Thread-Hijack (debug loop)', 'Hijack DLL path block was released', "Bootstrap: 'LoaderTestBootstrap' executed", 'Injected:') -ExpectAbsentInOutput @('Releasing the DLL path block') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 30

Invoke-Scenario 'debug auto falls back to hijack after a failed APC queue' {
    $previous = $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES
    $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = 'loadlib,nt,apc-queue'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=auto' '--bootstrap=LoaderTestBootstrap' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
    }
    finally {
        if ($null -eq $previous) { Remove-Item Env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = $previous }
    }
    $loaderExit
} -ExpectInOutput @('QueueUserAPC failed: test-only stage failure', 'trying hijack as fallback', 'via Thread-Hijack (debug loop)', 'Hijack DLL path block was released', "Bootstrap: 'LoaderTestBootstrap' executed", 'Injected:') -ExpectAbsentInOutput @('Releasing the DLL path block') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 30

# Fixed --method=apc with a forced APC stage failure: nothing else owns the
# shared path block, so the chain end releases it exactly once. A second
# release would make VirtualFreeEx fail and log the release warning.
Invoke-Scenario 'debug fixed apc releases the path block once after a failed stub build' {
    $previous = $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES
    $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = 'apc-stub'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=apc' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
    }
    finally {
        if ($null -eq $previous) { Remove-Item Env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = $previous }
    }
    $loaderExit
} -ExpectInOutput @('APC completion stub could not be prepared: test-only stage failure', 'failed:', 'Debug path: released the DLL path block') -ExpectAbsentInOutput @('Injected:', 'Releasing the DLL path block') -MaxInjects 0 -ExpectExitCode 4 -MaxSeconds 25

Invoke-Scenario 'debug fixed apc releases the path block once after a failed queue' {
    $previous = $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES
    $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = 'apc-queue'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=apc' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
    }
    finally {
        if ($null -eq $previous) { Remove-Item Env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = $previous }
    }
    $loaderExit
} -ExpectInOutput @('QueueUserAPC failed: test-only stage failure', 'failed:', 'Debug path: released the DLL path block') -ExpectAbsentInOutput @('Injected:', 'Releasing the DLL path block') -MaxInjects 0 -ExpectExitCode 4 -MaxSeconds 25

# The debug stage-failure hook is inert without the explicit test mode: the
# auto chain still injects through its first stage even though the variable is
# set in the environment.
Invoke-Scenario 'debug stage-failure hook is inert without the explicit test mode' {
    $previousMode = $env:STEAMSHIM_LOADER_TEST_MODE
    $previous = $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES
    Remove-Item Env:STEAMSHIM_LOADER_TEST_MODE -ErrorAction SilentlyContinue
    $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = 'loadlib,nt,apc-stub'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=auto' '--bootstrap=off' '--linger=1'
        $loaderExit = $LASTEXITCODE
    }
    finally {
        if ($null -eq $previousMode) { Remove-Item Env:STEAMSHIM_LOADER_TEST_MODE -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_MODE = $previousMode }
        if ($null -eq $previous) { Remove-Item Env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_DEBUG_FAIL_STAGES = $previous }
    }
    $loaderExit
} -ExpectInOutput @('via CreateRemoteThread', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

# O: debug loop initializes foreign DLLs through the BOOTSTRAP EXPORT:
# LoaderTestDll exports LoaderTestBootstrap which writes a marker in the target.
Invoke-Scenario 'O: --debug calls the bootstrap export of the injected DLL' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--bootstrap=LoaderTestBootstrap' '--linger=1'
} -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrap' executed") -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1

# P: --attach into an already running process ( long-lived target via -waitlong ),
# WITH --verify: the attach path must honor the option and log 'Verified:'.
Invoke-Scenario 'P: --attach into a running process' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--verify'
    $attachExit = $LASTEXITCODE
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    $attachExit
} -ExpectInOutput @('Injected:', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# P2: --attach with a DLL that exists but is NOT a PE image: LoadLibraryW fails
# in the target - the attach path reports the failure as exit code 4.
Invoke-Scenario 'P2: --attach with a broken DLL reports exit code 4' {
    $p = Start-Process -FilePath (Join-Path $distTestsAttach 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')"
    $attachExit = $LASTEXITCODE
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    $attachExit
} -ExpectInOutput @('returned NULL in the target') -ExpectExitCode 4

# P3: --attach + --remove-steam-appid: the steam_appid.txt next to the TARGET
# exe is moved aside for the run and restored when the loader exits - the file
# checks prove the round trip ( no leftover backup ).
Invoke-Scenario 'P3: --attach guards steam_appid.txt next to the target exe' {
    Set-Content (Join-Path $distTestsAppId 'steam_appid.txt') '480'
    $p = Start-Process -FilePath (Join-Path $distTestsAppId 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsAppId 'LoaderTestDll.dll')" '--remove-steam-appid' '--verify'
    $attachExit = $LASTEXITCODE
    Start-Sleep -Milliseconds 250
    Write-Output "still-moved=$(-not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt')))"
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    for ($i = 0; $i -lt 100; $i++) {
        if ((Test-Path (Join-Path $distTestsAppId 'steam_appid.txt')) -and -not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt.steamshim-bak'))) { break }
        Start-Sleep -Milliseconds 50
    }
    Write-Output "appid-restored=$(Test-Path (Join-Path $distTestsAppId 'steam_appid.txt'))"
    Write-Output "backup-gone=$(-not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt.steamshim-bak')))"
    $attachExit
} -ExpectInOutput @('moved aside', 'will be restored after PID', 'still-moved=True', 'Injected:', 'appid-restored=True', 'backup-gone=True') -ExpectMarkers @('target_*.txt', 'appid_*.txt') -MaxInjects 1

# P4: --no-wait returns while the target is still alive; steam_appid.txt must
# stay moved aside while the game runs and be restored only after its exit by
# the deferred restore helper.
Invoke-Scenario 'P4: --no-wait defers steam_appid restore until the target exits' {
    Set-Content (Join-Path $distTestsAppId 'steam_appid.txt') '480'
    $p4Log = Join-Path $env:TEMP "p4-loader-$([guid]::NewGuid().ToString('N')).log"
    $p4 = Start-Process -FilePath $loader -ArgumentList @("--exe=$(Join-Path $distTestsAppId 'LoaderTestTarget.exe')", "--dll=$(Join-Path $distTestsAppId 'LoaderTestDll.dll')", '--no-wait', '--remove-steam-appid', '--verify') -PassThru -WindowStyle Hidden -RedirectStandardOutput $p4Log
    $p4.WaitForExit()
    $code = $p4.ExitCode
    Write-Output (Get-Content $p4Log -Raw -ErrorAction SilentlyContinue)
    Write-Output "still-moved=$(-not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt')))"
    for ($i = 0; $i -lt 120; $i++) {
        if ((Test-Path (Join-Path $distTestsAppId 'steam_appid.txt')) -and -not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt.steamshim-bak'))) { break }
        Start-Sleep -Milliseconds 50
    }
    Write-Output "restored=$(Test-Path (Join-Path $distTestsAppId 'steam_appid.txt'))"
    Write-Output "backup-gone=$(-not (Test-Path (Join-Path $distTestsAppId 'steam_appid.txt.steamshim-bak')))"
    $code
} -ExpectInOutput @('moved aside', 'will be restored after PID', 'still-moved=True', 'Injected:', 'restored=True', 'backup-gone=True') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# R: sibling timeout kill - the fake x86 sibling never finishes; after 30 s it
# is terminated and the failed attempt is reflected in the exit code ( 4 ).
Invoke-Scenario 'R: stuck sibling loader is terminated after the timeout' {
    & (Join-Path $distTestsSleep 'SteamShim.Loader.exe') "--exe=$(Join-Path $distTestsSleep 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--linger=1' '--verbose'
} -ExpectInOutput @('did not finish within 30 s', 'terminated') -ExpectExitCode 4

# S: DIRECT path with a DLL that exists but is not a PE image: the injection
# into the main process fails and the direct path reports exit code 4 ( and
# terminates the half-started process so nothing stays behind ).
Invoke-Scenario 'S: direct start with a broken DLL reports exit code 4' {
    & $loader "--exe=$(Join-Path $distTestsAttach 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--linger=1'
} -ExpectInOutput @('returned NULL in the target', 'Injection into the main process failed') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 4

# S2: deferred APC load with a broken DLL: the module never appears after
# ResumeThread, the deferred bootstrap reports the failure, the target is
# terminated and the loader exits 4 without an "Injected:" success line.
Invoke-Scenario 'S2: deferred apc load failure reports exit code 4' {
    & $loader "--exe=$(Join-Path $distTestsAttach 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--method=apc' '--linger=1'
} -ExpectInOutput @('Queued:', 'was not loaded', 'terminating the target') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 30

# A DIRECT start with an explicit deferred method (apc/hijack) and a DLL whose
# base name already exists in the target as the main EXE's module.
# The pre-existing same-named module must NOT count as the deferred load: no
# "Injected:" success, no bootstrap call, exit code 4, no target code ran and
# no path block may be released while the queued APC can still read it.
Invoke-Scenario 'direct deferred apc rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--method=apc' '--bootstrap=off' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Queued:', 'was not loaded as a new module instance from the injected path', 'terminating the target') -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('bootstrap_*.txt') -ExpectExitCode 4 -MaxSeconds 35

Invoke-Scenario 'direct deferred hijack rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--method=hijack' '--bootstrap=off' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Queued:', 'was not loaded as a new module instance from the injected path', 'terminating the target') -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('bootstrap_*.txt') -ExpectExitCode 4 -MaxSeconds 35

# U1: --attach 0 / negative values are usage errors ( never silently PID 1 ).
Invoke-Scenario 'U1: --attach 0 is rejected as a usage error' {
    & $loader '--attach=0' "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')"
} -ExpectInOutput @('positive PID') -ExpectExitCode 2

# U2: an explicit --ini that does not exist must not silently fall back to an
# auto-discovered configuration.
Invoke-Scenario 'U2: missing explicit --ini is a usage error' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" "--ini=$(Join-Path $distTests64 'missing-steamshim.ini')" '--linger=1'
} -ExpectInOutput @('--ini file not found') -ExpectExitCode 2

# W1: --workdir points to a folder that holds the DLL ( NOT the exe folder,
# not CWD, not the loader folder ) - the resolution must pick workDir first.
Invoke-Scenario 'W1: --workdir resolves the DLL from the work directory' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" '--dll=LoaderTestDll.dll' "--workdir=$distTestsW" '--linger=1' '--verbose'
} -ExpectInOutput @('tests\workdir\LoaderTestDll.dll', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# W2: --workdir set but EMPTY: the DLL next to the started exe ( exe folder )
# must still be found - the search does not stop at the work directory.
Invoke-Scenario 'W2: DLL beside the exe is found although --workdir is set' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" '--dll=LoaderTestDll.dll' "--workdir=$distTestsW2" '--linger=1' '--verbose'
} -ExpectInOutput @('tests\x64\LoaderTestDll.dll', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# I86: entire-launch bitness delegation WITH --ini: the x64 loader hands the
# launch ( and the actual configuration path ) to the x86 sibling; the INI-only
# key Verify=true must reach the sibling - it logs 'Verified:'.
Invoke-Scenario 'I86: bitness delegation passes --ini ( INI-only Verify reaches the sibling )' {
    Push-Location $distTestsIni86
    try { & (Join-Path $distTestsIni86 'SteamShim.Loader.exe') }
    finally { Pop-Location }
} -ExpectInOutput @('delegating the entire launch to SteamShim.Loader.x86.exe', 'Injected:', 'Verified:') -ExpectMarkers @('target_*.txt') -MaxInjects 1

# two DLLs through apc / hijack on the suspended startup thread. Each
# pending DLL carries its own startup gate; both must be injected, bootstrapped
# and verified without the old 20-40 s gate timeouts or leaked gate handles.
$twoDlls = "$(Join-Path $distTests64 'LoaderTestDll.dll');$(Join-Path $distTests64 'LoaderTestDll2.dll')"
Invoke-Scenario 'two DLLs via --method=apc (per-DLL startup gates)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=apc' '--bootstrap=LoaderTestBootstrap' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrap' executed", 'Verified:') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MinInjects 2 -MaxInjects 2 -MaxSeconds 25

Invoke-Scenario 'two DLLs via --method=hijack (nested stubs, per-DLL gates)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=hijack' '--bootstrap=LoaderTestBootstrap' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrap' executed", 'Verified:') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MinInjects 2 -MaxInjects 2 -MaxSeconds 25

# x86-only layout ( no x64 sibling one level up ). The running x86
# loader must never be selected as its own sibling - expected usage error and
# no self-delegation chain.
Invoke-Scenario 'missing x64 sibling is reported instead of self-delegation' {
    $outFile = Join-Path $env:TEMP ("missingsib-" + [guid]::NewGuid().ToString('N') + ".out")
    $errFile = "$outFile.err"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath (Join-Path $distTestsMissingSib 'x86\SteamShim.Loader.exe') -ArgumentList @("--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')", "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')", '--linger=1') -PassThru -WindowStyle Hidden -RedirectStandardOutput $outFile -RedirectStandardError $errFile
    $finished = $p.WaitForExit(15000)
    $sw.Stop()
    if (-not $finished) {
        try { & taskkill /PID $p.Id /T /F | Out-Null } catch {}
        Write-Output 'missing-sibling-timeout=True'
        $global:LASTEXITCODE = 124
    }
    else {
        Write-Output 'missing-sibling-timeout=False'
        Write-Output "missing-sibling-elapsed-ok=$($sw.Elapsed.TotalSeconds -lt 10)"
        Write-Output (Get-Content $outFile -Raw -ErrorAction SilentlyContinue)
        Write-Output (Get-Content $errFile -Raw -ErrorAction SilentlyContinue)
        $global:LASTEXITCODE = $p.ExitCode
    }
    Remove-Item $outFile, $errFile -Force -ErrorAction SilentlyContinue
} -ExpectInOutput @('Please also provide the matching sibling', 'missing-sibling-timeout=False', 'missing-sibling-elapsed-ok=True') -ExpectExitCode 2 -MaxSeconds 20

# an already-recursive loader start is refused through the inherited
# environment marker.
Invoke-Scenario 'delegation depth marker stops recursive loader starts' {
    $previousDepth = $env:STEAMSHIM_DELEGATION_DEPTH
    try {
        $env:STEAMSHIM_DELEGATION_DEPTH = '4'
        & $loader "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--linger=1'
    }
    finally {
        if ($null -eq $previousDepth) { Remove-Item Env:STEAMSHIM_DELEGATION_DEPTH -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_DELEGATION_DEPTH = $previousDepth }
    }
} -ExpectInOutput @('Delegation depth limit', 'refusing to start another loader') -ExpectExitCode 2

# Explicit bootstrap failures must fail the injection and
# suppress the "Injected:" success line ( direct, deferred APC and debug path ).
Invoke-Scenario 'bootstrap return value 0 fails the direct injection' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap 'LoaderTestBootstrapZero' reported failure (return value 0)", 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

Invoke-Scenario 'bootstrap timeout fails the direct injection' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--bootstrap=LoaderTestBootstrapSlow' '--linger=1'
} -ExpectInOutput @("Bootstrap 'LoaderTestBootstrapSlow'", 'did not finish (timeout)', 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 35

Invoke-Scenario 'deferred apc bootstrap failure fails and suppresses Injected' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap: 'LoaderTestDll.dll' failed (ReturnedZero)", 'The deferred load/bootstrap did not complete', 'terminating the target') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

Invoke-Scenario 'debug bootstrap failure suppresses Injected and returns exit 4' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap: 'LoaderTestDll.dll' failed (ReturnedZero)") -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

Invoke-Scenario 'x86 SteamShim.dll without required SteamShim_Attach export fails' {
    & $loader86 "--exe=$(Join-Path $distTestsFakeShim 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsFakeShim 'SteamShim.dll')" '--linger=1' '--verbose'
} -ExpectInOutput @("required export 'SteamShim_Attach' not found", "Bootstrap: 'SteamShim.dll' failed (ExportNotFound)", 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

# LoadLibraryW returns NULL, but a pre-existing same-named module (the
# main EXE has the injected file's base name) exists in the module list. It
# must not be accepted as the injected module.
Invoke-Scenario 'debug loop rejects a pre-existing same-named module as load success' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=loadlib' '--linger=1'
} -ExpectInOutput @('LoadLibraryW returned NULL', 'same-named module') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# a leftover backup from a crashed run is recovered before launch.
Invoke-Scenario 'crashed-run steam_appid backup is recovered before launch' {
    $recoverAppId = Join-Path $distTestsRecover 'steam_appid.txt'
    Remove-Item $recoverAppId -Force -ErrorAction SilentlyContinue
    Remove-Item ($recoverAppId + '.steamshim-bak') -Force -ErrorAction SilentlyContinue
    Set-Content ($recoverAppId + '.steamshim-bak') '480'
    & $loader "--exe=$(Join-Path $distTestsRecover 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsRecover 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('Recovered leftover backup', 'Injected:') -ExpectMarkers @('target_*.txt', 'appid_*.txt') -MaxInjects 1

# the deferred helper mode must only accept a fully qualified
# steam_appid.txt path, never an arbitrary .steamshim-bak rename.
Invoke-Scenario 'restore helper rejects a non-steam_appid path' {
    $victim = Join-Path $env:TEMP ("steamshim-helper-victim-" + [guid]::NewGuid().ToString('N') + ".txt")
    $backup = "$victim.steamshim-bak"
    Set-Content $backup 'secret'
    & $loader '--restore-appid-after-exit' '12345' '1' $victim
    Write-Output "helper-exit=$LASTEXITCODE"
    Write-Output "victim-renamed=$(Test-Path $victim)"
    Remove-Item $backup -Force -ErrorAction SilentlyContinue
} -ExpectInOutput @('Invalid --restore-appid-after-exit invocation', 'helper-exit=2', 'victim-renamed=False') -ExpectExitCode 2

# HideModule + Bootstrap=off + attach on x64. The fake SteamShim.dll
# consumes the per-process mapping only after 2.1 s; the loader must wait for
# that confirmed consumption ( 2 s grace + margin ) instead of releasing the
# mapping at 2 s.
$hiddenMapText = @"
[Misc]
HideModule=true

[Loader]
Bootstrap=off
"@
$hiddenMapPayload = [Text.Encoding]::UTF8.GetBytes($hiddenMapText)
$hiddenMapCapacity = 8 + $hiddenMapPayload.Length
$hiddenMapName = 'Local\SteamShim.LoaderTests.Hidden.' + [Guid]::NewGuid().ToString('N')
$hiddenMapFile = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew(
    $hiddenMapName,
    $hiddenMapCapacity
)
$hiddenMapView = $hiddenMapFile.CreateViewAccessor(
    0,
    $hiddenMapCapacity,
    [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite
)
$hiddenMapHeader = [byte[]]::new(8)
[BitConverter]::GetBytes([int]$hiddenMapPayload.Length).CopyTo($hiddenMapHeader, 0)
$hiddenMapView.WriteArray(0, $hiddenMapHeader, 0, 8)
$hiddenMapView.WriteArray(8, $hiddenMapPayload, 0, $hiddenMapPayload.Length)
$hiddenMapView.Flush()
try {
    Invoke-Scenario 'hidden-map wait covers delayed shim consumption' {
        $previousMapFlag = $env:LOADERTEST_CONSUME_MAP
        $env:LOADERTEST_CONSUME_MAP = '1'
        try {
            $p = Start-Process -FilePath (Join-Path $distTestsHiddenMap 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
            Start-Sleep -Milliseconds 600
            & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenMap 'SteamShim.dll')" "--ini-map=$hiddenMapName" '--verify' '--verbose' '--bootstrap=off'
            $attachExit = $LASTEXITCODE
            Start-Sleep -Milliseconds 500
            Write-Output "hidden-map-consumed-after=$(if (Get-ChildItem $markerDir -Filter 'map_*.txt' -ErrorAction SilentlyContinue) { 'True' } else { 'False' })"
            try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
            $global:LASTEXITCODE = $attachExit
        }
        finally {
            if ($null -eq $previousMapFlag) { Remove-Item Env:LOADERTEST_CONSUME_MAP -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP = $previousMapFlag }
        }
    } -ExpectInOutput @('HideModule: per-process configuration mapping', 'consumed after', 'Injected:', 'Verified:', 'hidden-map-consumed-after=True') -ExpectAbsentInOutput @('was not marked consumed') -ExpectMarkers @('map_*.txt') -ExpectExitCode 0 -MaxSeconds 25
}
finally {
    $hiddenMapView.Dispose()
    $hiddenMapFile.Dispose()
}

# debug APC must not accept a pre-existing same-named module (the
# main EXE base name equals the injected decoy file name) as load success.
Invoke-Scenario 'debug APC rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=apc' '--linger=1'
} -ExpectInOutput @('NEW module instance') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# same decoy case through the hijack stub (completion flag alone must
# not prove that LoadLibraryW succeeded).
Invoke-Scenario 'debug hijack rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=hijack' '--linger=1'
} -ExpectInOutput @('NEW module instance') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# debug children receive their OWN per-process HideModule mapping.
# The launcher starts the target in tests\hiddenmap; the fake SteamShim.dll is
# injected and the target consumes its PID-derived mapping and writes a marker.
$debugMapText = @"
[Misc]
HideModule=true

[Loader]
Bootstrap=off
"@
$debugMap = New-TestIniMap $debugMapText
try {
    Invoke-Scenario 'debug child gets its own per-process hidden map' {
        $previousConsume = $env:LOADERTEST_CONSUME_MAP
        $previousFast = $env:LOADERTEST_CONSUME_MAP_FAST
        $env:LOADERTEST_CONSUME_MAP = '1'
        $env:LOADERTEST_CONSUME_MAP_FAST = '1'
        try {
            & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTestsHiddenMap 'SteamShim.dll')" '--inject=LoaderTestTarget.exe' '--debug' "--ini-map=$($debugMap.Name)" '--bootstrap=off' '--verbose' "--args=$distTestsHiddenMap"
        }
        finally {
            if ($null -eq $previousConsume) { Remove-Item Env:LOADERTEST_CONSUME_MAP -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP = $previousConsume }
            if ($null -eq $previousFast) { Remove-Item Env:LOADERTEST_CONSUME_MAP_FAST -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP_FAST = $previousFast }
        }
    } -ExpectInOutput @('HideModule: per-process configuration mapping created for PID', 'Injected:') -ExpectMarkers @('launcher_*.txt', 'target_*.txt', 'map_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25
}
finally {
    Close-TestIniMap $debugMap
}

# a failed per-process mapping in the debug ROOT must be handled:
# clear error, explicit termination of the DEBUG_PROCESS child, exit 4 instead
# of "Unexpected error"/99. The mapping name is redirected by the test hook to
# a pre-created mapping ( the real name is derived from an unpredictable PID ).
$collisionName = 'Local\SteamShim.LoaderTests.HiddenCollision.' + [Guid]::NewGuid().ToString('N')
$collisionFile = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($collisionName, 4096)
$rootMap = New-TestIniMap $debugMapText
try {
    Invoke-Scenario 'debug root hidden-map failure is handled cleanly' {
        $previousMapName = $env:STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME
        $env:STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME = $collisionName
        try {
            & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' "--ini-map=$($rootMap.Name)" '--verbose'
        }
        finally {
            if ($null -eq $previousMapName) { Remove-Item Env:STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME -ErrorAction SilentlyContinue }
            else { $env:STEAMSHIM_LOADER_TEST_HIDDEN_MAP_NAME = $previousMapName }
        }
    } -ExpectInOutput @('could not be created', 'cannot be initialized', 'terminating it and reporting exit code 4') -ExpectAbsentInOutput @('Unexpected error') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 4 -MaxSeconds 20
}
finally {
    $collisionFile.Dispose()
    Close-TestIniMap $rootMap
}

# two deferred DLLs whose cumulative time exceeds the old global 15 s
# budget. Only the FIRST bootstrap sleeps ( 16 s, inside the 20 s startup
# gate / 20 s bootstrap timeout ); the second module appears afterwards and
# must still get its own fresh budget.
$previousDelay = $env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS
$env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS = '16000'
try {
    Invoke-Scenario 'deferred multi-DLL bootstrap beyond 15 s cumulative succeeds' {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=apc' '--bootstrap=LoaderTestBootstrapDelayFirst' '--verify' '--linger=1' '--verbose'
    } -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrapDelayFirst' executed", 'Verified:') -ExpectMarkers @('target_*.txt') -MinInjects 2 -MaxInjects 2 -ExpectExitCode 0 -MaxSeconds 35
}
finally {
    if ($null -eq $previousDelay) { Remove-Item Env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS -ErrorAction SilentlyContinue }
    else { $env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS = $previousDelay }
}

# a running-thread APC ( --attach, no startup gate, no deferred
# bootstrap ) must release its UTF-16 path block once the module load is
# confirmed by verification.
Invoke-Scenario 'running-thread APC releases its path block after confirmed load' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('Injected:', 'Verified:', 'was loaded as a new module instance from the injected path', 'Running-thread APC DLL path block', 'was released after the module load was confirmed') -ExpectMarkers @('target_*.txt') -ExpectExitCode 0 -MaxSeconds 25

# if the running-thread APC does not demonstrably load the module,
# the path block is retained (the APC might still run later) instead of being
# freed under a pending call.
Invoke-Scenario 'running-thread APC retains its path block when unconfirmed' {
    $p = Start-Process -FilePath (Join-Path $distTestsAttach 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--method=apc' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('only QUEUED', 'Verification:', 'is retained because execution of the APC was not confirmed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# a running-thread APC must not accept a pre-existing same-named
# module as load success. Here the target's own main EXE has the same file
# name as the injected decoy file (which is not a PE, so LoadLibraryW fails
# in the target). The loader must require the module to be listed under the
# EXACT injected path: exit 4, no "Injected:" and no bootstrap call.
Invoke-Scenario 'running-thread APC rejects a pre-existing same-named module' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--method=apc' '--bootstrap=LoaderTestBootstrap' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('is not loaded from the injected path', 'only QUEUED') -ExpectAbsentInOutput @('Injected:', 'Bootstrap:') -ExpectAbsentMarkers @('bootstrap_*.txt') -ExpectExitCode 4 -MaxSeconds 25

# the explicit "already correctly loaded" case must still succeed by
# path identity: the second running-thread APC targets the very same file that
# is already loaded from that exact path ( LoadLibraryW returns the existing
# module; no NEW module instance appears ). Exit 0 / "Injected:" is allowed
# only because the full path matches - not because of the file name.
Invoke-Scenario 'running-thread APC accepts an already-correctly-loaded DLL path' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=loadlib' '--verify' '--bootstrap=off' '--verbose'
    $firstExit = $LASTEXITCODE
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--bootstrap=off' '--verbose'
    $secondExit = $LASTEXITCODE
    Write-Output "first-exit=$firstExit second-exit=$secondExit"
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    $global:LASTEXITCODE = $secondExit
} -ExpectInOutput @('is already loaded from the injected path', 'first-exit=0 second-exit=0') -ExpectMarkers @('target_*.txt') -ExpectExitCode 0 -MaxSeconds 25

# a wrong expected creation time must refuse the attach before any
# injection ( deterministic PID-identity check; no PID reuse required ).
Invoke-Scenario 'attach with a mismatched creation time is refused' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--expect-creation=1' '--method=loadlib' '--verify'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('does not match the expected identity', 'PID was reused') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 20

# the watch path delegates an x86 child to the sibling loader and
# carries the captured creation time along ( --expect-creation ). The sibling
# verifies the identity before its own PID-based work.
Invoke-Scenario 'x86 child via sibling carries the process identity' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' "--args=$distTests86" '--linger=1' '--verbose'
} -ExpectInOutput @("Process identity for 'LoaderTestTarget.exe'", 'Passing expected process creation time', 'Injected (via SteamShim.Loader.x86.exe)') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MaxSeconds 30

# Elevated runs reject untrusted inputs. The test-only
# environment hook simulates an elevated token, so no administrator account is
# needed. The untrusted directory is explicitly made writable for BUILTIN\Users.
Invoke-Scenario 'elevated loader refuses an untrusted DLL' {
    $untrusted = Join-Path $markerDir 'untrusted-dll'
    New-Item -ItemType Directory -Force -Path $untrusted | Out-Null
    $untrustedDll = Join-Path $untrusted 'untrusted.dll'
    Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $untrustedDll -Force
    & icacls $untrusted /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    & icacls $untrustedDll /grant '*S-1-5-32-545:M' | Out-Null
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$untrustedDll" '--linger=1'
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to use DLL', 'while running elevated') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 2 -MaxSeconds 20

Invoke-Scenario 'elevated loader refuses an untrusted default INI' {
    $untrustedDir = Join-Path $markerDir 'untrusted-ini'
    New-Item -ItemType Directory -Force -Path $untrustedDir | Out-Null
    Copy-Item $loader (Join-Path $untrustedDir 'SteamShim.Loader.exe') -Force
    Set-Content (Join-Path $untrustedDir 'SteamShim.ini') "[Loader]`nExe=whatever.exe`n" -Encoding UTF8
    & icacls $untrustedDir /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & (Join-Path $untrustedDir 'SteamShim.Loader.exe')
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to read configuration', 'while running elevated') -ExpectExitCode 2 -MaxSeconds 20

Invoke-Scenario 'elevated loader does not search CWD for the DLL' {
    $untrustedCwd = Join-Path $markerDir 'untrusted-cwd'
    New-Item -ItemType Directory -Force -Path $untrustedCwd | Out-Null
    Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $untrustedCwd 'SteamShim.dll') -Force
    & icacls $untrustedCwd /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        Push-Location $untrustedCwd
        try { & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" '--linger=1' } finally { Pop-Location }
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @("No DLL specified and no 'SteamShim.dll' found") -ExpectExitCode 2 -MaxSeconds 20

Invoke-Scenario 'elevated loader refuses an untrusted sibling loader' {
    $sysWow64 = Join-Path $env:WINDIR 'SysWOW64'
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $sysWow64 'cmd.exe')" "--dll=$(Join-Path $sysWow64 'version.dll')" '--linger=1'
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to use sibling loader', 'while running elevated') -ExpectExitCode 2 -MaxSeconds 20

# the elevated game inherits the working directory as its CWD.
# Trusted system exe + DLL + a trusted configuration file, but a directory the
# unprivileged user can modify as --workdir: the loader must refuse with exit 2
# before launching anything.
Invoke-Scenario 'elevated loader refuses an untrusted working directory' {
    $untrustedWork = Join-Path $markerDir 'untrusted-workdir'
    New-Item -ItemType Directory -Force -Path $untrustedWork | Out-Null
    & icacls $untrustedWork /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    $trustedIni = $trustedSystemIni
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$(Join-Path $env:WINDIR 'System32\version.dll')" "--workdir=$untrustedWork" "--ini=$trustedIni" '--bootstrap=off' '--args=/d /c exit 0' '--linger=1'
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to use working directory', 'while running elevated') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 2 -MaxSeconds 20

# the positive control - trusted system exe/DLL/config file and a
# trusted work directory must still launch and inject. This also proves the new
# workdir preflight does not reject a trusted directory.
Invoke-Scenario 'elevated loader still starts with trusted files and workdir' {
    $trustedIni = $trustedSystemIni
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$(Join-Path $env:WINDIR 'System32\version.dll')" "--workdir=$(Join-Path $env:WINDIR 'System32')" "--ini=$trustedIni" '--bootstrap=off' '--verify' '--args=/d /c exit 0' '--linger=1' '--verbose'
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Elevated trust policy: verified working directory', 'Injected:', 'Verified:') -ExpectExitCode 0 -MaxSeconds 25

# elevated --debug validates child image paths. A trusted root
# (System32\cmd.exe) starts a child from a user-writable directory; the child
# would run with the inherited elevated token. The debugger must terminate it
# before its first instruction (no marker) instead of injecting into it, and
# the rejected injection attempt makes the run report exit code 4.
Invoke-Scenario 'elevated debug terminates an untrusted child image' {
    $untrustedChildDir = Join-Path $markerDir 'untrusted-child'
    New-Item -ItemType Directory -Force -Path $untrustedChildDir | Out-Null
    $untrustedChild = Join-Path $untrustedChildDir 'LoaderTestTarget.exe'
    Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $untrustedChild -Force
    & icacls $untrustedChildDir /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    & icacls $untrustedChild /grant '*S-1-5-32-545:M' | Out-Null
    $trustedIni = $trustedSystemIni
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$(Join-Path $env:WINDIR 'System32\version.dll')" "--workdir=$(Join-Path $env:WINDIR 'System32')" "--ini=$trustedIni" '--debug' '--inject=LoaderTestTarget.exe' '--bootstrap=off' '--linger=1' "--args=/d /c `"$untrustedChild`""
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to inject into child', 'while running elevated', 'terminated before its first instruction') -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 4 -MaxSeconds 25

# the elevated child trust check runs directly after FilterOk and
# BEFORE the creation-time and bitness/DLL filters. An untrusted x86 child is
# matched by --inject, but the configured DLL list contains only an x64 DLL:
# previously the empty "injectable" list returned before the trust check and
# the child kept running with the inherited elevated token. It must now be
# terminated before its first instruction; the refused attempt reports exit 4.
Invoke-Scenario 'elevated debug terminates a bitness-mismatched untrusted child' {
    $untrustedX86Dir = Join-Path $markerDir 'untrusted-child-x86'
    New-Item -ItemType Directory -Force -Path $untrustedX86Dir | Out-Null
    $untrustedX86 = Join-Path $untrustedX86Dir 'LoaderTestTarget.exe'
    Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $untrustedX86 -Force
    & icacls $untrustedX86Dir /grant '*S-1-5-32-545:(OI)(CI)M' | Out-Null
    & icacls $untrustedX86 /grant '*S-1-5-32-545:M' | Out-Null
    $trustedIni = $trustedSystemIni
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$(Join-Path $env:WINDIR 'System32\version.dll')" "--workdir=$(Join-Path $env:WINDIR 'System32')" "--ini=$trustedIni" '--debug' '--inject=LoaderTestTarget.exe' '--bootstrap=off' '--linger=1' "--args=/d /c `"$untrustedX86`""
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Refusing to inject into child', 'while running elevated', 'terminated before its first instruction') -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 4 -MaxSeconds 25

# Positive control: a trusted child of a trusted elevated root still
# receives the trusted DLL. Both the root (cmd.exe) and the child (cmd.exe)
# match --inject, so two injections must be reported and the run exits 0.
Invoke-Scenario 'elevated debug injects a trusted child image' {
    $trustedIni = $trustedSystemIni
    $trustedIniExe = Join-Path $env:WINDIR 'System32\cmd.exe'
    $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
    try {
        $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
        & $loader "--exe=$trustedIniExe" "--dll=$(Join-Path $env:WINDIR 'System32\version.dll')" "--workdir=$(Join-Path $env:WINDIR 'System32')" "--ini=$trustedIni" '--debug' '--inject=cmd.exe' '--bootstrap=off' '--verify' '--linger=1' '--verbose' "--args=/d /c `"$trustedIniExe /d /c ping -n 3 127.0.0.1 >nul`""
    }
    finally {
        if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
    }
} -ExpectInOutput @('Elevated trust policy: verified child image', 'Injected:') -ExpectExitCode 0 -MinInjects 2 -MaxSeconds 30

# cross-bitness sibling + HideModule + --verify. The fake x86
# SteamShim.dll's bootstrap removes the module from the PEB loader lists (the
# same effect as the real shim's [Misc] HideModule cloak). The x64 parent
# verifies the sibling's successful, identity-bound result and must not turn
# the deliberately absent module into a false "not loaded from the injected
# path" failure.
Invoke-Scenario 'cross-bitness sibling + HideModule + --verify succeeds' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    $p = Start-Process -FilePath (Join-Path $distTestsHiddenSibling 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--verify' '--bootstrap=LoaderTestHideModule' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'Passing expected process creation time', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

# the same hidden cross-bitness case with HideModule carried by the
# named configuration map (the loader then knows it from the hidden map, not
# from the file next to the DLL). The adjacent INI deliberately says false.
$hiddenSiblingMapText = @"
[Misc]
HideModule=true

[Loader]
Bootstrap=LoaderTestHideModule
Verify=true
"@
$hiddenSiblingMap = New-TestIniMap $hiddenSiblingMapText
try {
    Invoke-Scenario 'cross-bitness sibling + hidden ini-map + --verify succeeds' {
        @"
[Misc]
HideModule=false
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
        $p = Start-Process -FilePath (Join-Path $distTestsHiddenSibling 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
        Start-Sleep -Milliseconds 600
        & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" "--ini-map=$($hiddenSiblingMap.Name)" '--verify' '--verbose'
        $attachExit = $LASTEXITCODE
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
        $global:LASTEXITCODE = $attachExit
    } -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30
}
finally {
    Close-TestIniMap $hiddenSiblingMap
}

# Negative control: without the HideModule opt-in the parent's exact
# path verification still runs. The module is absent (the same fake bootstrap
# unlinks it), so the injection must be reported as failed - the exemption is
# limited to a module the loader knows is cloaked.
Invoke-Scenario 'non-hidden sibling verification still requires the injected path' {
    @"
[Misc]
HideModule=false
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    $p = Start-Process -FilePath (Join-Path $distTestsHiddenSibling 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--verify' '--bootstrap=LoaderTestHideModule' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('is not loaded from the injected path', 'Verification:') -ExpectAbsentInOutput @('Injected (via SteamShim.Loader.x86.exe)') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 4 -MaxSeconds 30

# HideModule active must not mask a genuinely failed sibling
# injection. The sibling's bootstrap returns 0, so the sibling exits 4 and the
# parent must report the failure instead of accepting the sibling's result.
Invoke-Scenario 'HideModule does not mask a failed sibling injection' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    $p = Start-Process -FilePath (Join-Path $distTestsHiddenSibling 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--verify' '--bootstrap=LoaderTestBootstrapZero' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('via SteamShim.Loader.x86.exe failed (exit code 4)') -ExpectAbsentInOutput @('Injected (via SteamShim.Loader.x86.exe)') -ExpectExitCode 4 -MaxSeconds 30

# the same hidden cross-bitness injection through the debug sibling
# path (DebugLoopInject) must succeed as well.
Invoke-Scenario 'cross-bitness debug child + HideModule + --verify succeeds' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    & $loader "--exe=$(Join-Path $distTestsHiddenSibling 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--inject=LoaderTestTarget.exe' '--debug' '--verify' '--bootstrap=LoaderTestHideModule' '--verbose' "--args=$distTestsHiddenSibling"
} -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

# and through the watch sibling path (InjectWatch).
Invoke-Scenario 'cross-bitness watch child + HideModule + --verify succeeds' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    & $loader "--exe=$(Join-Path $distTestsHiddenSibling 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--inject=LoaderTestTarget.exe' '--verify' '--bootstrap=LoaderTestHideModule' '--verbose' "--args=$distTestsHiddenSibling" '--linger=1'
} -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

# Elevated shim-sidecar trust. The fixture directory lives below the user's
# LocalAppData (whose ancestors grant other principals read-only access) and
# is made private for the test user. The test-only simulated-trust hook makes
# the invoking user's SID count as trusted while elevation is simulated, so
# the directory stands in for an administrator-owned install location. The
# untrusted sidecar gets an explicit write ACE for BUILTIN\Users and must be
# refused; the trusted sidecar inherits only the fixture's trusted ACEs.
$trustedFixture = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SteamShim.Loader.Tests.Trusted.x86'
$trustedFixture64 = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SteamShim.Loader.Tests.Trusted.x64'
$currentUserSid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value
foreach ($dir in @($trustedFixture, $trustedFixture64)) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    & icacls $dir /inheritance:r /grant:r "*${currentUserSid}:(OI)(CI)F" '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "icacls failed for '$dir'" }
}
Copy-Item (Join-Path $dist 'SteamShim.Loader.exe') (Join-Path $trustedFixture 'SteamShim.Loader.exe') -Force
Copy-Item (Join-Path $dist 'SteamShim.Loader.x86.exe') (Join-Path $trustedFixture 'SteamShim.Loader.x86.exe') -Force
Copy-Item (Join-Path $distTestsHiddenSibling 'SteamShim.dll') (Join-Path $trustedFixture 'SteamShim.dll') -Force
Copy-Item (Join-Path $distTestsHiddenMap 'SteamShim.dll') (Join-Path $trustedFixture64 'SteamShim.dll') -Force

try {
    Invoke-Scenario 'elevated trusted shim with user-writable sidecar is refused' {
        Set-Content (Join-Path $trustedFixture64 'SteamShim.ini') "[Misc]`nHideModule=true`n" -Encoding UTF8
        & icacls (Join-Path $trustedFixture64 'SteamShim.ini') /grant '*S-1-5-32-545:M' | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "icacls failed for the untrusted sidecar" }
        $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
        $previousTrustedUser = $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER
        try {
            $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
            $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = '1'
            & $loader "--exe=$(Join-Path $env:WINDIR 'System32\cmd.exe')" "--dll=$(Join-Path $trustedFixture64 'SteamShim.dll')" "--workdir=$(Join-Path $env:WINDIR 'System32')" "--ini=$trustedSystemIni" '--bootstrap=off' '--linger=1' '--verbose'
        }
        finally {
            if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
            else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
            if ($null -eq $previousTrustedUser) { Remove-Item Env:STEAMSHIM_LOADER_TEST_TRUSTED_USER -ErrorAction SilentlyContinue }
            else { $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = $previousTrustedUser }
        }
    } -ExpectInOutput @('Refusing to use shim configuration', 'while running elevated', 'has write-like access') -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 2 -MaxSeconds 20

    # A contradictory explicit map (HideModule=false) versus an untrusted
    # user-writable sidecar (HideModule=true) must never enable the hidden-module
    # verification exception. On --attach the loader cannot set the running
    # target's environment, so an elevated loader validates the sidecar and
    # refuses it before injecting.
    $contradictoryMapText = @"
[Misc]
HideModule=false

[Loader]
Bootstrap=LoaderTestHideModule
Verify=true
"@
    $contradictoryMap = New-TestIniMap $contradictoryMapText
    try {
        Invoke-Scenario 'elevated untrusted sidecar cannot enable the hidden-module verification exception' {
            Set-Content (Join-Path $trustedFixture 'SteamShim.ini') "[Misc]`nHideModule=true`n" -Encoding UTF8
            & icacls (Join-Path $trustedFixture 'SteamShim.ini') /grant '*S-1-5-32-545:M' | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "icacls failed for the untrusted sidecar" }
            $p = Start-Process -FilePath (Join-Path $distTests86 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
            Start-Sleep -Milliseconds 600
            $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
            $previousTrustedUser = $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER
            try {
                $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
                $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = '1'
                & (Join-Path $trustedFixture 'SteamShim.Loader.exe') "--attach=$($p.Id)" "--dll=$(Join-Path $trustedFixture 'SteamShim.dll')" "--ini-map=$($contradictoryMap.Name)" '--verify' '--verbose'
                $attachExit = $LASTEXITCODE
            }
            finally {
                if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
                else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
                if ($null -eq $previousTrustedUser) { Remove-Item Env:STEAMSHIM_LOADER_TEST_TRUSTED_USER -ErrorAction SilentlyContinue }
                else { $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = $previousTrustedUser }
            }
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
            $global:LASTEXITCODE = $attachExit
        } -ExpectInOutput @('Refusing to use shim configuration', 'while running elevated', 'has write-like access') -ExpectAbsentInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentMarkers @('hidden_*.txt') -ExpectExitCode 2 -MaxSeconds 25
    }
    finally {
        Close-TestIniMap $contradictoryMap
    }

    # Positive control: a trusted sidecar still enables the hidden-module
    # sibling verification exception under simulated elevation.
    Invoke-Scenario 'elevated trusted sidecar keeps hidden-module sibling verification working' {
        $trustedSidecar = Join-Path $trustedFixture 'SteamShim.ini'
        if (Test-Path $trustedSidecar) { Remove-Item $trustedSidecar -Force }
        Set-Content $trustedSidecar "[Misc]`nHideModule=true`n" -Encoding UTF8
        $p = Start-Process -FilePath (Join-Path $distTests86 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
        Start-Sleep -Milliseconds 600
        $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
        $previousTrustedUser = $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER
        try {
            $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
            $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = '1'
            & (Join-Path $trustedFixture 'SteamShim.Loader.exe') "--attach=$($p.Id)" "--dll=$(Join-Path $trustedFixture 'SteamShim.dll')" "--ini=$trustedSystemIni" '--verify' '--bootstrap=LoaderTestHideModule' '--verbose'
            $attachExit = $LASTEXITCODE
        }
        finally {
            if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
            else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
            if ($null -eq $previousTrustedUser) { Remove-Item Env:STEAMSHIM_LOADER_TEST_TRUSTED_USER -ErrorAction SilentlyContinue }
            else { $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = $previousTrustedUser }
        }
        try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
        $global:LASTEXITCODE = $attachExit
    } -ExpectInOutput @('Elevated trust policy: verified and locked shim configuration', 'Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path', 'Refusing to use shim configuration') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

    # An explicit map without HideModule overrides a HideModule=true sidecar:
    # the parent must not apply the hidden-module verification exception, so
    # the module hidden by the fixture bootstrap is a verification failure.
    $overrideMapText = @"
[Misc]
HideModule=false

[Loader]
Bootstrap=LoaderTestHideModule
Verify=true
"@
    $overrideMap = New-TestIniMap $overrideMapText
    try {
        Invoke-Scenario 'explicit ini-map HideModule=false overrides a HideModule=true sidecar' {
            @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
            $p = Start-Process -FilePath (Join-Path $distTestsHiddenSibling 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
            Start-Sleep -Milliseconds 600
            & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" "--ini-map=$($overrideMap.Name)" '--verify' '--verbose'
            $attachExit = $LASTEXITCODE
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
            $global:LASTEXITCODE = $attachExit
        } -ExpectInOutput @('is not loaded from the injected path', 'Verification:') -ExpectAbsentInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 4 -MaxSeconds 30
    }
    finally {
        Close-TestIniMap $overrideMap
    }

    # The same explicit map under simulated elevation: even a trusted
    # HideModule=true sidecar must not grant the verification exception when
    # the authoritative map says HideModule=false.
    $elevatedOverrideMap = New-TestIniMap $overrideMapText
    try {
        Invoke-Scenario 'elevated explicit ini-map HideModule=false overrides a trusted HideModule=true sidecar' {
            $trustedSidecar = Join-Path $trustedFixture 'SteamShim.ini'
            if (Test-Path $trustedSidecar) { Remove-Item $trustedSidecar -Force }
            Set-Content $trustedSidecar "[Misc]`nHideModule=true`n" -Encoding UTF8
            $p = Start-Process -FilePath (Join-Path $distTests86 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
            Start-Sleep -Milliseconds 600
            $previousElevated = $env:STEAMSHIM_LOADER_TEST_ELEVATED
            $previousTrustedUser = $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER
            try {
                $env:STEAMSHIM_LOADER_TEST_ELEVATED = '1'
                $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = '1'
                & (Join-Path $trustedFixture 'SteamShim.Loader.exe') "--attach=$($p.Id)" "--dll=$(Join-Path $trustedFixture 'SteamShim.dll')" "--ini-map=$($elevatedOverrideMap.Name)" '--verify' '--verbose'
                $attachExit = $LASTEXITCODE
            }
            finally {
                if ($null -eq $previousElevated) { Remove-Item Env:STEAMSHIM_LOADER_TEST_ELEVATED -ErrorAction SilentlyContinue }
                else { $env:STEAMSHIM_LOADER_TEST_ELEVATED = $previousElevated }
                if ($null -eq $previousTrustedUser) { Remove-Item Env:STEAMSHIM_LOADER_TEST_TRUSTED_USER -ErrorAction SilentlyContinue }
                else { $env:STEAMSHIM_LOADER_TEST_TRUSTED_USER = $previousTrustedUser }
            }
            try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
            $global:LASTEXITCODE = $attachExit
        } -ExpectInOutput @('Elevated trust policy: verified and locked shim configuration', 'is not loaded from the injected path', 'Verification:') -ExpectAbsentInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 4 -MaxSeconds 30
    }
    finally {
        Close-TestIniMap $elevatedOverrideMap
    }
}
finally {
    foreach ($dir in @($trustedFixture, $trustedFixture64)) {
        if (Test-Path $dir) { Remove-Item $dir -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

# The effective [Misc] HideModule source decides both the early cloak and the
# automatic direct-launch detach. Sidecar-only HideModule=true ( no
# loader INI, no map ) must detach the loader after the injection while the
# target keeps running; the sidecar next to SteamShim.dll is authoritative.
Invoke-Scenario 'sidecar-only HideModule=true detaches the loader after direct injection' {
    $previousLifetime = $env:LOADERTEST_TARGET_LIFETIME_MS
    $env:LOADERTEST_TARGET_LIFETIME_MS = '60000'
    $logFile = Join-Path $env:TEMP ("sidecar-detach-" + [guid]::NewGuid().ToString('N') + ".log")
    $loaderProc = $null
    $targetPid = 0
    $loaderExit = -1
    try {
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $loaderProc = Start-Process -FilePath $loader -ArgumentList @(
            "--exe=$(Join-Path $distTestsSidecarHide 'LoaderTestTarget.exe')",
            "--dll=$(Join-Path $distTestsSidecarHide 'SteamShim.dll')",
            '--bootstrap=LoaderTestBootstrap',
            '--verify',
            '--args=-waitlong',
            '--linger=1',
            '--verbose'
        ) -PassThru -WindowStyle Hidden -RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
        $finished = $loaderProc.WaitForExit(30000)
        $sw.Stop()
        $loaderExit = if ($finished) { $loaderProc.ExitCode } else { -1 }
        $targetMarker = $null
        $markerDeadline = [DateTime]::UtcNow.AddSeconds(5)
        while ($null -eq $targetMarker -and [DateTime]::UtcNow -lt $markerDeadline) {
            $targetMarker = Get-ChildItem $markerDir -Filter 'target_*.txt' -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($null -eq $targetMarker) { Start-Sleep -Milliseconds 25 }
        }
        if ($null -ne $targetMarker) {
            $targetPid = [int]($targetMarker.BaseName -replace '^target_', '')
        }
        $alive = if ($targetPid -gt 0) { $null -ne (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) } else { $false }
        $logText = Get-Content $logFile -Raw -ErrorAction SilentlyContinue
        $errText = Get-Content "$logFile.err" -Raw -ErrorAction SilentlyContinue
        if ($logText) { Write-Output $logText }
        if ($errText) { Write-Output $errText }
        Write-Output "sidecar-detach-elapsed=$([math]::Round($sw.Elapsed.TotalSeconds, 2)) sidecar-target-alive=$alive"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -ne $loaderProc) { try { if (-not $loaderProc.HasExited) { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($targetPid -gt 0) { try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {} }
        Remove-Item $logFile, "$logFile.err" -Force -ErrorAction SilentlyContinue
        if ($null -eq $previousLifetime) { Remove-Item Env:LOADERTEST_TARGET_LIFETIME_MS -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TARGET_LIFETIME_MS = $previousLifetime }
    }
} -ExpectInOutput @('Loader detaching after injection (HideModule).', 'Injected:', 'sidecar-target-alive=True') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

# Loader-INI-only HideModule=true with a non-hiding shim sidecar: the loader's
# own [Misc] HideModule is not the shim's configuration source without a map,
# so it must neither enable the early cloak nor detach the loader; the loader
# stays until the target exits.
Invoke-Scenario 'loader-INI-only HideModule=true does not auto-detach against the sidecar' {
    Push-Location $distTestsLoaderIni
    try {
        & (Join-Path $distTestsLoaderIni 'SteamShim.Loader.exe') '--verbose'
    }
    finally {
        Pop-Location
    }
} -ExpectInOutput @("HideModule: the loader's own [Misc] HideModule=true is not used without --ini-map", 'Injected:', 'Target exited') -ExpectAbsentInOutput @('Loader detaching after injection (HideModule).', 'STEAMSHIM_EARLY_CLOAK') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

# ---------------------------------------------------------------------------
# W-01: SetErrorMode capture/restore. The loader suppresses the target's
# process-wide hard-error mode only while a load can still raise the modal
# "Bad Image" dialog and restores the previously captured mode afterwards.
# ---------------------------------------------------------------------------
function Get-ErrorModeMarkerValue {
    param([string]$Kind)
    $file = Get-ChildItem $markerDir -Filter "error_${Kind}_*.txt" -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $file) { return -1 }
    return [int](Get-Content $file.FullName -Raw)
}

function Wait-MarkerFile {
    param(
        [string]$Pattern,
        [int]$TimeoutMs = 10000,
        [string]$Directory = $markerDir
    )
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    do {
        $file = Get-ChildItem $Directory -Filter $Pattern -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($null -ne $file) { return $file }
        Start-Sleep -Milliseconds 25
    } while ([DateTime]::UtcNow -lt $deadline)
    return $null
}

# The runner normalizes its own error mode to the quiet mode ( 0x8001 ) so
# direct and loader-launched targets start from the same baseline. Direct
# launches still cannot distinguish "restored" from "never changed" by value
# alone, and the attach scenarios therefore set a known previous mode ( 0x2 )
# via -errormode=2. Direct scenarios assert that the mode ends at the baseline
# and that the capture/restore log lines appear on every method path.
if (-not ('LoaderTestErrorMode' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;

public static class LoaderTestErrorMode
{
    [DllImport("kernel32.dll")]
    public static extern uint SetErrorMode(uint mode);
}
'@
}
$previousErrorMode = [LoaderTestErrorMode]::SetErrorMode(0x8001)
$script:errorModeBaseline = -1
Invoke-Scenario 'SetErrorMode baseline (target started without the loader)' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & (Join-Path $distTests64 'LoaderTestTarget.exe') | Out-Null
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        $script:errorModeBaseline = $initial
        Write-Output "error-mode-baseline=$initial final=$final"
        Write-Output "error-mode-baseline-eq=$($initial -eq $final)"
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @('error-mode-baseline-eq=True') -MaxInjects 0 -ExpectExitCode 0 -MaxSeconds 15

Invoke-Scenario 'SetErrorMode: direct auto restores before the target resumes' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=auto' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "auto-initial=$initial auto-final=$final baseline=$script:errorModeBaseline"
        Write-Output "error-mode-restored=$($initial -eq $script:errorModeBaseline -and $final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: target hard-error mode set to 0x8001',
    'SetErrorMode: target hard-error mode restored to 0x',
    'error-mode-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_initial_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

Invoke-Scenario 'SetErrorMode: fixed --method=nt restores before the target resumes' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=nt' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "nt-initial=$initial nt-final=$final baseline=$script:errorModeBaseline"
        Write-Output "error-mode-restored=$($initial -eq $script:errorModeBaseline -and $final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'via NtCreateThreadEx',
    'SetErrorMode: target hard-error mode restored to 0x',
    'error-mode-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_initial_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

Invoke-Scenario 'SetErrorMode: fixed --method=apc restores after the deferred load' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "apc-initial=$initial apc-final=$final baseline=$script:errorModeBaseline"
        Write-Output "error-mode-restored=$($final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: the target''s previous hard-error mode will be restored after the deferred',
    'SetErrorMode: target hard-error mode restored to 0x',
    'error-mode-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: fixed --method=hijack restores after the deferred load' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=hijack' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "hijack-initial=$initial hijack-final=$final baseline=$script:errorModeBaseline"
        Write-Output "error-mode-restored=$($final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: the target''s previous hard-error mode will be restored after the deferred',
    'SetErrorMode: target hard-error mode restored to 0x',
    'error-mode-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: attach loadlib restores the captured previous mode' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $p = $null
    try {
        $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern 'error_final_*.txt' -TimeoutMs 5000
        Start-Sleep -Milliseconds 300
        & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=loadlib' '--verify' '--verbose'
        $attachExit = $LASTEXITCODE
        Start-Sleep -Milliseconds 300
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "attach-exit=$attachExit attach-final=$final baseline=$script:errorModeBaseline"
        Write-Output "attach-restored=$($final -eq 2)"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $p) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: target hard-error mode set to 0x8001',
    'SetErrorMode: target hard-error mode restored to 0x2',
    'attach-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: attach running-thread APC restores the captured previous mode in the target' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $p = $null
    try {
        $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern 'error_final_*.txt' -TimeoutMs 5000
        Start-Sleep -Milliseconds 300
        & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--verbose'
        $attachExit = $LASTEXITCODE
        Start-Sleep -Milliseconds 400
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "attach-apc-exit=$attachExit attach-apc-final=$final baseline=$script:errorModeBaseline"
        Write-Output "attach-apc-restored=$($final -eq 2)"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $p) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: all 1 queued APC load(s)',
    'the loader restores the target''s previous hard-error mode (0x',
    'attach-apc-restored=True',
    'was loaded as a new module instance from the injected path',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: x86 direct --method=apc restores after the deferred load' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader86 "--exe=$(Join-Path $distTests86 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--method=apc' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "x86-apc-exit=$loaderExit x86-apc-final=$final baseline=$script:errorModeBaseline"
        Write-Output "x86-apc-restored=$($final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: target hard-error mode set to 0x8001 (previous mode 0x',
    'SetErrorMode: the target''s previous hard-error mode will be restored after the deferred',
    'SetErrorMode: target hard-error mode restored to 0x',
    'x86-apc-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: x86 attach loadlib restores the captured previous mode 0x2' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $p = $null
    try {
        $p = Start-Process -FilePath (Join-Path $distTests86 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern 'error_final_*.txt' -TimeoutMs 5000
        Start-Sleep -Milliseconds 300
        & $loader86 "--attach=$($p.Id)" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--method=loadlib' '--verify' '--verbose'
        $attachExit = $LASTEXITCODE
        Start-Sleep -Milliseconds 300
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "attach86-loadlib-exit=$attachExit attach86-loadlib-final=$final baseline=$script:errorModeBaseline"
        Write-Output "attach86-loadlib-restored=$($final -eq 2)"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $p) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: target hard-error mode set to 0x8001 (previous mode 0x2',
    'SetErrorMode: target hard-error mode restored to 0x2',
    'attach86-loadlib-restored=True',
    'Injected:'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: attach running-thread APC with a broken DLL still restores' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $p = $null
    try {
        $p = Start-Process -FilePath (Join-Path $distTestsAttach 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern 'error_final_*.txt' -TimeoutMs 5000
        Start-Sleep -Milliseconds 300
        & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--method=apc' '--verbose'
        $attachExit = $LASTEXITCODE
        Start-Sleep -Milliseconds 500
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "attach-apc-fail-exit=$attachExit attach-apc-fail-final=$final baseline=$script:errorModeBaseline"
        Write-Output "attach-apc-fail-restored=$($final -eq 2)"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $p) { try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: all 1 queued APC load(s)',
    'the loader restores the target''s previous hard-error mode (0x',
    'only QUEUED',
    'attach-apc-fail-restored=True'
) -ExpectMarkers @('target_*.txt', 'error_final_*.txt') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

Invoke-Scenario 'SetErrorMode: direct broken DLL error path restores before terminating the target' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTestsAttach 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--method=auto' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        Write-Output "broken-dll-exit=$loaderExit"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: target hard-error mode set to 0x8001',
    'SetErrorMode: target hard-error mode restored to 0x',
    'returned NULL in the target'
) -ExpectAbsentInOutput @('Injected:') -ExpectAbsentMarkers @('target_*.txt') -ExpectExitCode 4 -MaxSeconds 20

Invoke-Scenario 'SetErrorMode: --debug path leaves the target mode untouched' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--method=apc' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "debug-initial=$initial debug-final=$final baseline=$script:errorModeBaseline"
        Write-Output "debug-unchanged=$($initial -eq $script:errorModeBaseline -and $final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @('debug-unchanged=True', 'Injected:') -ExpectAbsentInOutput @('SetErrorMode: target hard-error mode set') -ExpectMarkers @('target_*.txt', 'error_initial_*.txt', 'error_final_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

Invoke-Scenario 'SetErrorMode: watch running-thread APC restores the target mode' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    try {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' '--method=apc' '--verify' '--linger=1' '--verbose'
        $loaderExit = $LASTEXITCODE
        $initial = Get-ErrorModeMarkerValue 'initial'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "watch-initial=$initial watch-final=$final baseline=$script:errorModeBaseline"
        Write-Output "watch-restored=$($final -eq $script:errorModeBaseline)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: all 1 queued APC load(s)',
    'the loader restores the target''s previous hard-error mode (0x',
    'watch-restored=True',
    'Injected:'
) -ExpectMarkers @('launcher_*.txt', 'target_*.txt', 'error_final_*.txt') -MinInjects 1 -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 25

# A running-thread APC pass with SEVERAL DLLs must keep the target's error
# mode suppressed until the LAST queued APC load returned. The first
# success must not restore the mode while the second ( broken ) DLL is still
# being loaded; only after both completion flags does the loader restore it.
Invoke-Scenario 'SetErrorMode: multi-DLL running-thread APC keeps suppression across the second load' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $target = $null
    $loaderProc = $null
    $logFile = Join-Path $env:TEMP ("multi-apc-" + [guid]::NewGuid().ToString('N') + ".log")
    try {
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern 'error_final_*.txt' -TimeoutMs 5000
        Start-Sleep -Milliseconds 300
        $twoDllsAttach = "$(Join-Path $distTests64 'LoaderTestDll.dll');$(Join-Path $distTestsAttach 'NotAPe.dll')"
        $loaderArgs = @(
            "--attach=$($target.Id)",
            "--dll=$twoDllsAttach",
            '--method=apc',
            '--bootstrap=LoaderTestBootstrap',
            '--verbose'
        )
        $loaderProc = Start-Process -FilePath $loader -ArgumentList $loaderArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
        $bootstrapMarker = Wait-MarkerFile -Pattern 'bootstrap_*.txt' -TimeoutMs 8000
        $midMode = -1
        if ($null -ne $bootstrapMarker) {
            # The first DLL loaded and was bootstrapped; the loader is now
            # verifying the second ( broken ) DLL, which takes up to 5 s.
            Start-Sleep -Milliseconds 400
            $midMode = Get-ErrorModeMarkerValue 'final'
        }
        $finished = $loaderProc.WaitForExit(20000)
        if (-not $finished) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
        $loaderExit = if ($finished) { $loaderProc.ExitCode } else { -1 }
        Start-Sleep -Milliseconds 300
        $final = Get-ErrorModeMarkerValue 'final'
        $logText = Get-Content $logFile -Raw -ErrorAction SilentlyContinue
        if ($logText) { Write-Output $logText }
        Write-Output "multi-apc-mid-mode=$midMode multi-apc-final=$final multi-apc-exit=$loaderExit"
        Write-Output "multi-apc-quiet-during-second=$($midMode -eq 0x8001)"
        Write-Output "multi-apc-restored=$($final -eq 2)"
        $global:LASTEXITCODE = $loaderExit
    }
    finally {
        if ($null -ne $loaderProc) { try { if (-not $loaderProc.HasExited) { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -ne $target) { try { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } catch {} }
        Remove-Item $logFile, "$logFile.err" -Force -ErrorAction SilentlyContinue
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
    }
} -ExpectInOutput @(
    'SetErrorMode: all 2 queued APC load(s)',
    'multi-apc-quiet-during-second=True',
    'multi-apc-restored=True',
    'multi-apc-exit=4'
) -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt', 'error_final_*.txt') -ExpectExitCode 4 -MaxSeconds 35

function Get-MarkerTextByPid {
    param([int]$ProcessId, [string]$Kind)
    $file = Join-Path $markerDir "${Kind}_${ProcessId}.txt"
    if (Test-Path -LiteralPath $file) { return (Get-Content -LiteralPath $file -Raw).Trim() }
    return ''
}

# A classic QueueUserAPC queued on a non-alertable thread is still pending when
# the loader's bounded completion wait expires. The loader must NOT restore the
# target's hard-error mode then: the non-alertable phase ends with the quiet
# mode still active, the queued APC runs at the later alertable wait, the
# target-side completion guard restores the previous mode after the last load,
# and the loader cleans the completion stub up.
Invoke-Scenario 'SetErrorMode: classic APC after the 3 s wait keeps suppression until delayed execution' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $previousClassic = $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC
    $previousApcThread = $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = '1'
    $target = $null
    try {
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-spinms=11000', '-alertablewait=500', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "error_initial_$($target.Id).txt" -TimeoutMs 5000
        $spinTid = Wait-MarkerFile -Pattern "spintid_$($target.Id).txt" -TimeoutMs 5000
        if ($null -ne $spinTid) {
            $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = (Get-Content $spinTid.FullName -Raw).Trim()
        }
        Start-Sleep -Milliseconds 200
        & $loader "--attach=$($target.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--bootstrap=off' '--verbose'
        $attachExit = $LASTEXITCODE
        $finished = $target.WaitForExit(15000)
        Start-Sleep -Milliseconds 200
        $spinMode = Get-ErrorModeMarkerValue 'spin'
        $final = Get-ErrorModeMarkerValue 'final'
        $late = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'lateapc'
        Write-Output "classic-apc-exit=$attachExit classic-apc-target-finished=$finished"
        Write-Output "classic-apc-spin-mode=$spinMode classic-apc-final=$final"
        Write-Output "classic-apc-spin-suppressed=$($spinMode -eq 0x8001)"
        Write-Output "classic-apc-restored=$($final -eq 2)"
        Write-Output "classic-apc-late-loaded=$($late -match 'loaded=True')"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $target) { try { if (-not $target.HasExited) { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
        if ($null -eq $previousClassic) { Remove-Item Env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = $previousClassic }
        if ($null -eq $previousApcThread) { Remove-Item Env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $previousApcThread }
    }
} -ExpectInOutput @(
    'SetErrorMode: 1 of 1 queued APC load(s)',
    'did not confirm completion within 3000 ms',
    'keeping the target''s previous hard-error mode',
    'confirmed completion after',
    'APC load completion stub and flag were released after execution.',
    'only QUEUED',
    'classic-apc-target-finished=True',
    'classic-apc-spin-suppressed=True',
    'classic-apc-restored=True',
    'classic-apc-late-loaded=True'
) -ExpectAbsentInOutput @('Injected:', 'was released after the module load was confirmed') -ExpectMarkers @('target_*.txt', 'error_initial_*.txt', 'error_spin_*.txt', 'error_final_*.txt', 'lateapc_*.txt') -ExpectExitCode 4 -MaxSeconds 35

# The target loads the very DLL at the exact injected path itself while the
# queued classic APC is still parked on its non-alertable thread. The new module
# instance at the exact path must NOT be accepted ( and its path block must not
# be released ) before the queued APC reported completion; the later alertable
# wait runs the APC and the loader cleans up afterwards.
Invoke-Scenario 'running-thread APC does not accept a target self-load before queued completion' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $previousClassic = $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC
    $previousApcThread = $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = '1'
    $target = $null
    $dll = Join-Path $distTests64 'LoaderTestDll.dll'
    try {
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-spinms=2000', "-selfload=$dll", '-holdms=6000', '-alertablewait=500', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "error_initial_$($target.Id).txt" -TimeoutMs 5000
        $spinTid = Wait-MarkerFile -Pattern "spintid_$($target.Id).txt" -TimeoutMs 5000
        if ($null -ne $spinTid) {
            $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = (Get-Content $spinTid.FullName -Raw).Trim()
        }
        Start-Sleep -Milliseconds 200
        & $loader "--attach=$($target.Id)" "--dll=$dll" '--method=apc' '--bootstrap=off' '--verbose'
        $attachExit = $LASTEXITCODE
        $finished = $target.WaitForExit(15000)
        Start-Sleep -Milliseconds 200
        $selfLoad = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'selfload'
        $late = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'lateapc'
        $spinMode = Get-ErrorModeMarkerValue 'spin'
        $final = Get-ErrorModeMarkerValue 'final'
        Write-Output "selfload-module=$selfLoad"
        Write-Output "selfload-ok=$($selfLoad -match 'module=0x[1-9A-Fa-f]')"
        Write-Output "selfload-spin-suppressed=$($spinMode -eq 0x8001)"
        Write-Output "selfload-restored=$($final -eq 2)"
        Write-Output "selfload-late-loaded=$($late -match 'loaded=True')"
        Write-Output "selfload-exit=$attachExit selfload-target-finished=$finished"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $target) { try { if (-not $target.HasExited) { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
        if ($null -eq $previousClassic) { Remove-Item Env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = $previousClassic }
        if ($null -eq $previousApcThread) { Remove-Item Env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $previousApcThread }
    }
} -ExpectInOutput @(
    'is listed at the injected path',
    'waiting for the queued call before accepting the load or releasing its path block',
    'is loaded from the injected path',
    'but the queued APC did not confirm completion within the verification window',
    'the APC path block is retained',
    'is retained because execution of the APC was not confirmed',
    'all 1 queued APC load(s)',
    'APC load completion stub and flag were released after execution.',
    'selfload-ok=True',
    'selfload-spin-suppressed=True',
    'selfload-restored=True',
    'selfload-late-loaded=True',
    'selfload-exit=4',
    'selfload-target-finished=True'
) -ExpectAbsentInOutput @('Injected:', 'was released after the module load was confirmed') -ExpectMarkers @('target_*.txt', 'selfload_*.txt', 'lateapc_*.txt', 'error_spin_*.txt', 'error_final_*.txt') -ExpectExitCode 4 -MaxSeconds 30

# An earlier automatic loadlib/nt stage that timed out still completes its
# delayed LoadLibraryW after the loader fell back to the queued APC. The new
# module instance from that earlier stage must not be accepted as an APC
# success while the queued completion flag is still unset; the target only
# becomes alertable after the verification window, so the queued APC completion
# is observed later and the loader cleans up.
Invoke-Scenario 'auto pre-stage load that completes late is not accepted before queued APC completion' {
    $previousClassic = $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC
    $previousApcThread = $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID
    $previousTimeout = $env:STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS
    $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = '1'
    $env:STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS = '1000'
    $target = $null
    try {
        # The target holds the loader lock on purpose so the earlier loadlib/nt
        # stages time out while their remote threads stay pending. The held
        # lock also blocks a new remote thread's startup (the error-mode
        # suppression thread), so this scenario observes only the load
        # acceptance path and not the error-mode lifecycle.
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-lockloader=6000', '-holdms=6000', '-alertablewait=500') -PassThru -WindowStyle Hidden
        $spinTid = Wait-MarkerFile -Pattern "spintid_$($target.Id).txt" -TimeoutMs 5000
        $lockMarker = Wait-MarkerFile -Pattern "lock_$($target.Id).txt" -TimeoutMs 5000
        $lockText = if ($null -ne $lockMarker) { (Get-Content $lockMarker.FullName -Raw).Trim() } else { '' }
        if ($null -ne $spinTid) {
            $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = (Get-Content $spinTid.FullName -Raw).Trim()
        }
        & $loader "--attach=$($target.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=auto' '--bootstrap=off' '--verbose'
        $attachExit = $LASTEXITCODE
        $finished = $target.WaitForExit(15000)
        Start-Sleep -Milliseconds 200
        $late = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'lateapc'
        Write-Output "auto-lock-held=$($lockText -match 'held=True')"
        Write-Output "auto-late-loaded=$($late -match 'loaded=True')"
        Write-Output "auto-exit=$attachExit auto-target-finished=$finished"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $target) { try { if (-not $target.HasExited) { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -eq $previousClassic) { Remove-Item Env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = $previousClassic }
        if ($null -eq $previousApcThread) { Remove-Item Env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $previousApcThread }
        if ($null -eq $previousTimeout) { Remove-Item Env:STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_LOADLIB_TIMEOUT_MS = $previousTimeout }
    }
} -ExpectInOutput @(
    'Method loadlib failed',
    'trying nt as fallback',
    'Method nt failed',
    'trying apc as fallback',
    'is listed at the injected path',
    'waiting for the queued call before accepting the load or releasing its path block',
    'is loaded from the injected path',
    'but the queued APC did not confirm completion within the verification window',
    'the APC path block is retained',
    'is retained because execution of the APC was not confirmed',
    'auto-lock-held=True',
    'auto-late-loaded=True',
    'auto-exit=4',
    'auto-target-finished=True'
) -ExpectAbsentInOutput @('Injected:', 'was released after the module load was confirmed') -ExpectMarkers @('target_*.txt', 'lock_*.txt', 'unlock_*.txt', 'lateapc_*.txt') -ExpectExitCode 4 -MaxSeconds 30

# A forced APC thread ID that belongs to a different process must be rejected
# before OpenThread/QueueUserAPC; the foreign target has to stay alive and
# untouched, and the injection target's mode must be restored.
Invoke-Scenario 'forced APC thread ID from another process is rejected' {
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $previousClassic = $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC
    $previousApcThread = $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = '1'
    $foreign = $null
    $target = $null
    try {
        $foreign = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-spinms=2500', '-alertablewait=1000', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "spintid_$($foreign.Id).txt" -TimeoutMs 5000
        $foreignTid = (Get-Content (Join-Path $markerDir "spintid_$($foreign.Id).txt") -Raw).Trim()
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "target_$($target.Id).txt" -TimeoutMs 5000
        $null = Wait-MarkerFile -Pattern "error_initial_$($target.Id).txt" -TimeoutMs 5000
        $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $foreignTid
        & $loader "--attach=$($target.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--bootstrap=off' '--verbose'
        $attachExit = $LASTEXITCODE
        $foreignFinished = $foreign.WaitForExit(10000)
        $foreignExit = if ($foreignFinished) { $foreign.ExitCode } else { -1 }
        Start-Sleep -Milliseconds 400
        $targetFinal = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'error_final'
        $foreignFinal = Get-MarkerTextByPid -ProcessId $foreign.Id -Kind 'error_final'
        Write-Output "foreign-tid-exit=$attachExit foreign-tid-foreign-finished=$foreignFinished foreign-tid-foreign-exit=$foreignExit"
        Write-Output "foreign-tid-target-restored=$($targetFinal -eq '2')"
        Write-Output "foreign-tid-foreign-restored=$($foreignFinal -eq '2')"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $foreign) { try { if (-not $foreign.HasExited) { Stop-Process -Id $foreign.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -ne $target) { try { if (-not $target.HasExited) { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
        if ($null -eq $previousClassic) { Remove-Item Env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = $previousClassic }
        if ($null -eq $previousApcThread) { Remove-Item Env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $previousApcThread }
    }
} -ExpectInOutput @(
    'does not belong to target PID',
    'refusing to queue an APC into another process',
    'foreign-tid-exit=4',
    'foreign-tid-foreign-finished=True',
    'foreign-tid-foreign-exit=0',
    'foreign-tid-target-restored=True',
    'foreign-tid-foreign-restored=True'
) -ExpectAbsentInOutput @('Injected:', 'QueueUserAPC2 (special user APC)', 'classic QueueUserAPC') -ExpectMarkers @('target_*.txt', 'error_initial_*.txt', 'error_spin_*.txt', 'error_final_*.txt', 'lateapc_*.txt') -ExpectExitCode 4 -MaxSeconds 25

# Without the explicit test mode the same environment hooks are inert: the
# forced foreign thread ID and the forced classic path are both ignored, the
# loader uses a target thread and the special user APC, and the foreign target
# stays untouched. ( This suite globally enables the test mode; this scenario
# removes it for the launched loader process only. )
Invoke-Scenario 'APC test hooks are inert without the explicit test mode' {
    $previousMode = $env:STEAMSHIM_LOADER_TEST_MODE
    $previousTrack = $env:LOADERTEST_TRACK_ERRORMODE
    $previousClassic = $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC
    $previousApcThread = $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID
    $env:LOADERTEST_TRACK_ERRORMODE = '1'
    $foreign = $null
    $target = $null
    try {
        $foreign = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-spinms=3000', '-alertablewait=1000', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "spintid_$($foreign.Id).txt" -TimeoutMs 5000
        $foreignTid = (Get-Content (Join-Path $markerDir "spintid_$($foreign.Id).txt") -Raw).Trim()
        $target = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList @('-waitlong', '-errormode=2') -PassThru -WindowStyle Hidden
        $null = Wait-MarkerFile -Pattern "target_$($target.Id).txt" -TimeoutMs 5000
        $null = Wait-MarkerFile -Pattern "error_initial_$($target.Id).txt" -TimeoutMs 5000
        Remove-Item Env:STEAMSHIM_LOADER_TEST_MODE -ErrorAction SilentlyContinue
        $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = '1'
        $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $foreignTid
        & $loader "--attach=$($target.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--bootstrap=off' '--verbose'
        $attachExit = $LASTEXITCODE
        $foreignFinished = $foreign.WaitForExit(10000)
        $foreignExit = if ($foreignFinished) { $foreign.ExitCode } else { -1 }
        Start-Sleep -Milliseconds 400
        $targetFinal = Get-MarkerTextByPid -ProcessId $target.Id -Kind 'error_final'
        $foreignFinal = Get-MarkerTextByPid -ProcessId $foreign.Id -Kind 'error_final'
        Write-Output "hook-off-exit=$attachExit"
        Write-Output "hook-off-target-restored=$($targetFinal -eq '2')"
        Write-Output "hook-off-foreign-finished=$foreignFinished"
        Write-Output "hook-off-foreign-exit=$foreignExit"
        Write-Output "hook-off-foreign-restored=$($foreignFinal -eq '2')"
        $global:LASTEXITCODE = $attachExit
    }
    finally {
        if ($null -ne $foreign) { try { if (-not $foreign.HasExited) { Stop-Process -Id $foreign.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -ne $target) { try { if (-not $target.HasExited) { Stop-Process -Id $target.Id -Force -ErrorAction SilentlyContinue } } catch {} }
        if ($null -eq $previousMode) { Remove-Item Env:STEAMSHIM_LOADER_TEST_MODE -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_MODE = $previousMode }
        if ($null -eq $previousTrack) { Remove-Item Env:LOADERTEST_TRACK_ERRORMODE -ErrorAction SilentlyContinue }
        else { $env:LOADERTEST_TRACK_ERRORMODE = $previousTrack }
        if ($null -eq $previousClassic) { Remove-Item Env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_FORCE_CLASSIC_APC = $previousClassic }
        if ($null -eq $previousApcThread) { Remove-Item Env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID -ErrorAction SilentlyContinue }
        else { $env:STEAMSHIM_LOADER_TEST_APC_THREAD_ID = $previousApcThread }
    }
} -ExpectInOutput @(
    'QueueUserAPC2 (special user APC)',
    'hook-off-exit=0',
    'hook-off-target-restored=True',
    'hook-off-foreign-finished=True',
    'hook-off-foreign-exit=0',
    'hook-off-foreign-restored=True'
) -ExpectAbsentInOutput @('classic QueueUserAPC', 'does not belong to target PID') -ExpectMarkers @('target_*.txt', 'error_spin_*.txt', 'lateapc_*.txt', 'error_final_*.txt') -ExpectExitCode 0 -MaxSeconds 25

[void][LoaderTestErrorMode]::SetErrorMode($previousErrorMode)

# ---------------------------------------------------------------------------
# Debug path: the per-process HideModule configuration mapping must be released
# shortly after the shim marks it consumed, not only at EXIT_PROCESS.
# ---------------------------------------------------------------------------
function Get-HiddenMapName {
    param([int]$ProcessId)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes("SteamShim.IniMap.v1:$ProcessId")
        $hash = $sha.ComputeHash($bytes)
        $hex = ($hash[0..15] | ForEach-Object { $_.ToString('X2') }) -join ''
        return 'Local\' + $hex
    }
    finally {
        $sha.Dispose()
    }
}

function Test-HiddenMapOpen {
    param([string]$Name)
    try {
        $map = [IO.MemoryMappedFiles.MemoryMappedFile]::OpenExisting(
            $Name,
            [IO.MemoryMappedFiles.MemoryMappedFileRights]::Read
        )
        $map.Dispose()
        return $true
    }
    catch {
        return $false
    }
}

function Wait-HiddenMapReleased {
    param([string]$Name, [int]$TimeoutMs = 3000)
    $deadline = [DateTime]::UtcNow.AddMilliseconds($TimeoutMs)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (-not (Test-HiddenMapOpen $Name)) { return $true }
        Start-Sleep -Milliseconds 20
    }
    return $false
}

$hiddenDebugMapText = @"
[Misc]
HideModule=true

[Loader]
Bootstrap=off
"@

$debugRootReleaseMap = New-TestIniMap $hiddenDebugMapText
try {
    Invoke-Scenario 'debug root hidden map is released after shim consumption' {
        $previousConsume = $env:LOADERTEST_CONSUME_MAP
        $previousFast = $env:LOADERTEST_CONSUME_MAP_FAST
        $previousDelay = $env:LOADERTEST_CONSUME_MAP_DELAY_MS
        $env:LOADERTEST_CONSUME_MAP = '1'
        Remove-Item Env:LOADERTEST_CONSUME_MAP_FAST -ErrorAction SilentlyContinue
        $env:LOADERTEST_CONSUME_MAP_DELAY_MS = '2500'
        $logFile = Join-Path $env:TEMP ("hidden-debug-root-" + [guid]::NewGuid().ToString('N') + ".log")
        $loaderProc = $null
        $targetPid = 0
        try {
            $loaderArgs = @(
                "--exe=$(Join-Path $distTestsHiddenMap 'LoaderTestTarget.exe')",
                "--dll=$(Join-Path $distTestsHiddenMap 'SteamShim.dll')",
                '--debug',
                "--ini-map=$($debugRootReleaseMap.Name)",
                '--bootstrap=off',
                '--verbose',
                '--args=-waitlong'
            )
            $loaderProc = Start-Process -FilePath $loader -ArgumentList $loaderArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
            $targetMarker = Wait-MarkerFile -Pattern 'target_*.txt' -TimeoutMs 8000
            if ($null -ne $targetMarker) {
                $targetPid = [int]($targetMarker.BaseName -replace '^target_', '')
            }
            $mapName = if ($targetPid -gt 0) { Get-HiddenMapName $targetPid } else { '' }
            $presentBefore = if ($targetPid -gt 0) { Test-HiddenMapOpen $mapName } else { $false }
            Write-Output "root-target-pid=$targetPid root-map-present-before-consumption=$presentBefore"
            $mapMarker = Wait-MarkerFile -Pattern 'map_*.txt' -TimeoutMs 8000
            $released = $false
            $aliveAfterRelease = $false
            if ($targetPid -gt 0 -and $null -ne $mapMarker) {
                $released = Wait-HiddenMapReleased $mapName 3000
                $aliveAfterRelease = $null -ne (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)
            }
            Write-Output "root-map-consumed=$($null -ne $mapMarker) root-map-released=$released root-target-alive-after-release=$aliveAfterRelease"
            try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {}
            $null = $loaderProc.WaitForExit(10000)
            if (-not $loaderProc.HasExited) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            $logText = Get-Content $logFile -Raw -ErrorAction SilentlyContinue
            if ($logText) { Write-Output $logText }
            $global:LASTEXITCODE = 0
        }
        finally {
            if ($null -ne $targetPid -and $targetPid -gt 0) { try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {} }
            if ($null -ne $loaderProc) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            Remove-Item $logFile, "$logFile.err" -Force -ErrorAction SilentlyContinue
            if ($null -eq $previousConsume) { Remove-Item Env:LOADERTEST_CONSUME_MAP -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP = $previousConsume }
            if ($null -eq $previousFast) { Remove-Item Env:LOADERTEST_CONSUME_MAP_FAST -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP_FAST = $previousFast }
            if ($null -eq $previousDelay) { Remove-Item Env:LOADERTEST_CONSUME_MAP_DELAY_MS -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP_DELAY_MS = $previousDelay }
        }
    } -ExpectInOutput @(
        'root-map-present-before-consumption=True',
        'root-map-consumed=True',
        'root-map-released=True',
        'root-target-alive-after-release=True',
        'was released after the shim marked it consumed'
    ) -ExpectMarkers @('target_*.txt', 'map_*.txt') -ExpectAbsentInOutput @('was not marked consumed') -ExpectExitCode 0 -MaxSeconds 25
}
finally {
    Close-TestIniMap $debugRootReleaseMap
}

$debugChildReleaseMap = New-TestIniMap $hiddenDebugMapText
try {
    Invoke-Scenario 'debug child hidden map is released after shim consumption while the child is alive' {
        $previousConsume = $env:LOADERTEST_CONSUME_MAP
        $previousFast = $env:LOADERTEST_CONSUME_MAP_FAST
        $previousDelay = $env:LOADERTEST_CONSUME_MAP_DELAY_MS
        $previousLifetime = $env:LOADERTEST_TARGET_LIFETIME_MS
        $env:LOADERTEST_CONSUME_MAP = '1'
        Remove-Item Env:LOADERTEST_CONSUME_MAP_FAST -ErrorAction SilentlyContinue
        $env:LOADERTEST_CONSUME_MAP_DELAY_MS = '2000'
        $env:LOADERTEST_TARGET_LIFETIME_MS = '7000'
        $logFile = Join-Path $env:TEMP ("hidden-debug-child-" + [guid]::NewGuid().ToString('N') + ".log")
        $loaderProc = $null
        $targetPid = 0
        try {
            $loaderArgs = @(
                "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')",
                "--dll=$(Join-Path $distTestsHiddenMap 'SteamShim.dll')",
                '--inject=LoaderTestTarget.exe',
                '--debug',
                "--ini-map=$($debugChildReleaseMap.Name)",
                '--bootstrap=off',
                '--verbose',
                "--args=$distTestsHiddenMap"
            )
            $loaderProc = Start-Process -FilePath $loader -ArgumentList $loaderArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
            $targetMarker = Wait-MarkerFile -Pattern 'target_*.txt' -TimeoutMs 10000
            if ($null -ne $targetMarker) {
                $targetPid = [int]($targetMarker.BaseName -replace '^target_', '')
            }
            $mapName = if ($targetPid -gt 0) { Get-HiddenMapName $targetPid } else { '' }
            $presentBefore = if ($targetPid -gt 0) { Test-HiddenMapOpen $mapName } else { $false }
            Write-Output "child-target-pid=$targetPid child-map-present-before-consumption=$presentBefore"
            $mapMarker = Wait-MarkerFile -Pattern 'map_*.txt' -TimeoutMs 8000
            $released = $false
            $aliveAfterRelease = $false
            if ($targetPid -gt 0 -and $null -ne $mapMarker) {
                $released = Wait-HiddenMapReleased $mapName 3000
                $aliveAfterRelease = $null -ne (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)
            }
            Write-Output "child-map-consumed=$($null -ne $mapMarker) child-map-released=$released child-target-alive-after-release=$aliveAfterRelease"
            $finished = $loaderProc.WaitForExit(20000)
            $loaderExit = if ($finished) { $loaderProc.ExitCode } else { -1 }
            if (-not $finished) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            Write-Output "child-loader-exit=$loaderExit"
            $logText = Get-Content $logFile -Raw -ErrorAction SilentlyContinue
            if ($logText) { Write-Output $logText }
            $global:LASTEXITCODE = $loaderExit
        }
        finally {
            if ($null -ne $loaderProc) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            Remove-Item $logFile, "$logFile.err" -Force -ErrorAction SilentlyContinue
            if ($null -eq $previousConsume) { Remove-Item Env:LOADERTEST_CONSUME_MAP -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP = $previousConsume }
            if ($null -eq $previousFast) { Remove-Item Env:LOADERTEST_CONSUME_MAP_FAST -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP_FAST = $previousFast }
            if ($null -eq $previousDelay) { Remove-Item Env:LOADERTEST_CONSUME_MAP_DELAY_MS -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_CONSUME_MAP_DELAY_MS = $previousDelay }
            if ($null -eq $previousLifetime) { Remove-Item Env:LOADERTEST_TARGET_LIFETIME_MS -ErrorAction SilentlyContinue }
            else { $env:LOADERTEST_TARGET_LIFETIME_MS = $previousLifetime }
        }
    } -ExpectInOutput @(
        'child-map-present-before-consumption=True',
        'child-map-consumed=True',
        'child-map-released=True',
        'child-target-alive-after-release=True',
        'child-loader-exit=0',
        'was released after the shim marked it consumed'
    ) -ExpectMarkers @('launcher_*.txt', 'target_*.txt', 'map_*.txt') -ExpectAbsentInOutput @('was not marked consumed') -ExpectExitCode 0 -MaxSeconds 30
}
finally {
    Close-TestIniMap $debugChildReleaseMap
}

$debugUnusedMap = New-TestIniMap $hiddenDebugMapText
try {
    Invoke-Scenario 'debug root hidden map is released when the root is not an injection target' {
        $logFile = Join-Path $env:TEMP ("hidden-debug-unused-" + [guid]::NewGuid().ToString('N') + ".log")
        $loaderProc = $null
        $targetPid = 0
        try {
            $loaderArgs = @(
                "--exe=$(Join-Path $distTestsHiddenMap 'LoaderTestTarget.exe')",
                "--dll=$(Join-Path $distTestsHiddenMap 'SteamShim.dll')",
                '--inject=NoSuchTarget.exe',
                '--debug',
                "--ini-map=$($debugUnusedMap.Name)",
                '--bootstrap=off',
                '--verbose',
                '--args=-waitlong'
            )
            $loaderProc = Start-Process -FilePath $loader -ArgumentList $loaderArgs -PassThru -WindowStyle Hidden -RedirectStandardOutput $logFile -RedirectStandardError "$logFile.err"
            $targetMarker = Wait-MarkerFile -Pattern 'target_*.txt' -TimeoutMs 8000
            if ($null -ne $targetMarker) {
                $targetPid = [int]($targetMarker.BaseName -replace '^target_', '')
            }
            $mapName = if ($targetPid -gt 0) { Get-HiddenMapName $targetPid } else { '' }
            Start-Sleep -Milliseconds 300
            $stillOpen = if ($targetPid -gt 0) { Test-HiddenMapOpen $mapName } else { $true }
            $alive = if ($targetPid -gt 0) { $null -ne (Get-Process -Id $targetPid -ErrorAction SilentlyContinue) } else { $false }
            Write-Output "unused-root-target-pid=$targetPid unused-root-map-open=$stillOpen unused-root-target-alive=$alive"
            try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {}
            $null = $loaderProc.WaitForExit(10000)
            if (-not $loaderProc.HasExited) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            $logText = Get-Content $logFile -Raw -ErrorAction SilentlyContinue
            if ($logText) { Write-Output $logText }
            $global:LASTEXITCODE = 0
        }
        finally {
            if ($null -ne $targetPid -and $targetPid -gt 0) { try { Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue } catch {} }
            if ($null -ne $loaderProc) { try { Stop-Process -Id $loaderProc.Id -Force -ErrorAction SilentlyContinue } catch {} }
            Remove-Item $logFile, "$logFile.err" -Force -ErrorAction SilentlyContinue
        }
    } -ExpectInOutput @(
        'unused-root-map-open=False',
        'unused-root-target-alive=True',
        'HideModule: per-process configuration mapping created for PID',
        'is not an injection target'
    ) -ExpectMarkers @('target_*.txt') -ExpectExitCode 0 -MaxSeconds 20
}
finally {
    Close-TestIniMap $debugUnusedMap
}

# ---------------------------------------------------------------------------
# Debug/log files: the loader itself only writes a log when --log ( or the INI
# key Log, including one delivered through --ini-map ) explicitly asks for it.
# HideModule must not create implicit debug/log files; an explicit --log stays
# allowed. The shim-side trace (SHIM_DEBUG_LOG) is created outside the loader.
# ---------------------------------------------------------------------------
$noLogMapText = @"
[Misc]
HideModule=true

[Loader]
Bootstrap=off
"@
$noLogMap = New-TestIniMap $noLogMapText
try {
    Invoke-Scenario 'HideModule=true without --log creates no loader debug/log files' {
        $before = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Push-Location $distTestsNoLog
        try {
            & $loader "--exe=$(Join-Path $distTestsNoLog 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsNoLog 'LoaderTestDll.dll')" "--ini-map=$($noLogMap.Name)" '--linger=1' '--verbose'
            $loaderExit = $LASTEXITCODE
        }
        finally {
            Pop-Location
        }
        $after = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Write-Output "no-log-files-unchanged=$($before -eq $after) files=$after"
        $global:LASTEXITCODE = $loaderExit
    } -ExpectInOutput @('no-log-files-unchanged=True', 'Injected:') -ExpectMarkers @('target_*.txt') -ExpectAbsentMarkers @('*.log') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

    Invoke-Scenario 'HideModule=true --debug without --log creates no loader debug/log files' {
        $before = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Push-Location $distTestsNoLog
        try {
            & $loader "--exe=$(Join-Path $distTestsNoLog 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsNoLog 'LoaderTestDll.dll')" '--debug' "--ini-map=$($noLogMap.Name)" '--verbose'
            $loaderExit = $LASTEXITCODE
        }
        finally {
            Pop-Location
        }
        $after = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Write-Output "debug-no-log-files-unchanged=$($before -eq $after) files=$after"
        $global:LASTEXITCODE = $loaderExit
    } -ExpectInOutput @('debug-no-log-files-unchanged=True', 'Injected:') -ExpectMarkers @('target_*.txt') -ExpectAbsentMarkers @('*.log') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20

    $explicitLog = Join-Path $env:TEMP ("loader-explicit-" + [guid]::NewGuid().ToString('N') + ".log")
    try {
        Invoke-Scenario 'HideModule=true with an explicit --log still writes the log' {
            Remove-Item $explicitLog -Force -ErrorAction SilentlyContinue
            & $loader "--exe=$(Join-Path $distTestsNoLog 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsNoLog 'LoaderTestDll.dll')" "--ini-map=$($noLogMap.Name)" "--log=$explicitLog" '--linger=1'
            $loaderExit = $LASTEXITCODE
            $exists = Test-Path $explicitLog
            $hasInjected = $false
            if ($exists) {
                $logText = Get-Content $explicitLog -Raw -ErrorAction SilentlyContinue
                $hasInjected = $logText -match 'Injected:'
            }
            Write-Output "explicit-log-exists=$exists explicit-log-has-injected=$hasInjected"
            $global:LASTEXITCODE = $loaderExit
        } -ExpectInOutput @('explicit-log-exists=True', 'explicit-log-has-injected=True', 'Injected:') -ExpectMarkers @('target_*.txt') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20
    }
    finally {
        Remove-Item $explicitLog -Force -ErrorAction SilentlyContinue
    }
}
finally {
    Close-TestIniMap $noLogMap
}

$noDebugFileMapFalse = New-TestIniMap @"
[Misc]
HideModule=false

[Loader]
Bootstrap=off
"@
try {
    Invoke-Scenario 'HideModule=false without --log keeps the previous no-file behavior' {
        $before = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Push-Location $distTestsNoLog
        try {
            & $loader "--exe=$(Join-Path $distTestsNoLog 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsNoLog 'LoaderTestDll.dll')" "--ini-map=$($noDebugFileMapFalse.Name)" '--linger=1' '--verbose'
            $loaderExit = $LASTEXITCODE
        }
        finally {
            Pop-Location
        }
        $after = (@(Get-ChildItem $distTestsNoLog -File | ForEach-Object { $_.Name }) | Sort-Object) -join '|'
        Write-Output "nonhidden-no-log-files-unchanged=$($before -eq $after) files=$after"
        $global:LASTEXITCODE = $loaderExit
    } -ExpectInOutput @('nonhidden-no-log-files-unchanged=True', 'Injected:') -ExpectMarkers @('target_*.txt') -ExpectAbsentMarkers @('*.log') -MaxInjects 1 -ExpectExitCode 0 -MaxSeconds 20
}
finally {
    Close-TestIniMap $noDebugFileMapFalse
}

Write-Host ""
if ($script:Failed -gt 0) {
    Write-Host "RESULT: $script:Failed scenario(s) FAILED" -ForegroundColor Red
    exit 1
}
Write-Host "RESULT: all scenarios passed" -ForegroundColor Green
exit 0
