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
. (Join-Path $PSScriptRoot 'Shared\X86TestSupport.ps1')
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    $name = 'SteamShim.Native.X86.Tests'
    $project = Join-Path $PSScriptRoot "$name/$name.csproj"
    # Restore with the RID: Native's generated calling convention depends on
    # it, so its project.assets.json must contain the win-x86 target.
    Invoke-X86TestProject -Name $name -Project $project -Configuration $Configuration `
        -RestoreArguments @('--runtime', 'win-x86', '--force-evaluate') -SkipRestore:$NoRestore
} finally {
    Pop-Location
}
