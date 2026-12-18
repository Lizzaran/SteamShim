# End-to-end checks for SteamShim.Loader.
# Publishes the loader (x64/x86) plus test targets, assembles artifacts/loader-dist
# and runs injection scenarios. Exit code 0 = all scenarios passed.
# Run this suite NON-ELEVATED: an elevated loader correctly refuses the
# user-writable artifacts/loader-dist fixtures. The R3-L-07/R4-L-02 scenarios
# simulate an elevated token through STEAMSHIM_LOADER_TEST_ELEVATED=1 instead.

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
$markerDir = Join-Path $env:TEMP "SteamShim.Loader.Tests"
# R4-L-02 elevated scenarios: a trusted configuration file the unprivileged test
# user can read but not modify ( win.ini / hosts are owned by SYSTEM /
# Administrators, ACL read-only for Users ).
$trustedSystemIni = Join-Path $env:WINDIR "win.ini"
if (-not (Test-Path $trustedSystemIni)) {
    $trustedSystemIni = Join-Path $env:WINDIR "System32\drivers\etc\hosts"
}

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
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestSleep' 'win-x64'
}

function Get-PubDir([string]$ProjectName, [string]$Rid) {
    Join-Path $binMan "$ProjectName\$Configuration\$Tfm\$Rid\publish"
}

New-Item -ItemType Directory -Force -Path $dist, $distTests64, $distTests86, $distTestsIni, (Join-Path $distTestsSleep 'x86'), $distTestsW, $distTestsW2, $distTestsIni86, $distTestsAttach, $distTestsAppId, $distTestsChildDir, $distTestsChildOther, (Join-Path $distTestsMissingSib 'x86'), $distTestsRecover, $distTestsDecoy, $distTestsFakeShim, $distTestsHiddenMap, $distTestsHiddenSibling | Out-Null

Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x86') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.x86.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'SteamShim.Loader' 'win-x64') 'SteamShim.Loader.exe') (Join-Path $dist 'SteamShim.Loader.exe') -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestTarget' 'win-x64') 'LoaderTestTarget.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestLauncher' 'win-x64') 'LoaderTestLauncher.exe') $distTests64 -Force
Copy-Item (Join-Path $distTests64 'LoaderTestLauncher.exe') $distTestsChildDir -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsChildOther -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestGui' 'win-x64') 'LoaderTestGui.exe') $distTests64 -Force
Copy-Item (Join-Path (Get-PubDir 'LoaderTestDll' 'win-x64') 'LoaderTestDll.dll') $distTests64 -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTests64 'LoaderTestDll2.dll') -Force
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

# R2-L-03: an x86-only layout. The x86 loader sits in an x86\ subfolder while
# the x64 sibling one level up is MISSING; resolving "the sibling" must never
# yield the running executable itself.
Copy-Item (Join-Path $dist 'SteamShim.Loader.x86.exe') (Join-Path $distTestsMissingSib 'x86\SteamShim.Loader.exe') -Force

# R2-L-14: crash-recovery directory for a leftover steam_appid.txt backup.
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsRecover -Force
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') $distTestsRecover -Force

# R2-L-05: invalid file whose base name equals the debugged root executable -
# the module list contains that name from the main EXE, which must not count as
# a successfully injected module.
Set-Content (Join-Path $distTestsDecoy 'LoaderTestTarget.exe') 'this is not a PE image'

# R2-L-06: x86 DLL named SteamShim.dll without the required SteamShim_Attach
# export - the required bootstrap must fail.
Copy-Item (Join-Path $distTests86 'LoaderTestDll.dll') (Join-Path $distTestsFakeShim 'SteamShim.dll') -Force
Copy-Item (Join-Path $distTests86 'LoaderTestTarget.exe') $distTestsFakeShim -Force

# R2-L-12: x64 fake SteamShim.dll that consumes the per-process HideModule
# mapping only after 2.1 s ( beyond the old 2 s release timeout ).
Copy-Item (Join-Path $distTests64 'LoaderTestDll.dll') (Join-Path $distTestsHiddenMap 'SteamShim.dll') -Force
Copy-Item (Join-Path $distTests64 'LoaderTestTarget.exe') $distTestsHiddenMap -Force

# R5-L-02: cross-bitness sibling + HideModule + --verify. The x86 fake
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

function New-TestIniMap([string]$Text) {
    $payload = [Text.Encoding]::UTF8.GetBytes($Text)
    $capacity = 8 + $payload.Length
    $name = 'Local\SteamShim.LoaderTests.' + [Guid]::NewGuid().ToString('N')
    $file = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($name, $capacity)
    $view = $file.CreateViewAccessor(0, $capacity, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite)
    $header = [byte[]]::new(8)
    [BitConverter]::GetBytes([int]$payload.Length).CopyTo($header, 0)
    $view.WriteArray(0, $header, 0, 8)
    $view.WriteArray(8, $payload, 0, $payload.Length)
    $view.Flush()
    [pscustomobject]@{ Name = $name; File = $file; View = $view }
}

function Close-TestIniMap($Map) {
    if ($null -ne $Map) {
        $Map.View.Dispose()
        $Map.File.Dispose()
    }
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

# R2-L-01: two DLLs through apc / hijack on the suspended startup thread. Each
# pending DLL carries its own startup gate; both must be injected, bootstrapped
# and verified without the old 20-40 s gate timeouts or leaked gate handles.
$twoDlls = "$(Join-Path $distTests64 'LoaderTestDll.dll');$(Join-Path $distTests64 'LoaderTestDll2.dll')"
Invoke-Scenario 'R2-L-01: two DLLs via --method=apc (per-DLL startup gates)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=apc' '--bootstrap=LoaderTestBootstrap' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrap' executed", 'Verified:') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MinInjects 2 -MaxInjects 2 -MaxSeconds 25

Invoke-Scenario 'R2-L-01: two DLLs via --method=hijack (nested stubs, per-DLL gates)' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=hijack' '--bootstrap=LoaderTestBootstrap' '--verify' '--linger=1' '--verbose'
} -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrap' executed", 'Verified:') -ExpectMarkers @('target_*.txt', 'bootstrap_*.txt') -MinInjects 2 -MaxInjects 2 -MaxSeconds 25

# R2-L-03: x86-only layout ( no x64 sibling one level up ). The running x86
# loader must never be selected as its own sibling - expected usage error and
# no self-delegation chain.
Invoke-Scenario 'R2-L-03: missing x64 sibling is reported instead of self-delegation' {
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

# R2-L-03: an already-recursive loader start is refused through the inherited
# environment marker.
Invoke-Scenario 'R2-L-03: delegation depth marker stops recursive loader starts' {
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

# R2-L-06/R2-L-07: explicit bootstrap failures must fail the injection and
# suppress the "Injected:" success line ( direct, deferred APC and debug path ).
Invoke-Scenario 'R2-L-06: bootstrap return value 0 fails the direct injection' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap 'LoaderTestBootstrapZero' reported failure (return value 0)", 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

Invoke-Scenario 'R2-L-06: bootstrap timeout fails the direct injection' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--bootstrap=LoaderTestBootstrapSlow' '--linger=1'
} -ExpectInOutput @("Bootstrap 'LoaderTestBootstrapSlow'", 'did not finish (timeout)', 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 35

Invoke-Scenario 'R2-L-06: deferred apc bootstrap failure fails and suppresses Injected' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap: 'LoaderTestDll.dll' failed (ReturnedZero)", 'The deferred load/bootstrap did not complete', 'terminating the target') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

Invoke-Scenario 'R2-L-06: debug bootstrap failure suppresses Injected and returns exit 4' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--debug' '--bootstrap=LoaderTestBootstrapZero' '--linger=1'
} -ExpectInOutput @("Bootstrap: 'LoaderTestDll.dll' failed (ReturnedZero)") -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

Invoke-Scenario 'R2-L-06: x86 SteamShim.dll without required SteamShim_Attach export fails' {
    & $loader86 "--exe=$(Join-Path $distTestsFakeShim 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsFakeShim 'SteamShim.dll')" '--linger=1' '--verbose'
} -ExpectInOutput @("required export 'SteamShim_Attach' not found", "Bootstrap: 'SteamShim.dll' failed (ExportNotFound)", 'Injection into the main process failed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4

# R2-L-05: LoadLibraryW returns NULL, but a pre-existing same-named module (the
# main EXE has the injected file's base name) exists in the module list. It
# must not be accepted as the injected module.
Invoke-Scenario 'R2-L-05: debug loop rejects a pre-existing same-named module as load success' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=loadlib' '--linger=1'
} -ExpectInOutput @('LoadLibraryW returned NULL', 'same-named module') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# R2-L-14: a leftover backup from a crashed run is recovered before launch.
Invoke-Scenario 'R2-L-14: crashed-run steam_appid backup is recovered before launch' {
    $recoverAppId = Join-Path $distTestsRecover 'steam_appid.txt'
    Remove-Item $recoverAppId -Force -ErrorAction SilentlyContinue
    Remove-Item ($recoverAppId + '.steamshim-bak') -Force -ErrorAction SilentlyContinue
    Set-Content ($recoverAppId + '.steamshim-bak') '480'
    & $loader "--exe=$(Join-Path $distTestsRecover 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsRecover 'LoaderTestDll.dll')" '--linger=1'
} -ExpectInOutput @('Recovered leftover backup', 'Injected:') -ExpectMarkers @('target_*.txt', 'appid_*.txt') -MaxInjects 1

# R2-L-14: the deferred helper mode must only accept a fully qualified
# steam_appid.txt path, never an arbitrary .steamshim-bak rename.
Invoke-Scenario 'R2-L-14: restore helper rejects a non-steam_appid path' {
    $victim = Join-Path $env:TEMP ("steamshim-helper-victim-" + [guid]::NewGuid().ToString('N') + ".txt")
    $backup = "$victim.steamshim-bak"
    Set-Content $backup 'secret'
    & $loader '--restore-appid-after-exit' '12345' '1' $victim
    Write-Output "helper-exit=$LASTEXITCODE"
    Write-Output "victim-renamed=$(Test-Path $victim)"
    Remove-Item $backup -Force -ErrorAction SilentlyContinue
} -ExpectInOutput @('Invalid --restore-appid-after-exit invocation', 'helper-exit=2', 'victim-renamed=False') -ExpectExitCode 2

# R2-L-12: HideModule + Bootstrap=off + attach on x64. The fake SteamShim.dll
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
    Invoke-Scenario 'R2-L-12: hidden-map wait covers delayed shim consumption' {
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

# R3-L-01: debug APC must not accept a pre-existing same-named module (the
# main EXE base name equals the injected decoy file name) as load success.
Invoke-Scenario 'R3-L-01: debug APC rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=apc' '--linger=1'
} -ExpectInOutput @('NEW module instance') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# R3-L-01: same decoy case through the hijack stub (completion flag alone must
# not prove that LoadLibraryW succeeded).
Invoke-Scenario 'R3-L-01: debug hijack rejects a pre-existing same-named module' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--debug' '--method=hijack' '--linger=1'
} -ExpectInOutput @('NEW module instance') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# R3-L-02: debug children receive their OWN per-process HideModule mapping.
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
    Invoke-Scenario 'R3-L-02: debug child gets its own per-process hidden map' {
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

# R3-L-03: a failed per-process mapping in the debug ROOT must be handled:
# clear error, explicit termination of the DEBUG_PROCESS child, exit 4 instead
# of "Unexpected error"/99. The mapping name is redirected by the test hook to
# a pre-created mapping ( the real name is derived from an unpredictable PID ).
$collisionName = 'Local\SteamShim.LoaderTests.HiddenCollision.' + [Guid]::NewGuid().ToString('N')
$collisionFile = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($collisionName, 4096)
$rootMap = New-TestIniMap $debugMapText
try {
    Invoke-Scenario 'R3-L-03: debug root hidden-map failure is handled cleanly' {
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

# R3-L-04: two deferred DLLs whose cumulative time exceeds the old global 15 s
# budget. Only the FIRST bootstrap sleeps ( 16 s, inside the 20 s startup
# gate / 20 s bootstrap timeout ); the second module appears afterwards and
# must still get its own fresh budget.
$previousDelay = $env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS
$env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS = '16000'
try {
    Invoke-Scenario 'R3-L-04: deferred multi-DLL bootstrap beyond 15 s cumulative succeeds' {
        & $loader "--exe=$(Join-Path $distTests64 'LoaderTestTarget.exe')" "--dll=$twoDlls" '--method=apc' '--bootstrap=LoaderTestBootstrapDelayFirst' '--verify' '--linger=1' '--verbose'
    } -ExpectInOutput @('Injected:', "Bootstrap: 'LoaderTestBootstrapDelayFirst' executed", 'Verified:') -ExpectMarkers @('target_*.txt') -MinInjects 2 -MaxInjects 2 -ExpectExitCode 0 -MaxSeconds 35
}
finally {
    if ($null -eq $previousDelay) { Remove-Item Env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS -ErrorAction SilentlyContinue }
    else { $env:LOADERTEST_BOOTSTRAP_FIRST_DELAY_MS = $previousDelay }
}

# R3-L-05: a running-thread APC ( --attach, no startup gate, no deferred
# bootstrap ) must release its UTF-16 path block once the module load is
# confirmed by verification.
Invoke-Scenario 'R3-L-05: running-thread APC releases its path block after confirmed load' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--method=apc' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('Injected:', 'Verified:', 'was loaded as a new module instance from the injected path', 'Running-thread APC DLL path block', 'was released after the module load was confirmed') -ExpectMarkers @('target_*.txt') -ExpectExitCode 0 -MaxSeconds 25

# R3-L-05: if the running-thread APC does not demonstrably load the module,
# the path block is retained (the APC might still run later) instead of being
# freed under a pending call.
Invoke-Scenario 'R3-L-05: running-thread APC retains its path block when unconfirmed' {
    $p = Start-Process -FilePath (Join-Path $distTestsAttach 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsAttach 'NotAPe.dll')" '--method=apc' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('only QUEUED', 'Verification:', 'is retained because execution of the APC was not confirmed') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 25

# R4-L-01: a running-thread APC must not accept a pre-existing same-named
# module as load success. Here the target's own main EXE has the same file
# name as the injected decoy file (which is not a PE, so LoadLibraryW fails
# in the target). The loader must require the module to be listed under the
# EXACT injected path: exit 4, no "Injected:" and no bootstrap call.
Invoke-Scenario 'R4-L-01: running-thread APC rejects a pre-existing same-named module' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTestsDecoy 'LoaderTestTarget.exe')" '--method=apc' '--bootstrap=LoaderTestBootstrap' '--verify' '--verbose'
    $attachExit = $LASTEXITCODE
    try { if (-not $p.WaitForExit(20000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('is not loaded from the injected path', 'only QUEUED') -ExpectAbsentInOutput @('Injected:', 'Bootstrap:') -ExpectAbsentMarkers @('bootstrap_*.txt') -ExpectExitCode 4 -MaxSeconds 25

# R4-L-01: the explicit "already correctly loaded" case must still succeed by
# path identity: the second running-thread APC targets the very same file that
# is already loaded from that exact path ( LoadLibraryW returns the existing
# module; no NEW module instance appears ). Exit 0 / "Injected:" is allowed
# only because the full path matches - not because of the file name.
Invoke-Scenario 'R4-L-01: running-thread APC accepts an already-correctly-loaded DLL path' {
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

# R3-L-06: a wrong expected creation time must refuse the attach before any
# injection ( deterministic PID-identity check; no PID reuse required ).
Invoke-Scenario 'R3-L-06: attach with a mismatched creation time is refused' {
    $p = Start-Process -FilePath (Join-Path $distTests64 'LoaderTestTarget.exe') -ArgumentList '-waitlong' -PassThru -WindowStyle Hidden
    Start-Sleep -Milliseconds 600
    & $loader "--attach=$($p.Id)" "--dll=$(Join-Path $distTests64 'LoaderTestDll.dll')" '--expect-creation=1' '--method=loadlib' '--verify'
    $attachExit = $LASTEXITCODE
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch {}
    $global:LASTEXITCODE = $attachExit
} -ExpectInOutput @('does not match the expected identity', 'PID was reused') -ExpectAbsentInOutput @('Injected:') -ExpectExitCode 4 -MaxSeconds 20

# R3-L-06: the watch path delegates an x86 child to the sibling loader and
# carries the captured creation time along ( --expect-creation ). The sibling
# verifies the identity before its own PID-based work.
Invoke-Scenario 'R3-L-06: x86 child via sibling carries the process identity' {
    & $loader "--exe=$(Join-Path $distTests64 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTests86 'LoaderTestDll.dll')" '--inject=LoaderTestTarget.exe' "--args=$distTests86" '--linger=1' '--verbose'
} -ExpectInOutput @("Process identity for 'LoaderTestTarget.exe'", 'Passing expected process creation time', 'Injected (via SteamShim.Loader.x86.exe)') -ExpectMarkers @('launcher_*.txt', 'target_*.txt') -MaxSeconds 30

# R3-L-07 / S-01: elevated runs reject untrusted inputs. The test-only
# environment hook simulates an elevated token, so no administrator account is
# needed. The untrusted directory is explicitly made writable for BUILTIN\Users.
Invoke-Scenario 'R3-L-07: elevated loader refuses an untrusted DLL' {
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

Invoke-Scenario 'R3-L-07: elevated loader refuses an untrusted default INI' {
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

Invoke-Scenario 'R3-L-07: elevated loader does not search CWD for the DLL' {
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

Invoke-Scenario 'R3-L-07: elevated loader refuses an untrusted sibling loader' {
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

# R4-L-02: the elevated game inherits the working directory as its CWD.
# Trusted system exe + DLL + a trusted configuration file, but a directory the
# unprivileged user can modify as --workdir: the loader must refuse with exit 2
# before launching anything.
Invoke-Scenario 'R4-L-02: elevated loader refuses an untrusted working directory' {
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

# R4-L-02: the positive control - trusted system exe/DLL/config file and a
# trusted work directory must still launch and inject. This also proves the new
# workdir preflight does not reject a trusted directory.
Invoke-Scenario 'R4-L-02: elevated loader still starts with trusted files and workdir' {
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

# R4-L-02: elevated --debug validates child image paths. A trusted root
# (System32\cmd.exe) starts a child from a user-writable directory; the child
# would run with the inherited elevated token. The debugger must terminate it
# before its first instruction (no marker) instead of injecting into it, and
# the rejected injection attempt makes the run report exit code 4.
Invoke-Scenario 'R4-L-02: elevated debug terminates an untrusted child image' {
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

# R5-L-01: the elevated child trust check runs directly after FilterOk and
# BEFORE the creation-time and bitness/DLL filters. An untrusted x86 child is
# matched by --inject, but the configured DLL list contains only an x64 DLL:
# previously the empty "injectable" list returned before the trust check and
# the child kept running with the inherited elevated token. It must now be
# terminated before its first instruction; the refused attempt reports exit 4.
Invoke-Scenario 'R5-L-01: elevated debug terminates a bitness-mismatched untrusted child' {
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

# R5-L-01 positive control: a trusted child of a trusted elevated root still
# receives the trusted DLL. Both the root (cmd.exe) and the child (cmd.exe)
# match --inject, so two injections must be reported and the run exits 0.
Invoke-Scenario 'R5-L-01: elevated debug injects a trusted child image' {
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

# R5-L-02: cross-bitness sibling + HideModule + --verify. The fake x86
# SteamShim.dll's bootstrap removes the module from the PEB loader lists (the
# same effect as the real shim's [Misc] HideModule cloak). The x64 parent
# verifies the sibling's successful, identity-bound result and must not turn
# the deliberately absent module into a false "not loaded from the injected
# path" failure.
Invoke-Scenario 'R5-L-02: cross-bitness sibling + HideModule + --verify succeeds' {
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

# R5-L-02: the same hidden cross-bitness case with HideModule carried by the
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
    Invoke-Scenario 'R5-L-02: cross-bitness sibling + hidden ini-map + --verify succeeds' {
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

# R5-L-02 negative control: without the HideModule opt-in the parent's exact
# path verification still runs. The module is absent (the same fake bootstrap
# unlinks it), so the injection must be reported as failed - the exemption is
# limited to a module the loader knows is cloaked.
Invoke-Scenario 'R5-L-02: non-hidden sibling verification still requires the injected path' {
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

# R5-L-02: HideModule active must not mask a genuinely failed sibling
# injection. The sibling's bootstrap returns 0, so the sibling exits 4 and the
# parent must report the failure instead of accepting the sibling's result.
Invoke-Scenario 'R5-L-02: HideModule does not mask a failed sibling injection' {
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

# R5-L-02: the same hidden cross-bitness injection through the debug sibling
# path (DebugLoopInject) must succeed as well.
Invoke-Scenario 'R5-L-02: cross-bitness debug child + HideModule + --verify succeeds' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    & $loader "--exe=$(Join-Path $distTestsHiddenSibling 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--inject=LoaderTestTarget.exe' '--debug' '--verify' '--bootstrap=LoaderTestHideModule' '--verbose' "--args=$distTestsHiddenSibling"
} -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

# R5-L-02: and through the watch sibling path (InjectWatch).
Invoke-Scenario 'R5-L-02: cross-bitness watch child + HideModule + --verify succeeds' {
    @"
[Misc]
HideModule=true
"@ | Set-Content (Join-Path $distTestsHiddenSibling 'SteamShim.ini') -Encoding UTF8
    & $loader "--exe=$(Join-Path $distTestsHiddenSibling 'LoaderTestLauncher.exe')" "--dll=$(Join-Path $distTestsHiddenSibling 'SteamShim.dll')" '--inject=LoaderTestTarget.exe' '--verify' '--bootstrap=LoaderTestHideModule' '--verbose' "--args=$distTestsHiddenSibling" '--linger=1'
} -ExpectInOutput @('Injected (via SteamShim.Loader.x86.exe)', 'cloaked from the module lists by HideModule') -ExpectAbsentInOutput @('is not loaded from the injected path') -ExpectMarkers @('hidden_*.txt') -ExpectExitCode 0 -MaxSeconds 30

Write-Host ""
if ($script:Failed -gt 0) {
    Write-Host "RESULT: $script:Failed scenario(s) FAILED" -ForegroundColor Red
    exit 1
}
Write-Host "RESULT: all scenarios passed" -ForegroundColor Green
exit 0
