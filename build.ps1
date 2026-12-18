#requires -Version 7.0
<#
.SYNOPSIS
    Build the SteamShim development distributions under artifacts\.
.DESCRIPTION
    Updates the x64/x86 runtime, loader and test fixtures without touching
    release\. For a finished package use release.ps1.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$SkipX86,
    [switch]$SkipGui
)

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    & (Join-Path $PSScriptRoot 'build\Publish-Distribution.ps1') `
        -Configuration $Configuration -SkipX86:$SkipX86 -SkipGui:$SkipGui
} finally {
    Pop-Location
}
