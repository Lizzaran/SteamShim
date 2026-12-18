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
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    $options = @('--configuration', $Configuration, '--runtime', 'win-x86', '--self-contained', '--no-restore', '--nologo')
    if ($DependenciesBuilt) { $options += '--no-dependencies' }
    foreach ($suite in 'Core', 'Shell') {
        $name = "SteamShim.$suite.Tests"
        $project = Join-Path $PSScriptRoot "$name/$name.csproj"
        if (!$DependenciesBuilt) {
            dotnet restore $project --force-evaluate
            if ($LASTEXITCODE -ne 0) { throw "Restore failed for $name." }
        }
        dotnet build $project @options
        if ($LASTEXITCODE -ne 0) { throw "Managed x86 build failed for $name." }
        $assembly = dotnet msbuild $project -nologo -p:Configuration=$Configuration -p:RuntimeIdentifier=win-x86 -getProperty:TargetPath
        if ($LASTEXITCODE -ne 0 -or $assembly -isnot [string] -or ![IO.Path]::IsPathFullyQualified($assembly)) {
            throw "Could not resolve the x86 build of $name."
        }
        $application = [IO.Path]::ChangeExtension($assembly, '.exe')
        $results = & $application
        $results
        if ($LASTEXITCODE -ne 0 -or $results -cnotcontains 'Test process architecture X86' -or !($results -cmatch '^PASS:')) {
            throw "$name did not complete successfully in a 32-bit x86 process."
        }
    }
    & (Join-Path $PSScriptRoot 'Check-NativeX86.ps1') -Configuration $Configuration
} finally {
    Pop-Location
}
