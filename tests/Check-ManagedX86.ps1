#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $DependenciesBuilt
)

# Both managed test projects declare win-x86 in RuntimeIdentifiers. The
# MSTest-based suites keep lock files ( RestorePackagesWithLockFile ), so a
# preceding x64 solution restore rewrites them to the win-x64 RID context and a
# locked x86 restore would fail with NU1004. Re-evaluate instead: the lock
# files settle to the win-x86 context for this run and the build stays green
# no matter which configuration ran last.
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
