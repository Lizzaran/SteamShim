#requires -Version 7.0
param(
    [ValidateSet('Launcher', 'Configurator', 'Both')][string] $Application = 'Both',
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DesktopStage.ps1')
. (Join-Path $PSScriptRoot 'DesktopSupport.ps1')

$options = @()
if ($NoRestore) { $options += '--no-restore' }
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    foreach ($app in Get-DesktopProject -Application $Application -Configuration $Configuration) {
        $release = $app.Executable
        $name = Split-Path -Leaf $release
        $dest = [IO.Directory]::CreateDirectory((Split-Path -Parent $release))
        $old = if (Test-Path -LiteralPath $release) { (Get-FileHash -LiteralPath $release).Hash }
        Clear-AbandonedDesktopStages $dest
        $staging = New-DesktopStage $dest
        try {
            $stage = $staging.Folder.FullName
            $candidate = Join-Path $stage $name
            dotnet publish $app.Project -c $Configuration -o $stage --nologo @options
            if ($LASTEXITCODE -ne 0) { throw "$name publish failed." }
            if (@(Get-ChildItem -LiteralPath $stage -Force).Count -ne 1 -or !(Test-Path -LiteralPath $candidate -PathType Leaf)) {
                throw "Expected only $name in publish output."
            }
            $digest = Invoke-DesktopWindowCheck -Project $app.Project -Executable $candidate -Configuration $Configuration
            if ($old -and (Get-FileHash -LiteralPath $release).Hash -ne $old) {
                throw "Another process updated $name during publish."
            }
            $hash = (Get-FileHash -LiteralPath $candidate).Hash
            [IO.File]::Move($candidate, $release, [bool]$old)
            if ((Get-FileHash -LiteralPath $release).Hash -ne $hash) { throw "Release verification failed for $name." }
            Write-Output "$name $($digest.Substring(0,8)) verified, $((Get-Item -LiteralPath $release).Length) bytes"
        } finally {
            Close-DesktopStage $dest $staging.Lease
        }
    }
} finally {
    Pop-Location
}
