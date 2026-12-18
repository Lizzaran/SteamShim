#requires -Version 7.0
<#
.SYNOPSIS
    Build SteamShim and replace release\ with the finished package.
.DESCRIPTION
    The previous release is kept until the new package has been assembled
    successfully. Use build.ps1 to update only artifacts\.
#>
[CmdletBinding()]
param(
    [switch]$SkipGui,
    [switch]$Zip,
    [switch]$Clean,
    [switch]$Strict
)

$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    & (Join-Path $PSScriptRoot 'build\New-Release.ps1') `
        -SkipGui:$SkipGui -Zip:$Zip -Clean:$Clean -Strict:$Strict
} finally {
    Pop-Location
}
