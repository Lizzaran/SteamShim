#requires -Version 7.0
<#
Entry point for the deterministic Loader option/INI checks.
See tests/SteamShim.Loader.Tests/run-loader-option-checks.ps1.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Tfm = 'net11.0',
    [switch]$SkipPublish,
    [switch]$KeepWork
)

$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'SteamShim.Loader.Tests\run-loader-option-checks.ps1') `
    -Configuration $Configuration -Tfm $Tfm -SkipPublish:$SkipPublish -KeepWork:$KeepWork
exit $LASTEXITCODE
