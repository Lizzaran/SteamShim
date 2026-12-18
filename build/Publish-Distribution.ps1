# Release uses only the distributions. Development builds also publish test fixtures.

[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = "Release",
    [switch]$SkipX86,
    [switch]$SkipGui,
    [switch]$ForRelease
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
$managed = if ($env:ArtifactsRoot) { $env:ArtifactsRoot } else { Join-Path $repo 'artifacts/managed' }
$binMan = Join-Path $managed 'bin'
$distFix = Join-Path $repo "artifacts\steamshim-dist"
$distFix86 = Join-Path $distFix "x86"
$distLoader = Join-Path $repo "artifacts\loader-dist"
$distLauncherApp = Join-Path $repo "artifacts\launcher-dist"
$distLauncherBundle = Join-Path $distLauncherApp "bundle"

# NativeAOT link environment (like tests\SteamShim.Loader.Tests\run-loader-checks.ps1): if
# vswhere reports the classic VC.Tools component, publish plainly; otherwise MSVC
# and the Windows SDK are wired up manually via PATH/LIB/INCLUDE.
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$script:MsvcRoot = $null
$script:SdkRoot = $null
$script:SdkVer = $null
$hasClassicVc = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
if (-not $hasClassicVc) {
    $msvcLink = & $vswhere -latest -prerelease -products * -find 'VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe' |
        Sort-Object { [version]([IO.FileInfo]::new($_).Directory.Parent.Parent.Parent.Name) } -Descending | Select-Object -First 1
    if (-not $msvcLink) { throw 'No MSVC (link.exe) found - please install the C++ workload.' }
    $script:MsvcRoot = Split-Path (Split-Path (Split-Path (Split-Path $msvcLink)))  # bin\Hostx64\x64 -> MSVC root
    $script:SdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
    $script:SdkVer = (Get-ChildItem (Join-Path $script:SdkRoot 'Lib') -Directory | Where-Object { $_.Name -as [version] } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).Name
    Write-Host "MSVC: $($script:MsvcRoot), SDK: $($script:SdkVer) (environment mode)"
}
else {
    Write-Host "Classic VC.Tools component found - plain publish."
}

function Invoke-Dotnet([string[]]$ArgList) {
    # Capture dotnet stdout so it does not corrupt the return value of Publish-Aot
    # (otherwise an assignment would become a truthy array instead of $false); the
    # lines go to the console via Write-Host, and on failure the last lines are
    # included in the exception as the cause.
    $output = & dotnet @ArgList
    foreach ($line in $output) { Write-Host $line }
    if ($LASTEXITCODE -ne 0) {
        $tail = (@($output) | Select-Object -Last 15) -join [Environment]::NewLine
        throw "dotnet failed: $($ArgList -join ' ')$([Environment]::NewLine)$tail"
    }
}

# Single publish step: -BestEffort only reports failures and returns $false.
function Publish-Aot {
    param(
        [string]$Project,
        [string]$Rid,
        [switch]$BestEffort
    )
    $label = "$Project [$Rid]"
    try {
        if ($script:MsvcRoot) {
            $arch = if ($Rid -eq 'win-x86') { 'x86' } else { 'x64' }
            $env:PATH = "$($script:MsvcRoot)\bin\Hostx64\x64;$savedPath"
            $env:LIB = "$($script:MsvcRoot)\lib\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\ucrt\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\um\$arch"
            $env:INCLUDE = "$($script:MsvcRoot)\include;$($script:SdkRoot)\Include\$($script:SdkVer)\ucrt;$($script:SdkRoot)\Include\$($script:SdkVer)\um;$($script:SdkRoot)\Include\$($script:SdkVer)\shared;$($script:SdkRoot)\Include\$($script:SdkVer)\winrt;$($script:SdkRoot)\Include\$($script:SdkVer)\cppwinrt"
            Invoke-Dotnet @('publish', (Join-Path $repo $Project), '-c', $Configuration, '-r', $Rid, '-p:IlcUseEnvironmentalTools=true')
        }
        else {
            Invoke-Dotnet @('publish', (Join-Path $repo $Project), '-c', $Configuration, '-r', $Rid)
        }
        Write-Host "Publish OK: $label" -ForegroundColor Green
        return $true
    }
    catch {
        if ($BestEffort) {
            Write-Host "Publish SKIPPED: $label - $($_.Exception.Message)" -ForegroundColor Yellow
            return $false
        }
        throw
    }
}

# Single copy step. Optional inputs report failures without stopping the build.
function Copy-Artifact {
    param(
        [string]$Source,
        [string]$DestinationDir,
        [string]$DestinationName = (Split-Path -Leaf $Source),
        [switch]$BestEffort
    )
    try {
        if (-not (Test-Path -LiteralPath $Source)) { throw "Source missing: $Source" }
        New-Item -ItemType Directory -Force -Path $DestinationDir | Out-Null
        $destination = Join-Path $DestinationDir $DestinationName
        # Only Windows sharing and lock violations can clear during a short wait.
        $attempts = 0
        while ($true) {
            try {
                Copy-Item -LiteralPath $Source -Destination $destination -Force
                break
            }
            catch {
                $attempts++
                $cause = $_.Exception.GetBaseException()
                if ($attempts -ge 5 -or $cause -isnot [IO.IOException] -or
                    ($cause.HResult -band 0xffff) -notin 32,33) { throw }
                Start-Sleep -Milliseconds (200 * $attempts)
            }
        }
    }
    catch {
        if ($BestEffort) {
            Write-Host "Copy SKIPPED: $($_.Exception.Message)" -ForegroundColor Yellow
            return
        }
        throw
    }
}

function Get-PubDir([string]$ProjectName, [string]$Tfm, [string]$Rid) {
    Join-Path $binMan "$ProjectName\$Configuration\$Tfm\$Rid\publish"
}

function Show-DistSummary([string]$Root, [string]$Title) {
    Write-Host ""
    Write-Host "== $Title ==" -ForegroundColor Cyan
    if (-not (Test-Path -LiteralPath $Root)) {
        Write-Host "  (not present)"
        return
    }
    $total = 0
    Get-ChildItem $Root -Recurse -File | Sort-Object FullName | ForEach-Object {
        $total += $_.Length
        Write-Host ("  {0,10:N0} bytes  {1}" -f $_.Length, $_.FullName.Substring($Root.Length + 1))
    }
    Write-Host ("  {0,10:N0} bytes  TOTAL" -f $total)
}

# Only the development Build task needs the test fixtures.
function Publish-TestTargets {
    $distTests64 = Join-Path $distLoader "tests\x64"
    $distTests86 = Join-Path $distLoader "tests\x86"
    $distTestsIni = Join-Path $distLoader "tests\ini"

    # --- Test targets (best effort, failures only reported) ---
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestTarget' 'win-x64' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestTarget' 'win-x86' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestLauncher' 'win-x64' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestDll' 'win-x64' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestDll' 'win-x86' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\LoaderTestGui' 'win-x64' -BestEffort | Out-Null
    Publish-Aot 'tests\SteamShim.Loader.Tests\AttributeRepro' 'win-x64' -BestEffort | Out-Null

    $pubTarget64 = Get-PubDir 'LoaderTestTarget' 'net11.0' 'win-x64'
    $pubTarget86 = Get-PubDir 'LoaderTestTarget' 'net11.0' 'win-x86'
    $pubLauncher = Get-PubDir 'LoaderTestLauncher' 'net11.0' 'win-x64'
    $pubDll64 = Get-PubDir 'LoaderTestDll' 'net11.0' 'win-x64'
    $pubDll86 = Get-PubDir 'LoaderTestDll' 'net11.0' 'win-x86'
    $pubRepro = Get-PubDir 'AttributeRepro' 'net11.0' 'win-x64'
    # LoaderTestGui is best effort; the project is created on the fly and its TFM
    # is therefore unknown - the publish folder is located dynamically, not hard-coded.
    $pubGui = $null
    $guiConfigRoot = Join-Path $binMan "LoaderTestGui\$Configuration"
    if (Test-Path -LiteralPath $guiConfigRoot) {
        $pubGui = Get-ChildItem $guiConfigRoot -Directory |
            ForEach-Object { Join-Path $_.FullName 'win-x64\publish' } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
    }

    Copy-Artifact (Join-Path $pubTarget64 'LoaderTestTarget.exe') $distTests64 -BestEffort
    Copy-Artifact (Join-Path $pubLauncher 'LoaderTestLauncher.exe') $distTests64 -BestEffort
    Copy-Artifact (Join-Path $pubDll64 'LoaderTestDll.dll') $distTests64 -BestEffort
    if ($pubGui) {
        Copy-Artifact (Join-Path $pubGui 'LoaderTestGui.exe') $distTests64 -BestEffort
    }
    else {
        Write-Host "Copy SKIPPED: no LoaderTestGui publish folder found (project missing or publish failed)." -ForegroundColor Yellow
    }
    Copy-Artifact (Join-Path $pubRepro 'AttributeRepro.exe') $distTests64 -BestEffort
    Copy-Artifact (Join-Path $pubTarget86 'LoaderTestTarget.exe') $distTests86 -BestEffort
    Copy-Artifact (Join-Path $pubDll86 'LoaderTestDll.dll') $distTests86 -BestEffort

    # --- INI scenario folder: loader + target + DLL + SteamShim.ini ---
    Copy-Artifact (Join-Path $pubTarget64 'LoaderTestTarget.exe') $distTestsIni -BestEffort
    Copy-Artifact (Join-Path $pubDll64 'LoaderTestDll.dll') $distTestsIni -BestEffort
    Copy-Artifact (Join-Path $pubLoader64 'SteamShim.Loader.exe') $distTestsIni
    $iniPath = Join-Path $distTestsIni 'SteamShim.ini'
    if (Test-Path -LiteralPath $iniPath) {
        Write-Host "Untouched (already present): $iniPath"
    }
    else {
        New-Item -ItemType Directory -Force -Path $distTestsIni | Out-Null
        @"
[Loader]
Exe=LoaderTestTarget.exe
Dll=LoaderTestDll.dll
Verify=true
Linger=1
"@ | Set-Content $iniPath -Encoding UTF8
        Write-Host "Created: $iniPath"
    }
}

$savedPath, $savedLib, $savedInclude = $env:PATH, $env:LIB, $env:INCLUDE
try {
    # --- Mandatory builds (failure aborts) ---
    $null = Publish-Aot 'src\SteamShim.Native' 'win-x64'
    $null = Publish-Aot 'src\SteamShim.Overlay' 'win-x64'
    $null = Publish-Aot 'src\SteamShim.Loader' 'win-x64'
    $null = Publish-Aot 'src\SteamShim.Loader' 'win-x86'
    # --- Publish folders (TFMs: SteamShim.Overlay = net11.0-windows, rest = net11.0) ---
    $pubNative64 = Get-PubDir 'SteamShim.Native' 'net11.0' 'win-x64'
    $pubOverlay64 = Get-PubDir 'SteamShim.Overlay' 'net11.0-windows' 'win-x64'
    $pubLoader64 = Get-PubDir 'SteamShim.Loader' 'net11.0' 'win-x64'
    $pubLoader86 = Get-PubDir 'SteamShim.Loader' 'net11.0' 'win-x86'
    # --- Clean before assembling: stale files from earlier builds ( old
    # project names, wrongly named x86 copies ) would otherwise survive
    # beside the fresh output and mask packaging drift. ---
    foreach ($dist in @($distFix, $distFix86, $distLoader)) {
        if (Test-Path -LiteralPath $dist) {
            try {
                Get-ChildItem -LiteralPath $dist -File -ErrorAction Stop | Remove-Item -Force -ErrorAction Stop
            }
            catch {
                # Running games hold handles on the dist DLLs ( Overlay=true
                # loads SteamShim.Overlay.dll into every game process ). Without a
                # clear message this looks like a broken build.
                throw "Cannot clean '$dist': a running game still uses the distribution files. Stop the games launched by the matrix/tests and retry. ($($_.Exception.Message))"
            }
        }
        else {
            New-Item -ItemType Directory -Force -Path $dist | Out-Null
        }
    }

    # --- Finalize the native x64 DLL -----------------------------------------
    # finalize_pe.py patches the PE-level original export table ( ordinal-only
    # entries such as Breakpad_* ) into the published DLL - the same step
    # build\Verify.ps1 runs on its canonical output. Without it the dist and
    # release bundles would ship the raw name-only table instead of the full
    # contract. x86 stays raw BY DESIGN: the generated ABI glue is x64-only.
    $native64Dll = Join-Path $pubNative64 'SteamShim.dll'
    $native64Final = Join-Path $pubNative64 'SteamShim.final.dll'
    & python (Join-Path $repo 'tools\internal\finalize_pe.py') $native64Dll $native64Final
    if ($LASTEXITCODE -ne 0) {
        throw "finalize_pe.py failed for '$native64Dll' (exit $LASTEXITCODE)."
    }
    Move-Item -LiteralPath $native64Final -Destination $native64Dll -Force

    # --- Finalize the x64 overlay DLL ----------------------------------------
    # Release Overlay images expose the host API by ordinal only ( pinned 1..7
    # by finalize_overlay.py, no export names in the name table ). Native and
    # the C header checks resolve these ordinals, not names.
    $overlay64Dll = Join-Path $pubOverlay64 'SteamShim.Overlay.dll'
    $overlay64Final = Join-Path $pubOverlay64 'SteamShim.Overlay.final.dll'
    & python (Join-Path $repo 'tools\internal\finalize_overlay.py') $overlay64Dll $overlay64Final
    if ($LASTEXITCODE -ne 0) {
        throw "finalize_overlay.py failed for '$overlay64Dll' (exit $LASTEXITCODE)."
    }
    Move-Item -LiteralPath $overlay64Final -Destination $overlay64Dll -Force
    & python (Join-Path $repo 'tests\SteamShim.Overlay.Tests\verify_overlay_exports.py') $overlay64Dll
    if ($LASTEXITCODE -ne 0) {
        throw "verify_overlay_exports.py failed for '$overlay64Dll' (exit $LASTEXITCODE)."
    }

    # --- Bundle artifacts\steamshim-dist ---
    Copy-Artifact (Join-Path $pubNative64 'SteamShim.dll') $distFix
    Copy-Artifact (Join-Path $pubOverlay64 'SteamShim.Overlay.dll') $distFix
    # MinHook is linked statically: its BSD-2-Clause notice must accompany
    # every binary distribution.
    Copy-Artifact (Join-Path $repo 'dependencies\MinHook\LICENSE.txt') $distFix -DestinationName 'MinHook-LICENSE.txt'
    # Use one version-controlled template even when a stale publish folder contains an INI.
    $template = Join-Path $repo 'config\SteamShim.ini'
    Copy-Artifact $template $distFix
    $distIni = Join-Path $distFix 'SteamShim.ini'
    if ((Get-FileHash -LiteralPath $distIni).Hash -ne (Get-FileHash -LiteralPath $template).Hash) {
        throw 'Distribution INI does not match the template.'
    }

    # --- Bundle artifacts\loader-dist ---
    Copy-Artifact (Join-Path $pubLoader64 'SteamShim.Loader.exe') $distLoader
    Copy-Artifact (Join-Path $pubLoader86 'SteamShim.Loader.exe') $distLoader -DestinationName 'SteamShim.Loader.x86.exe'
    if (!$ForRelease) { Publish-TestTargets }

    # --- x86 best-effort steps (failures only reported, keep going) ---
    if (-not $SkipX86) {
        $okNative86 = Publish-Aot 'src\SteamShim.Native' 'win-x86' -BestEffort
        $okOverlay86 = Publish-Aot 'src\SteamShim.Overlay' 'win-x86' -BestEffort
        if ($okNative86) {
            $pubNative86 = Get-PubDir 'SteamShim.Native' 'net11.0' 'win-x86'
            # Name must stay SteamShim.dll INSIDE the x86 folder: loader,
            # bundle layout and matrix all expect x86\SteamShim.dll.
            Copy-Artifact (Join-Path $pubNative86 'SteamShim.dll') $distFix86 -BestEffort
        }
        else {
            Write-Host "x86 skipped: SteamShim.Native win-x86 failed." -ForegroundColor Yellow
        }
        if ($okOverlay86) {
            $pubOverlay86 = Get-PubDir 'SteamShim.Overlay' 'net11.0-windows' 'win-x86'
            $overlay86Dll = Join-Path $pubOverlay86 'SteamShim.Overlay.dll'
            $overlay86Final = Join-Path $pubOverlay86 'SteamShim.Overlay.final.dll'
            & python (Join-Path $repo 'tools\internal\finalize_overlay.py') $overlay86Dll $overlay86Final
            if ($LASTEXITCODE -ne 0) {
                throw "finalize_overlay.py failed for '$overlay86Dll' (exit $LASTEXITCODE)."
            }
            Move-Item -LiteralPath $overlay86Final -Destination $overlay86Dll -Force
            & python (Join-Path $repo 'tests\SteamShim.Overlay.Tests\verify_overlay_exports.py') $overlay86Dll
            if ($LASTEXITCODE -ne 0) {
                throw "verify_overlay_exports.py failed for '$overlay86Dll' (exit $LASTEXITCODE)."
            }
            Copy-Artifact $overlay86Dll $distFix86 -BestEffort
        }
        else {
            Write-Host "x86 skipped: SteamShim.Overlay win-x86 failed." -ForegroundColor Yellow
        }
        # The x86 shim reads SteamShim.ini from its own folder: without the
        # template beside x86\SteamShim.dll a 32-bit game has no config ( the
        # compatibility matrix adopts game INIs into this folder ).
        Copy-Artifact $template $distFix86
        $distIni86 = Join-Path $distFix86 'SteamShim.ini'
        if ((Get-FileHash -LiteralPath $distIni86).Hash -ne (Get-FileHash -LiteralPath $template).Hash) {
            throw 'x86 distribution INI does not match the template.'
        }
    }
    else {
        Write-Host "x86 best-effort steps disabled via -SkipX86."
    }

    # A release build publishes the applications itself so it can exclude a failed pair.
    $launcherExe = $null
    $configuratorExe = $null
    if (!$ForRelease -and !$SkipGui) {
        try {
            $apps = & (Join-Path $PSScriptRoot 'Publish-Desktop.ps1') -Configuration $Configuration -PassThru
            $launcherExe = ($apps | Where-Object Application -eq 'Launcher').Executable
            $configuratorExe = ($apps | Where-Object Application -eq 'Configurator').Executable
        } catch {
            Write-Warning "Skipping the GUI applications. $($_.Exception.Message)"
        }
    }
    if ($launcherExe) {
        Copy-Artifact $launcherExe $distLauncherApp
        Copy-Artifact (Join-Path $distFix 'MinHook-LICENSE.txt') $distLauncherBundle
        Copy-Artifact (Join-Path $pubLoader64 'SteamShim.Loader.exe') $distLauncherBundle
        Copy-Artifact (Join-Path $pubLoader86 'SteamShim.Loader.exe') $distLauncherBundle -DestinationName 'SteamShim.Loader.x86.exe'
        Copy-Artifact (Join-Path $pubNative64 'SteamShim.dll') $distLauncherBundle
        Copy-Artifact (Join-Path $pubOverlay64 'SteamShim.Overlay.dll') $distLauncherBundle
        # Standalone deployments copy the configurator beside the game so the
        # game folder keeps its own profile editor.
        if ($configuratorExe) {
            Copy-Artifact $configuratorExe $distLauncherBundle -DestinationName 'SteamShim.Configurator.exe'
        }
        # Only the current build may supply optional files. Retire the two known stale copies.
        $bundle86 = Join-Path $distLauncherBundle 'x86'
        foreach ($name in 'SteamShim.dll', 'SteamShim.Overlay.dll', 'SteamShim.ini') {
            $source = Join-Path $distFix86 $name
            $target = Join-Path $bundle86 $name
            if (!$SkipX86 -and (Test-Path -LiteralPath $source -PathType Leaf)) {
                Copy-Artifact $source $bundle86
            } elseif (Test-Path -LiteralPath $target -PathType Leaf) {
                Remove-Item -LiteralPath $target -Force
            }
        }
        # A neutral default INI ships only when the bundle has none.
        $bundleIni = Join-Path $distLauncherBundle 'SteamShim.ini'
        if (-not (Test-Path -LiteralPath $bundleIni)) {
            New-Item -ItemType Directory -Force -Path $distLauncherBundle | Out-Null
            @"
[Main]
RealAppId=480
FakeAppId=480

[Misc]
Overlay=true
HideModule=false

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

[Loader]
Method=auto
Verify=true
"@ | Set-Content $bundleIni -Encoding UTF8
            Write-Host "Created: $bundleIni"
        }
    }

    if (!$ForRelease) {
        Show-DistSummary $distFix "artifacts\steamshim-dist"
        Show-DistSummary $distLoader "artifacts\loader-dist"
        if ($launcherExe) { Show-DistSummary $distLauncherApp "artifacts\launcher-dist" }
    }
}
finally {
    $env:PATH, $env:LIB, $env:INCLUDE = $savedPath, $savedLib, $savedInclude
}

Write-Host "Distributions ready in artifacts\." -ForegroundColor Green
