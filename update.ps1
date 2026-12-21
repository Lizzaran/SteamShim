#requires -Version 7.0
<#
.SYNOPSIS
    Refresh the checked-in Steamworks SDK data and the generated sources.
.DESCRIPTION
    One-step update for a fresh checkout or a newly published Steamworks SDK:
    discover the live partner SDK list, download and verify missing archives,
    pin their hashes, rebuild the cache, import the partner history into the
    metadata catalog, regenerate the Native sources and run the full tests.
    It does not commit, tag or build release/.
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    # Reuse the already extracted partner cache; useful when the SDK files
    # come from disk or the network is unavailable.
    [switch]$SkipPartnerSync,
    [switch]$SkipTest,
    # A Netscape cookie jar or a raw "Cookie:" header for unattended sessions.
    [string]$CookieFile = ''
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$steamTools = Join-Path $root 'tools\steam-tools.ps1'
$steam = Join-Path $root 'steam.ps1'

function Assert-LastExitCode([string]$Step) {
    if ($LASTEXITCODE -ne 0) {
        throw "$Step failed with exit code $LASTEXITCODE."
    }
}

Push-Location -LiteralPath $root
try {
    if ($SkipPartnerSync) {
        if ($CookieFile) {
            throw '-CookieFile cannot be combined with -SkipPartnerSync.'
        }
        Write-Host 'Skipping partner SDK sync; using the existing extracted partner cache.'
    }
    else {
        if ($CookieFile) {
            $CookieFile = (Resolve-Path -LiteralPath $CookieFile -ErrorAction Stop).ProviderPath
            $session = @('--cookie-file', $CookieFile)
        }
        elseif (-not [string]::IsNullOrWhiteSpace($env:STEAM_PARTNER_COOKIE)) {
            $session = @()
        }
        else {
            $python = Get-Command python -ErrorAction SilentlyContinue
            if ($null -eq $python) {
                throw 'Python 3 must be on PATH to download the Steamworks partner SDKs.'
            }
            $null = & $python.Source -c 'import playwright' 2>$null
            if ($LASTEXITCODE -ne 0) {
                throw @'
The interactive Steamworks login needs Playwright.
Install it once in the Python environment used by the tools:
  python -m pip install playwright
  python -m playwright install chromium
Then rerun update.ps1. For an existing signed-in session use
  .\update.ps1 -CookieFile <cookie-jar-or-header-file>
or set STEAM_PARTNER_COOKIE for an unattended session, or reuse the
extracted cache with
  .\update.ps1 -SkipPartnerSync
'@
            }
            $session = @('--login')
        }

        Write-Host 'Refreshing the partner SDK inventory and archive cache (Steamworks login) ...'
        & $steamTools partner-sdk sync --all @session --write-inventory
        Assert-LastExitCode 'Partner SDK sync'
        & $steamTools partner-sdk extract --all
        Assert-LastExitCode 'Partner SDK extraction'
        & $steamTools partner-sdk metadata --all
        Assert-LastExitCode 'Partner SDK metadata report'
    }

    Write-Host 'Importing the complete partner history, regenerating metadata and interfaces ...'
    & $steam partner -Refresh -SkipTest
    Assert-LastExitCode 'Partner SDK import'

    if ($SkipTest) {
        Write-Host 'Skipping full verification (-SkipTest).'
    }
    else {
        # The verification suite compiles C fixtures with cl/link. A normal
        # PowerShell session does not put MSVC on PATH, so load the Visual
        # Studio developer environment (when one is installed) before testing.
        $buildSupport = Join-Path $root 'build\BuildSupport.ps1'
        if (Test-Path -LiteralPath $buildSupport -PathType Leaf) {
            . $buildSupport
            if (!(Initialize-CppBuildEnvironment)) {
                throw 'MSVC cl.exe/link.exe are not on PATH. Run update.ps1 from an x64 Visual Studio Developer PowerShell.'
            }
        }
        Write-Host 'Running full verification ...'
        & $steam test -Configuration $Configuration
        Assert-LastExitCode 'Full verification'
    }

    Write-Host ''
    Write-Host 'Update complete. The tree is ready for review and commit.'
    Write-Host 'Do not push or release before checking the generated diff; use .\release.ps1 to build release/.'
}
finally {
    Pop-Location
}
