#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Desktop', 'Offline')][string] $Suite,
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
$tests = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $tests "$Suite.slnf"
$options = @('--configuration', $Configuration, '--nologo')
if ($NoRestore) { $options += '--no-restore' }

& (Join-Path $tests 'Check-DesktopStages.ps1')
# The Core checks have a console entry point only. Build the whole graph once
# so the console host and all MSTest projects run against the same outputs.
if ($Suite -eq 'Offline') {
    dotnet build $solution @options
    if ($LASTEXITCODE -ne 0) { throw 'Offline build failed.' }
    dotnet run --project (Join-Path $tests 'SteamShim.Core.Tests') --configuration $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw 'Core checks failed.' }
    $options += '--no-build'
}

dotnet test $solution @options
if ($LASTEXITCODE -ne 0) { throw "$Suite tests failed." }
