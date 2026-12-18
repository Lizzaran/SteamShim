#requires -Version 7.0
<#
.SYNOPSIS
    Build SteamShim. Use .\build-release.ps1 Help for tasks and options.
.DESCRIPTION
    The default task replaces release\ after the build succeeds.
    Use Build to keep the current release and only update artifacts\.
#>
[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Position = 0)]
    [ValidateSet('Release', 'Build', 'Test', 'Desktop', 'Demo', 'Format', 'Generate', 'Import', 'Help')]
    [string] $Task = 'Release',
    [switch] $Help,
    [switch] $Zip,
    [switch] $Clean,
    [switch] $Strict,
    [switch] $SkipGui,
    [switch] $SkipX86,
    [ValidateSet('Debug', 'Release')][string] $Configuration,
    [ValidateSet('Launcher', 'Configurator', 'Both')][string] $Application,
    [switch] $NoRestore,
    [switch] $Quick,
    [switch] $SkipNativeSmoke,
    [switch] $Check,
    [string] $SdkDirectory,
    [string] $Label,
    [switch] $SkipTest,
    [switch] $DryRun
)

$ErrorActionPreference = 'Stop'
if ($Help -or $Task -eq 'Help') {
    @'
Usage: .\build-release.ps1 [task] [options]

  Release  Replace release\ with the finished package (default).  -Zip -SkipGui -Clean -Strict
  Build    Update the distributions under artifacts\.              -SkipGui -SkipX86
  Test     Generate, format, build and run verification.            -SkipNativeSmoke
  Test -Quick  Run isolated editor and launcher tests without publishing desktop apps.
  Desktop  Publish and check desktop apps.                         -Application Launcher|Configurator|Both
  Demo     Build and verify the standalone x86 and x64 NativeAOT demo. -Clean -Check -Zip
  Format   Format source files or only check them.                 -Check
  Generate Regenerate sources and format the project.
  Import   Import a local SDK snapshot, derive ABI history and regenerate. -SdkDirectory <dir> -Label <label>
           -SkipTest regenerates without running the full verification; -DryRun inspects only.

Release -Clean uses a fresh compilation directory and leaves the normal cache intact.
Release -Zip archives only the files and folders staged for release.
Release -Strict requires all requested components, including both desktop apps unless skipped.
Demo reuses verified x64 and x86 output in artifacts/demo and artifacts/demo-x86. -Clean forces a new publish, -Check adds offline tests.
Build, Test and Desktop accept -Configuration Debug|Release (default Release).
Desktop, Test -Quick, Format and Generate accept -NoRestore after dependency restore.
Only Release replaces release\. Full Test and Generate can modify source files.
'@
    return
}

# Each task owns its defaults and rejects unsupported switches before doing work.
$scriptPath = switch ($Task) {
    Release  { 'build/New-Release.ps1' }
    Build    { 'build/Publish-Distribution.ps1' }
    Test     { if ($Quick) { 'tests/Check-Desktop.ps1' } else { 'build/Verify.ps1' } }
    Desktop  { 'build/Publish-Desktop.ps1' }
    Demo     { 'build/Publish-Demo.ps1' }
    Format   { 'build/Format.ps1' }
    Generate { 'build/Generate.ps1' }
    Import   { 'build/Import.ps1' }
}
$null = $PSBoundParameters.Remove('Task')
$null = $PSBoundParameters.Remove('Help')
Push-Location -LiteralPath $PSScriptRoot
$timer = [Diagnostics.Stopwatch]::StartNew()
try {
    & (Join-Path $PSScriptRoot $scriptPath) @PSBoundParameters
} finally {
    Pop-Location
    Write-Host ('{0} elapsed: {1:N1} s' -f $Task, $timer.Elapsed.TotalSeconds)
}
