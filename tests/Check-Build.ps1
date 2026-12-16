#requires -Version 7.0
# Exercise the real entry point and release assembly with disposable, text-only inputs.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$start = $PWD.Path
$initialArtifacts = $env:ArtifactsRoot
$scratch = Join-Path ([IO.Path]::GetTempPath()) "SteamShim build $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $scratch

function Assert-Build([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
}

try {
    $build = New-Item -ItemType Directory -Path (Join-Path $scratch 'build')
    $tests = New-Item -ItemType Directory -Path (Join-Path $scratch 'tests')
    $entry = Join-Path $scratch 'build-release.ps1'
    $release = Join-Path $scratch 'release'
    Copy-Item -LiteralPath (Join-Path $root 'build-release.ps1') -Destination $entry
    Copy-Item -LiteralPath (Join-Path $root 'build/New-Release.ps1') -Destination $build
    @'
[CmdletBinding()]
param([switch] $SkipGui, [switch] $ForRelease, [switch] $SkipX86, [string] $Configuration)
if (!$ForRelease -and !$SkipGui) { throw 'Release did not suppress the development build.' }
if (Test-Path 'expect-clean') {
    if (!$ForRelease -or !(Test-Path -LiteralPath $env:ArtifactsRoot -PathType Container) -or
        (Split-Path -Leaf $env:ArtifactsRoot) -notmatch '^\.clean-[a-f0-9]{32}$') { throw 'Expected an isolated build.' }
    Set-Content -LiteralPath (Join-Path $env:ArtifactsRoot 'compiled') -Value 'fixture'
}
if (Test-Path 'fail-build') { throw 'Simulated build failure' }
foreach ($name in 'steamshim-dist/MinHook-LICENSE.txt','steamshim-dist/SteamShim.dll',
    'steamshim-dist/SteamShim.Overlay.dll','steamshim-dist/SteamShim.ini',
    'steamshim-dist/x86/SteamShim.dll','steamshim-dist/x86/SteamShim.Overlay.dll',
    'loader-dist/SteamShim.Loader.exe','loader-dist/SteamShim.Loader.x86.exe') {
    $null = New-Item -ItemType File -Path "artifacts/$name" -Value 'fixture' -Force
}
if (Test-Path 'incomplete') { Remove-Item -LiteralPath 'artifacts/steamshim-dist/SteamShim.ini' }
if (Test-Path 'missing-notice') { Remove-Item -LiteralPath 'artifacts/steamshim-dist/MinHook-LICENSE.txt' }
if (Test-Path 'missing-optional') { Remove-Item -LiteralPath 'artifacts/steamshim-dist/x86/SteamShim.Overlay.dll' }
'@ | Set-Content -LiteralPath (Join-Path $build 'Publish-Distribution.ps1')
    @'
[CmdletBinding()]
param([switch] $PassThru, [string] $Application = 'Both')
if ((Test-Path 'expect-clean') -and !(Test-Path -LiteralPath (Join-Path $env:ArtifactsRoot 'compiled'))) {
    throw 'Desktop publish did not use the isolated build directory.'
}
Add-Content -LiteralPath 'desktop.calls' -Value $Application
foreach ($app in 'Launcher','Configurator') {
    if ($app -eq 'Configurator' -and (Test-Path 'fail-desktop')) { throw 'Simulated desktop failure' }
    $file = New-Item -ItemType File -Path "apps/$app.exe" -Value 'current' -Force
    if ($PassThru) { [pscustomobject]@{ Executable = $file.FullName } }
}
'@ | Set-Content -LiteralPath (Join-Path $build 'Publish-Desktop.ps1')
    @'
[CmdletBinding()]
param([switch] $Quick, [switch] $NoRestore, [string] $Configuration)
if (!$Quick -or !$NoRestore -or $Configuration -ne 'Debug') { throw 'Incorrect quick test options.' }
'quick'
'@ | Set-Content -LiteralPath (Join-Path $tests 'Check-Desktop.ps1')
    @'
[CmdletBinding()]
param()
'full'
'@ | Set-Content -LiteralPath (Join-Path $build 'Verify.ps1')

    $null = & $entry Help
    Assert-Build ((& $entry Test) -eq 'full') 'Test did not select the full pipeline.'
    $quick = & $entry Test -Quick -NoRestore -Configuration Debug
    Assert-Build ($quick -eq 'quick') 'Quick tests did not select the desktop suites.'
    $rejected = $false
    try { & $entry Desktop -Zip } catch [System.Management.Automation.ParameterBindingException] { $rejected = $true }
    Assert-Build $rejected 'An invalid option was accepted.'
    & $entry Build -SkipGui
    Assert-Build (!(Test-Path -LiteralPath $release)) 'A non-release command created release/.'

    $cleanMarker = Join-Path $scratch 'expect-clean'
    $null = New-Item -ItemType File -Path $cleanMarker
    & $entry -Zip -Strict -Clean
    Assert-Build ($env:ArtifactsRoot -eq $initialArtifacts) 'Clean publish leaked a path into the caller.'
    $calls = Join-Path $scratch 'desktop.calls'
    Assert-Build ((Get-Content -LiteralPath $calls -Raw).Trim() -eq 'Both') 'Expected exactly one desktop publish.'
    $iniHash = (Get-FileHash -LiteralPath (Join-Path $scratch 'artifacts/steamshim-dist/SteamShim.ini')).Hash
    Assert-Build ((Get-FileHash -LiteralPath (Join-Path $release 'SteamShim.ini')).Hash -eq $iniHash) 'Release INI changed.'
    $noticeHash = (Get-FileHash -LiteralPath (Join-Path $scratch 'artifacts/steamshim-dist/MinHook-LICENSE.txt')).Hash
    Assert-Build ((Get-FileHash -LiteralPath (Join-Path $release 'MinHook-LICENSE.txt')).Hash -eq $noticeHash) 'Release notice changed.'
    $zip = Get-ChildItem -LiteralPath $release -Filter '*.zip'
    $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
    try {
        foreach ($file in 'Launcher.exe','Configurator.exe','SteamShim.ini') {
            Assert-Build ($null -ne $archive.GetEntry($file)) "Missing $file in the archive."
        }
        $notice = $archive.GetEntry('MinHook-LICENSE.txt').Open()
        try { Assert-Build ((Get-FileHash -InputStream $notice).Hash -eq $noticeHash) 'Archived notice changed.' }
        finally { $notice.Dispose() }
        $stream = $archive.GetEntry('SteamShim.ini').Open()
        try { Assert-Build ((Get-FileHash -InputStream $stream).Hash -eq $iniHash) 'Archived INI changed.' }
        finally { $stream.Dispose() }
    } finally { $archive.Dispose() }

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'fail-build')
    try { & $entry -Clean; throw 'Expected build failure.' } catch {
        if ($_.Exception.Message -ne 'Simulated build failure') { throw }
    }
    Assert-Build ($env:ArtifactsRoot -eq $initialArtifacts) 'Failed clean publish changed the caller environment.'
    Remove-Item -LiteralPath $cleanMarker
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'A failed build destroyed the previous release.'
    Remove-Item -LiteralPath (Join-Path $scratch 'fail-build')

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'incomplete')
    try { & $entry -SkipGui; throw 'Expected assembly failure.' } catch {
        if ($_.Exception.Message -notlike 'Required release file missing*') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'Incomplete output replaced the previous release.'
    Remove-Item -LiteralPath (Join-Path $scratch 'incomplete')

    $noticeMarker = Join-Path $scratch 'missing-notice'
    $null = New-Item -ItemType File -Path $noticeMarker
    try { & $entry -SkipGui; throw 'Expected missing notice failure.' } catch {
        if ($_.Exception.Message -notlike 'Required release file missing*MinHook-LICENSE.txt') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'Missing notice replaced the previous release.'
    Remove-Item -LiteralPath $noticeMarker

    $missing = Join-Path $scratch 'missing-optional'
    $null = New-Item -ItemType File -Path $missing
    try { & $entry -SkipGui -Strict; throw 'Expected strict packaging failure.' } catch {
        if ($_.Exception.Message -notlike 'Required release file missing*') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $zip.FullName) 'Strict mode replaced a complete package.'
    Remove-Item -LiteralPath $missing

    & $entry Release -SkipGui -Strict
    Assert-Build ((Get-Content -LiteralPath $calls -Raw).Trim() -eq 'Both') '-SkipGui published desktop applications.'
    Assert-Build (!(Test-Path -LiteralPath $zip.FullName)) 'A previous archive survived the release.'
    Assert-Build (!(Test-Path -LiteralPath (Join-Path $release 'Launcher.exe'))) '-SkipGui left an old desktop app.'

    $null = New-Item -ItemType File -Path (Join-Path $scratch 'fail-desktop')
    $marker = Join-Path $release 'previous.txt'
    Set-Content -LiteralPath $marker -Value 'keep until success'
    try { & $entry -Strict; throw 'Expected strict desktop failure.' } catch {
        if ($_.Exception.Message -ne 'Simulated desktop failure') { throw }
    }
    Assert-Build (Test-Path -LiteralPath $marker) 'Strict desktop failure deleted the previous release.'
    & $entry -WarningVariable warnings -WarningAction SilentlyContinue
    Assert-Build ("$warnings" -match 'Simulated desktop failure') 'Missing desktop warning.'
    foreach ($file in 'Launcher.exe','Configurator.exe') {
        Assert-Build (!(Test-Path -LiteralPath (Join-Path $release $file))) "Partial or stale $file in release/."
    }
    $leftovers = Get-ChildItem -LiteralPath $scratch -Force -Directory | Where-Object Name -Match '^\.(release|previous|clean)-'
    Assert-Build (!$leftovers) 'Temporary release folders were left behind.'
    Assert-Build ($start -eq $PWD.Path) 'The build changed the working directory.'
    Write-Output 'Build entry point and release checks passed.'
} finally {
    $resolved = (Resolve-Path -LiteralPath $scratch).ProviderPath
    if ($resolved -eq $scratch -and (Split-Path -Leaf $resolved) -match '^SteamShim build [a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
