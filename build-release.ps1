#requires -Version 7.0
# Build-Release: builds everything and assembles a clean, shareable folder
# release\ with exactly what end users need. The folder is EMPTIED FIRST -
# it is a pure build output and never accumulates stale files.
#
# Layout:
#   release\
#     SteamShimLoader.exe                    front door ( x64; delegates x86
#                                            targets to x86\ automatically )
#     SteamShim.dll / SteamShim.Overlay.dll  the x64 runtime set
#     SteamShim.ini                          documented configuration template
#     SteamShim.Launcher.exe / SteamShim.Configurator.exe ( optional GUI apps )
#     x86\  SteamShimLoader.exe, SteamShim.dll, SteamShim.Overlay.dll
#
# Internally it just drives the two proven pipelines:
#   build-all.ps1               -> core runtime set ( clean, correct x86 names )
#   build\Publish-Desktop.ps1   -> the standalone GUI apps
# The core release is produced even when the GUI build fails (warning only).

param(
    [switch]$SkipGui,     # assemble without the GUI apps
    [switch]$Zip          # additionally pack release\ into a versioned zip
)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
$release = Join-Path $repo 'release'

function Copy-Release([string]$Source, [string]$DestinationDir, [string]$DestinationName = $null) {
    if (-not (Test-Path -LiteralPath $Source)) {
        Write-Host "  MISSING (skipped): $Source" -ForegroundColor Yellow
        return
    }
    New-Item -ItemType Directory -Force -Path $DestinationDir | Out-Null
    $target =
        if ($DestinationName) { Join-Path $DestinationDir $DestinationName }
        else { Join-Path $DestinationDir (Split-Path $Source -Leaf) }
    Copy-Item -LiteralPath $Source -Destination $target -Force
    Write-Host ("  {0,10:N0} bytes  {1}" -f (Get-Item -LiteralPath $target).Length, $target.Substring($release.Length + 1))
}

Write-Host "=== SteamShim release build $(Get-Date -Format 'yyyy-MM-dd HH:mm') ===" -ForegroundColor Cyan

# --- 0) Empty the release folder FIRST: pure build output, never stale -------
if (Test-Path -LiteralPath $release) {
    Remove-Item -LiteralPath $release -Recurse -Force
    Write-Host "Emptied: $release"
}
New-Item -ItemType Directory -Force -Path $release | Out-Null

# --- 1) Core runtime set via the proven pipeline -------------------------------
Write-Host "`n[1/3] Building the core runtime set (build-all)..." -ForegroundColor Cyan
& (Join-Path $repo 'build-all.ps1')
if ($LASTEXITCODE -ne 0) { throw "build-all failed (exit $LASTEXITCODE)." }

# --- 2) GUI apps (best effort) -------------------------------------------------
$guiOk = $false
if (-not $SkipGui) {
    Write-Host "`n[2/3] Building the GUI apps (desktop publish)..." -ForegroundColor Cyan
    & (Join-Path $repo 'build\Publish-Desktop.ps1') -Application Both
    $guiOk = ($LASTEXITCODE -eq 0)
    if (-not $guiOk) {
        Write-Host "  GUI publish failed - assembling the release WITHOUT GUI apps." -ForegroundColor Yellow
    }
}
else {
    Write-Host "`n[2/3] GUI apps skipped (-SkipGui)." -ForegroundColor Yellow
}

# --- 3) Assemble the release folder ---------------------------------------------
Write-Host "`n[3/3] Assembling $release ..." -ForegroundColor Cyan

$distFix = Join-Path $repo 'artifacts\steamshim-dist'
$distLoader = Join-Path $repo 'artifacts\loader-dist'
$binMan = Join-Path $repo 'artifacts\managed\bin'

# x64 runtime set + front-door loader.
Copy-Release (Join-Path $distLoader 'SteamShimLoader.exe') $release
Copy-Release (Join-Path $distFix 'SteamShim.dll')          $release
Copy-Release (Join-Path $distFix 'SteamShim.Overlay.dll')  $release
Copy-Release (Join-Path $distFix 'SteamShim.ini')          $release

# x86 set: the sibling loader keeps its plain name INSIDE the x86 folder -
# the loader's sibling resolution probes x86\SteamShimLoader.exe first,
# SteamShimLoader.x86.exe beside itself as the classic fallback.
Copy-Release (Join-Path $distLoader 'SteamShimLoader.x86.exe') (Join-Path $release 'x86') 'SteamShimLoader.exe'
Copy-Release (Join-Path $distFix 'x86\SteamShim.dll')         (Join-Path $release 'x86')
Copy-Release (Join-Path $distFix 'x86\SteamShim.Overlay.dll')  (Join-Path $release 'x86')

# GUI apps straight into the release root.
if ($guiOk -or -not $SkipGui) {
    Copy-Release (Join-Path $binMan 'SteamShim.Launcher\Release\net11.0\SteamShim.Launcher.exe') $release
    Copy-Release (Join-Path $binMan 'SteamShim.Configurator\Release\net11.0\SteamShim.Configurator.exe') $release
}

# --- Summary ---------------------------------------------------------------------
$total = (Get-ChildItem $release -Recurse -File | Measure-Object Length -Sum).Sum
Write-Host ""
Write-Host "=== RELEASE READY ===" -ForegroundColor Green
Write-Host ("  Folder: {0}" -f $release)
Write-Host ("  Files:  {0}   ({1:N1} MB)" -f (Get-ChildItem $release -Recurse -File).Count, ($total / 1MB))
Get-ChildItem $release -Recurse -File | Sort-Object FullName | ForEach-Object {
    Write-Host ("    {0,8:N0} KB  {1}" -f ($_.Length / 1KB), $_.FullName.Substring($release.Length + 1))
}

if ($Zip) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmm'
    $zipPath = Join-Path $repo "release\SteamShim-$stamp.zip"
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    Compress-Archive -Path (Join-Path $release '*') -DestinationPath $zipPath
    Write-Host ("  Zip:     {0}  ({1:N1} MB)" -f $zipPath, ((Get-Item -LiteralPath $zipPath).Length / 1MB)) -ForegroundColor Green
}

exit 0
