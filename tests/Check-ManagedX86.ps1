#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $DependenciesBuilt
)

# Both managed test projects declare win-x86 in RuntimeIdentifiers. Re-evaluate
# instead of reusing the preceding x64 restore: the assets files settle to the
# win-x86 context for this run and the build stays green no matter which
# configuration ran last. Test projects carry no package lock files, so only
# the Demo product keeps locked dependency graphs ( one per RID ).
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'Shared\X86TestSupport.ps1')
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    foreach ($suite in 'Core', 'Shell') {
        $name = "SteamShim.$suite.Tests"
        $project = Join-Path $PSScriptRoot "$name/$name.csproj"
        Invoke-X86TestProject -Name $name -Project $project -Configuration $Configuration -SkipRestore:$DependenciesBuilt -SkipDependencies:$DependenciesBuilt
    }
    & (Join-Path $PSScriptRoot 'Check-NativeX86.ps1') -Configuration $Configuration
} finally {
    Pop-Location
}
