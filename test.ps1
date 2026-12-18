#requires -Version 7.0
<#
.SYNOPSIS
    Run the SteamShim verification suites.
.DESCRIPTION
    Without a mode switch the full verification pipeline runs. The other
    switches select a smaller suite; only one mode can be selected at a time.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Quick,
    [switch]$Offline,
    [switch]$Live,
    [switch]$Stealth,
    [switch]$Loader,
    [switch]$Contract,
    [switch]$X86,
    [switch]$NoRestore,
    [switch]$SkipNativeSmoke,
    [switch]$CheckX86,
    [switch]$SkipX86,
    [switch]$KeepWork,
    [switch]$SkipPublish,
    [switch]$SkipFunctional,
    [string]$Tfm = 'net11.0'
)

$ErrorActionPreference = 'Stop'
$modeNames = @('Quick', 'Offline', 'Live', 'Stealth', 'Loader', 'Contract', 'X86')
$selectedModes = @($modeNames | Where-Object { $PSBoundParameters.ContainsKey($_) })
if ($selectedModes.Count -gt 1) {
    throw "Choose only one test mode: -$($selectedModes -join ', -')."
}
$mode = if ($selectedModes.Count -eq 1) { $selectedModes[0] } else { 'Full' }

$allowed = switch ($mode) {
    Full { @('Configuration', 'SkipNativeSmoke') }
    Quick { @('Configuration', 'NoRestore') }
    Offline { @('Configuration', 'NoRestore', 'CheckX86') }
    Live { @('SkipX86', 'KeepWork') }
    Stealth { @('SkipX86', 'KeepWork', 'SkipFunctional') }
    Loader { @('Configuration', 'Tfm', 'SkipPublish', 'KeepWork') }
    Contract { @() }
    X86 { @('Configuration') }
}
$common = @('Verbose', 'Debug', 'ErrorAction', 'WarningAction', 'InformationAction', 'ProgressAction',
    'ErrorVariable', 'WarningVariable', 'InformationVariable', 'OutVariable', 'OutBuffer', 'PipelineVariable')
$unsupported = @($PSBoundParameters.Keys | Where-Object {
        $_ -notin $allowed -and $_ -ne $mode -and $_ -notin $common
    })
if ($unsupported.Count -gt 0) {
    throw "The $mode test mode does not support: -$($unsupported -join ', -')."
}

Push-Location -LiteralPath $PSScriptRoot
try {
    switch ($mode) {
        Full {
            & (Join-Path $PSScriptRoot 'build\Verify.ps1') `
                -Configuration $Configuration -SkipNativeSmoke:$SkipNativeSmoke
        }
        Quick {
            & (Join-Path $PSScriptRoot 'tests\Check-Desktop.ps1') `
                -Configuration $Configuration -NoRestore:$NoRestore -Quick
        }
        Offline {
            & (Join-Path $PSScriptRoot 'tests\Check-Offline.ps1') `
                -Configuration $Configuration -NoRestore:$NoRestore -CheckX86:$CheckX86
        }
        Live {
            & (Join-Path $PSScriptRoot 'tests\Check-Shim.ps1') -SkipX86:$SkipX86 -KeepWork:$KeepWork
        }
        Stealth {
            & (Join-Path $PSScriptRoot 'tests\Check-Stealth.ps1') `
                -SkipX86:$SkipX86 -KeepWork:$KeepWork -SkipFunctional:$SkipFunctional
        }
        Loader {
            & (Join-Path $PSScriptRoot 'tests\Check-LoaderOptions.ps1') `
                -Configuration $Configuration -Tfm $Tfm -SkipPublish:$SkipPublish -KeepWork:$KeepWork
        }
        Contract {
            & (Join-Path $PSScriptRoot 'tests\Check-ContractVerifier.ps1')
        }
        X86 {
            & (Join-Path $PSScriptRoot 'tests\Check-ManagedX86.ps1') -Configuration $Configuration
        }
    }
} finally {
    Pop-Location
}
