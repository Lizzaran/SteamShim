#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Launcher', 'Configurator', 'Updater', 'Both', 'All')][string] $Application = 'All',
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $NoRestore,
    [switch] $PassThru
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'DesktopStage.ps1')
. (Join-Path $PSScriptRoot 'DesktopSupport.ps1')

$options = @()
if ($NoRestore) { $options += '--no-restore' }
Push-Location -LiteralPath (Split-Path -Parent $PSScriptRoot)
try {
    foreach ($app in Get-DesktopProject -Application $Application -Configuration $Configuration) {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $release = $app.Executable
        $name = Split-Path -Leaf $release
        $dest = [IO.Directory]::CreateDirectory((Split-Path -Parent $release))
        $previous = Get-Item -LiteralPath $release -ErrorAction SilentlyContinue
        $old = if ($previous) { (Get-FileHash -LiteralPath $release).Hash }
        Clear-AbandonedDesktopStages $dest
        $staging = New-DesktopStage $dest
        try {
            $stage = $staging.Folder.FullName
            $candidate = Join-Path $stage $name
            # Keep the success stream reserved for the verified project paths.
            dotnet publish $app.Project -c $Configuration -o $stage --nologo @options | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "$name publish failed." }
            if (@(Get-ChildItem -LiteralPath $stage -Force).Count -ne 1 -or !(Test-Path -LiteralPath $candidate -PathType Leaf)) {
                throw "Expected only $name in publish output."
            }
            $digest = Invoke-DesktopWindowCheck -Project $app.Project -Executable $candidate -Configuration $Configuration
            if ($old -and (Get-FileHash -LiteralPath $release).Hash -ne $old) {
                throw "Another process updated $name during publish."
            }
            $hash = (Get-FileHash -LiteralPath $candidate).Hash
            if ($hash -ne $old) {
                [IO.File]::Move($candidate, $release, [bool]$old)
                if ((Get-FileHash -LiteralPath $release).Hash -ne $hash) { throw "Release verification failed for $name." }
            }
            $size = (Get-Item -LiteralPath $release).Length
            $change = if (!$previous) { 'new' } elseif ($hash -eq $old) { 'unchanged' }
                else { '{0:+0.0;-0.0;0} KiB' -f (($size - $previous.Length) / 1KB) }
            Write-Host ('{0} {1} verified, {2:N2} MiB ({3}), {4:N1} s' -f
                $name, $digest.Substring(0,8), ($size / 1MB), $change, $timer.Elapsed.TotalSeconds)
            if ($PassThru) { $app }
        } finally {
            Close-DesktopStage $dest $staging.Lease
        }
    }
} finally {
    Pop-Location
}
