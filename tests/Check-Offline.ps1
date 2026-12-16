#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore,
    [switch] $CheckX86
)

# Local data, demo, editor and packaging tests only. No live client or published applications.
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    & (Join-Path $PSScriptRoot 'Shared/RunTests.ps1') -Suite Offline -Configuration $Configuration -NoRestore:$NoRestore
    if ($CheckX86) {
        & (Join-Path $PSScriptRoot 'Check-ManagedX86.ps1') -Configuration $Configuration -DependenciesBuilt
    }
    & (Join-Path $PSScriptRoot 'Check-Build.ps1')
    Write-Output 'PASS: Storage template, Core, demo, desktop and text-only packaging checks.'
} finally {
    Pop-Location
}
