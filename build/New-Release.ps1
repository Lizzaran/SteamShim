#requires -Version 7.0
[CmdletBinding()]
param([switch] $SkipGui, [switch] $Zip, [switch] $Clean, [switch] $Strict)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$destination = Join-Path $repo 'release'
. (Join-Path $PSScriptRoot 'Artifacts.ps1')
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
$layout = Get-ArtifactsLayout -RepositoryRoot $repo
$distFix = $layout.Runtime
$distLoader = $layout.Loader

function Copy-Release(
    [string] $Source,
    [string] $DestinationDir,
    [string] $DestinationName = (Split-Path -Leaf $Source),
    [switch] $Optional
) {
    if (!(Test-Path -LiteralPath $Source -PathType Leaf)) {
        if ($Strict -or !$Optional) { throw "Required release file missing: $Source" }
        Write-Warning "Missing optional file skipped: $Source"
        return
    }
    $null = [IO.Directory]::CreateDirectory($DestinationDir)
    Copy-Item -LiteralPath $Source -Destination (Join-Path $DestinationDir $DestinationName)
}

function Remove-ReleaseFolder([string] $Path) {
    if (![IO.Directory]::Exists($Path)) { return }
    $folder = Get-Item -LiteralPath $Path -Force
    if ($folder.Parent.FullName -ne $repo -or $folder.Name -notin ".release-$id", ".previous-$id", ".clean-$id" -or
        ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected temporary release path: $Path"
    }
    Remove-Item -LiteralPath $folder.FullName -Recurse -Force
}

function Assert-ReleaseArchitectures([string] $Root) {
    $peFiles = @(Get-ChildItem -LiteralPath $Root -Recurse -File |
        Where-Object { $_.Extension -in '.exe', '.dll' })
    if ($peFiles.Count -eq 0) { throw "Release contains no EXE or DLL files: $Root" }
    $x64Count = 0
    $x86Count = 0
    foreach ($file in $peFiles) {
        $relative = [IO.Path]::GetRelativePath($Root, $file.FullName)
        $isX86 = $relative -match '(^|[\\/])x86([\\/]|$)'
        $expected = if ($isX86) { 'x86' } else { 'x64' }
        Assert-PeArchitecture -Path $file.FullName -Expected $expected -Label ("release/" + ($relative -replace '\\', '/'))
        if ($isX86) { $x86Count++ } else { $x64Count++ }
    }
    Write-Host ("PE architectures verified: {0} x64, {1} x86, 0 mismatches" -f $x64Count, $x86Count)
}

# Build beside the destination. A failed build, copy or archive leaves the last release intact.
$id = [guid]::NewGuid().ToString('N')
$release = Join-Path $repo ".release-$id"
$previous = Join-Path $repo ".previous-$id"
$scratch = Join-Path $repo ".clean-$id"
$originalRoot = $env:ArtifactsRoot
$previousSizes = @{}
try {
    if ($Clean) {
        # Fresh bin/obj for every project in this invocation. Never erase the developer's output.
        $env:ArtifactsRoot = (New-Item -ItemType Directory -Path $scratch).FullName
        Write-Host 'Clean release using isolated build intermediates.'
    }
    # Publish outside the distribution step so a release never builds either app twice.
    Write-Host '[1/3] Building distributions' -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'Publish-Distribution.ps1') -ForRelease

    $apps = @()
    if ($SkipGui) {
        Write-Host '[2/3] Skipping desktop applications'
    } else {
        Write-Host '[2/3] Publishing desktop applications' -ForegroundColor Cyan
        try {
            $apps = @(& (Join-Path $PSScriptRoot 'Publish-Desktop.ps1') -PassThru)
            if ($apps.Count -ne 3) { throw 'Expected three verified desktop applications.' }
        } catch {
            if ($Strict) { throw }
            # Never fall back to files from a previous build or a partially published set.
            $apps = @()
            Write-Warning "Omitting all desktop applications. $($_.Exception.Message)"
        }
    }

    Write-Host '[3/3] Assembling release' -ForegroundColor Cyan
    $null = New-Item -ItemType Directory -Path $release
    # x64 runtime set + front-door loader.
    Copy-Release (Join-Path $distLoader 'SteamShim.Loader.exe') $release
    Copy-Release (Join-Path $distFix 'SteamShim.dll')          $release
    Copy-Release (Join-Path $distFix 'SteamShim.Overlay.dll')  $release
    Copy-Release (Join-Path $distFix 'SteamShim.ini')          $release

    # x86 set: the sibling loader keeps its plain name INSIDE the x86 folder -
    # the loader's sibling resolution probes x86\SteamShim.Loader.exe first,
    # SteamShim.Loader.x86.exe beside itself as the classic fallback.
    Copy-Release (Join-Path $distLoader 'SteamShim.Loader.x86.exe') (Join-Path $release 'x86') 'SteamShim.Loader.exe'
    Copy-Release (Join-Path $distFix 'x86\SteamShim.dll')         (Join-Path $release 'x86') -Optional
    Copy-Release (Join-Path $distFix 'x86\SteamShim.Overlay.dll') (Join-Path $release 'x86') -Optional

    foreach ($app in $apps) { Copy-Release $app.Executable $release }

    Assert-ReleaseArchitectures $release

    if ($Zip) {
        $version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
        if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a stable release version X.Y.Z.' }
        $archive = Join-Path $release "SteamShim-$version-win.zip"
        $contents = Get-ChildItem -LiteralPath $release
        Compress-Archive -LiteralPath $contents.FullName -DestinationPath $archive
        if ($apps.Count -eq 3) {
            $key = $env:STEAMSHIM_UPDATE_KEY
            if (!$key) { $key = Join-Path $env:LOCALAPPDATA 'SteamShim-Release/update-signing.pem' }
            if ((Test-Path -LiteralPath (Join-Path $PSScriptRoot 'UpdateSigning.pub')) -and (Test-Path -LiteralPath $key -PathType Leaf)) {
                & (Join-Path $PSScriptRoot 'Write-UpdateManifest.ps1') -Archive $archive -Version $version -KeyPath $key
            } elseif ($env:STEAMSHIM_UPDATE_KEY) {
                throw 'Missing update signing key or build/UpdateSigning.pub.'
            } else {
                Write-Warning 'Unsigned ZIP for manual installation only. Configure update signing before publishing.'
            }
        }
    }

    if (Test-Path -LiteralPath $destination) {
        $folder = Get-Item -LiteralPath $destination -Force
        if (!$folder.PSIsContainer -or ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected a regular release directory at $destination."
        }
        foreach ($file in Get-ChildItem -LiteralPath $destination -File -Recurse) {
            $previousSizes[[IO.Path]::GetRelativePath($destination, $file.FullName)] = $file.Length
        }
        [IO.Directory]::Move($destination, $previous)
    }
    try {
        [IO.Directory]::Move($release, $destination)
    } catch {
        if ([IO.Directory]::Exists($previous)) { [IO.Directory]::Move($previous, $destination) }
        throw
    }
} finally {
    if ($Clean) {
        $env:ArtifactsRoot = $originalRoot
        try { Remove-ReleaseFolder $scratch }
        catch { Write-Warning "Could not remove temporary build output: $($_.Exception.Message)" }
    }
    Remove-ReleaseFolder $release
}

try { Remove-ReleaseFolder $previous }
catch { Write-Warning "Could not remove the previous release at $previous. $($_.Exception.Message)" }
$files = @(Get-ChildItem -LiteralPath $destination -Recurse -File)
$bytes = ($files | Where-Object Extension -ne '.zip' | Measure-Object Length -Sum).Sum
Write-Host ('Release ready in {0} ({1:N2} MiB unpacked)' -f $destination, ($bytes / 1MB)) -ForegroundColor Green
foreach ($file in $files | Sort-Object FullName) {
    $relative = [IO.Path]::GetRelativePath($destination, $file.FullName)
    $delta = if ($previousSizes.ContainsKey($relative)) {
        '{0:+0.0;-0.0;0} KiB' -f (($file.Length - $previousSizes[$relative]) / 1KB)
    } else { 'new' }
    Write-Host ('  {0,9:N1} KiB  {1,14}  {2}' -f ($file.Length / 1KB), $delta, $relative)
}
