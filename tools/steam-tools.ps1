#requires -Version 7.0
<#
.SYNOPSIS
    Run the low-level SteamShim development tools through one entry point.
.DESCRIPTION
    The Python implementations live in tools\internal. Most development work
    uses the root entry point (steam.ps1), not this wrapper.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet(
        'abi-history',
        'import-catalog',
        'register-snapshot',
        'partner-sdk',
        'flat-registry',
        'finalize-pe',
        'finalize-overlay',
        'generate',
        'contract-verifier',
        'benchmark',
        'api-host',
        'help'
    )]
    [string]$Command = 'help',
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$Rest = @()
)

$ErrorActionPreference = 'Stop'
$internal = Join-Path $PSScriptRoot 'internal'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'build\BuildSupport.ps1')

if ($Command -eq 'help') {
    @'
Usage: .\tools\steam-tools.ps1 <command> [options]

  abi-history       Derive ABI and struct-layout evidence from SDK headers.
  import-catalog    Import interface versions from an SDK header directory.
  register-snapshot Persist a local SDK snapshot in the header cache.
  partner-sdk      Inventory, sync, download, extract and hash partner SDK archives.
  flat-registry     Extract/check a slot registry or regenerate the partner-SDK fallback.
  finalize-pe       Add ordinals and forwarders to a NativeAOT DLL.
  finalize-overlay  Hide Overlay export names and pin their ordinals.
  generate          Regenerate C# sources (modern, legacy and flat slot registry).
  contract-verifier Compare public .NET APIs with the saved snapshots.
  benchmark         Run the HookBench performance measurements.
  api-host          Run the diagnostic SteamApiHost.

All other arguments are passed to the selected tool.
For routine builds and tests use .\steam.ps1, .\build.ps1 or .\test.ps1.
'@ | Write-Host
    exit 0
}

function Invoke-PythonTool([string]$Name) {
    & python (Join-Path $internal $Name) @Rest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

function Invoke-DotnetTool([string]$Project) {
    & dotnet run --project (Join-Path $PSScriptRoot $Project) -- @Rest
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

switch ($Command.ToLowerInvariant()) {
    'abi-history'       { Invoke-PythonTool 'derive_abi_history.py' }
    'import-catalog'    { Invoke-PythonTool 'import_catalog.py' }
    'register-snapshot' { Invoke-PythonTool 'register_snapshot.py' }
    'partner-sdk'       { Invoke-PythonTool 'partner_sdk.py' }
    'flat-registry'     { Invoke-PythonTool 'generate_flat_registry.py' }
    'finalize-pe'       { Invoke-PythonTool 'finalize_pe.py' }
    'finalize-overlay'  { Invoke-PythonTool 'finalize_overlay.py' }
    'generate' {
        $root = Split-Path -Parent $PSScriptRoot
        Invoke-SourceGeneration $root
    }
    'contract-verifier' { Invoke-DotnetTool 'ContractVerifier' }
    'benchmark'         { Invoke-DotnetTool 'HookBench' }
    'api-host'          { Invoke-DotnetTool 'SteamApiHost' }
}
