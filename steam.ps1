#requires -Version 7.0
<#
.SYNOPSIS
    Single entry point for SteamShim build, test and release commands.
.DESCRIPTION
    Routes a command to the dedicated script and forwards all remaining
    arguments unchanged. Run "steam.ps1 help" for the command list.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Command = 'help',
    [switch]$Help,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Rest = @()
)

$ErrorActionPreference = 'Stop'
$commands = [ordered]@{
    build      = 'build.ps1'
    test       = 'test.ps1'
    release    = 'release.ps1'
    update     = 'update.ps1'
    desktop    = 'build\Publish-Desktop.ps1'
    demo       = 'build\Publish-Demo.ps1'
    format     = 'build\Format.ps1'
    generate   = 'build\Generate.ps1'
    import     = 'build\Import.ps1'
    partner    = 'build\Import-PartnerSdk.ps1'
    tools      = 'tools\steam-tools.ps1'
}

if ($Help -or $Command -in 'help', '-h', '--help', '?') {
    @'
Usage: .\steam.ps1 <command> [options]

  update       Refresh partner SDKs, metadata and generated sources (update.ps1)
  build        Build the development distributions in artifacts\   (build.ps1)
  test         Run the verification suites                      (test.ps1)
  release      Build and replace release\                       (release.ps1)
  desktop      Publish the desktop applications                 (-Application Launcher|Configurator|Updater|All)
  demo         Build and verify the standalone demo             (-Clean -Check -Zip)
  format       Format the sources                              (-Check checks only)
  generate     Regenerate generated sources and format the project
  import       Import a local SDK snapshot                     (-SdkDirectory <dir> -Label <label>)
  partner      Import cached partner SDK history                (-Version <label>... -SkipTest -Refresh)
  tools        Run a low-level development tool                (see tools\steam-tools.ps1 help)

Test modes for "test" (only one at a time; default is the full pipeline):
  -Quick       Launcher and Shell tests with isolated desktop checks
  -Offline     Offline suites; add -CheckX86
  -Live        Live shim checks against the demo and Steam
  -Stealth     Live stealth checks against the demo and Steam
  -Loader      Deterministic Loader option and INI checks
  -Contract    ContractVerifier command-line checks
  -X86         Managed Core/Shell and Native x86 suites

Options:
  build:   -Configuration Debug|Release  -SkipX86  -SkipGui
  release: -Zip  -Clean  -Strict  -SkipGui
  update:  -Configuration Debug|Release  -SkipPartnerSync  -SkipTest  -CookieFile <path>
  partner: -SdkRoot <dir>  -Version <label>...  -SkipTest  -Refresh  -DryRun
  test:    -Configuration Debug|Release  -NoRestore  -SkipNativeSmoke
           mode-specific: -CheckX86  -SkipX86  -KeepWork  -SkipPublish  -SkipFunctional
           Loader: -Tfm <target-framework>

Examples:
  .\update.ps1
  .\update.ps1 -SkipTest
  .\steam.ps1 build -SkipGui
  .\steam.ps1 test -Quick
  .\steam.ps1 test -Offline -CheckX86
  .\steam.ps1 release -Zip -Clean

The scripts build.ps1, test.ps1, release.ps1 and update.ps1 can also be called directly.
'@ | Write-Host
    exit 0
}

$key = $Command.ToLowerInvariant()
if (!$commands.Contains($key)) {
    Write-Host "Unknown command '$Command'. Run .\steam.ps1 help for the available commands." -ForegroundColor Red
    exit 1
}
$target = Join-Path $PSScriptRoot $commands[$key]
if (!(Test-Path -LiteralPath $target -PathType Leaf)) {
    throw "Missing command script: $target"
}

$pwsh = Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })
if (!(Test-Path -LiteralPath $pwsh -PathType Leaf)) { $pwsh = 'pwsh' }
& $pwsh -NoLogo -NoProfile -File $target @Rest
exit $LASTEXITCODE
