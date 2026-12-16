#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore
)

# Local data, demo, editor and packaging tests only. No live client or published applications.
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    # The Shell tests open a private copy of config/SteamShim.ini with both readers.
    $options = @()
    if ($NoRestore) { $options += '--no-restore' }
    dotnet run --configuration $Configuration --project tests/SteamShim.Core.Tests @options
    if ($LASTEXITCODE -ne 0) { throw 'Core checks failed.' }
    dotnet test tests/SteamShim.Demo.Tests --configuration $Configuration --nologo @options
    if ($LASTEXITCODE -ne 0) { throw 'Demo checks failed.' }
    & (Join-Path $PSScriptRoot 'Check-Desktop.ps1') -Quick -Configuration $Configuration -NoRestore:$NoRestore
    & (Join-Path $PSScriptRoot 'Check-Build.ps1')
    Write-Output 'PASS: Storage template, Core, demo, desktop and text-only packaging checks.'
} finally {
    Pop-Location
}
