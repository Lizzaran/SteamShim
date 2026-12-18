#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore
)

# The Native x86 suite runs in a real 32-bit process and exercises the
# generated Thiscall adapters with the x86 stack-arity variants. It is kept
# out of the x64 solution because the generated calling convention changes
# with the target RID.
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    $name = 'SteamShim.Native.X86.Tests'
    $project = Join-Path $PSScriptRoot "$name/$name.csproj"
    if (!$NoRestore) {
        # Restore with the RID: Native's generated calling convention depends
        # on it, so its project.assets.json must contain the win-x86 target.
        dotnet restore $project --runtime win-x86 --force-evaluate
        if ($LASTEXITCODE -ne 0) { throw "Restore failed for $name." }
    }
    $options = @('--configuration', $Configuration, '--runtime', 'win-x86', '--self-contained', '--no-restore', '--nologo')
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
        throw "$name did not complete successfully in a 32-bit process."
    }
} finally {
    Pop-Location
}
