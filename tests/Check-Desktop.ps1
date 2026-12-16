#requires -Version 7.0
param([switch] $NoRestore, [switch] $CheckPackages, [switch] $SkipBenchmarks)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $root 'build/DesktopSupport.ps1')
Push-Location -LiteralPath $root
try {
    & (Join-Path $PSScriptRoot 'Check-DesktopStages.ps1')
    $desktopProjects = @(Get-DesktopProject)
    $options = @()
    if ($NoRestore) {
        $options += '--no-restore'
    }
    $suites = 'tests/SteamShim.Shell.Tests/SteamShim.Shell.Tests.csproj', 'tests/SteamShim.Launcher.Tests/SteamShim.Launcher.Tests.csproj'
    foreach ($suite in $suites) {
        dotnet test $suite --configuration Release --nologo @options
        if ($LASTEXITCODE -ne 0) { throw "Desktop tests failed in $suite." }
    }
    if (!$SkipBenchmarks) {
        dotnet run --no-build --no-restore -c Release --project tests/SteamShim.Launcher.Tests -- --benchmark
        if ($LASTEXITCODE -ne 0) { throw 'Desktop benchmarks failed.' }
    }
    if ($CheckPackages) {
        $projects = @($desktopProjects.Project) + $suites + @('src/SteamShim.Shell/SteamShim.Shell.csproj','src/SteamShim.Common/SteamShim.Common.csproj')
        foreach ($project in $projects) {
            # The pinned static graphics packages are published as prerelease versions.
            $channel = @()
            if ($project -in $desktopProjects.Project) {
                $channel += '--include-prerelease'
            }
            dotnet package list --project $project --outdated @channel @options
            if ($LASTEXITCODE -ne 0) { throw "Package check failed for $project" }
        }
    }

    foreach ($desktop in $desktopProjects) {
        $app = $desktop.Application
        $source = $desktop.Executable
        $name = Split-Path -Leaf $source
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Publish the $app desktop application first. Missing $source"
        }
        # A separate empty folder makes accidental dependencies on adjacent files visible.
        $scratch = [System.IO.Directory]::CreateTempSubdirectory('SteamShim-Desktop-')
        $file = Join-Path $scratch.FullName $name
        try {
            Copy-Item -LiteralPath $source -Destination $file
            $digest = Invoke-DesktopWindowCheck -Project $desktop.Project -Executable $file
            Write-Output "$name matched $($digest.Substring(0,8)) and passed the isolated window check."
            if ($app -eq 'Launcher') {
                $instance = [guid]::NewGuid().ToString('N')
                $arguments = @('--ui-check-instance', $instance)
                $one = Start-Process -FilePath $file -ArgumentList $arguments -WorkingDirectory $scratch.FullName -WindowStyle Hidden -PassThru
                try {
                    if (!$one.WaitForInputIdle(15000)) { throw 'First launcher did not initialize.' }
                    $two = Start-Process -FilePath $file -ArgumentList $arguments -WorkingDirectory $scratch.FullName -WindowStyle Hidden -PassThru
                    try {
                        if (!$two.WaitForExit(30000) -or $two.ExitCode -ne 12) { throw 'Second launcher was not redirected.' }
                        if (!$one.WaitForExit(30000) -or $one.ExitCode -ne 0) { throw 'Activation was not received.' }
                        Write-Output 'Single-instance check passed with two isolated launcher processes.'
                    } finally { $two.Dispose() }
                } finally { $one.Dispose() }
            }
        } finally {
            if (Test-Path -LiteralPath $file -PathType Leaf) { Remove-Item -LiteralPath $file }
            $scratch.Delete()
        }
    }
} finally {
    Pop-Location
}
