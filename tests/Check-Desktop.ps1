#requires -Version 7.0
param([switch] $NoRestore, [switch] $CheckPackages, [switch] $SkipBenchmarks)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $root
try {
    & (Join-Path $PSScriptRoot 'Check-DesktopStages.ps1')
    $options = @()
    if ($NoRestore) {
        $options += '--no-restore'
    }
    dotnet test tests/DataChecks/DataChecks.csproj --configuration Release --nologo @options
    if ($LASTEXITCODE -ne 0) { throw 'Data checks failed.' }
    if (!$SkipBenchmarks) {
        dotnet run --no-build --no-restore -c Release --project tests/DataChecks -- --benchmark
        if ($LASTEXITCODE -ne 0) { throw 'Data performance checks failed.' }
    }
    if ($CheckPackages) {
        foreach ($project in 'tools/DesktopUI/DesktopUI.csproj','tests/DataChecks/DataChecks.csproj','src/SteamShim.Common/SteamShim.Common.csproj') {
            # The pinned static graphics packages are published as prerelease versions.
            $channel = @()
            if ($project -like 'tools/DesktopUI/*') {
                $channel += '--include-prerelease'
            }
            dotnet package list --project $project --outdated @channel @options
            if ($LASTEXITCODE -ne 0) { throw "Package check failed for $project" }
        }
    }

    foreach ($app in 'Launcher', 'Configurator') {
        $name = "SteamShim$app.GUI.exe"
        $source = Join-Path $root "artifacts/managed/bin/SteamShim.$app/Release/net11.0/$name"
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Publish the $app desktop application first. Missing $source"
        }
        # A separate empty folder makes accidental dependencies on adjacent files visible.
        $scratch = [System.IO.Directory]::CreateTempSubdirectory('SteamShim-Desktop-')
        $file = Join-Path $scratch.FullName $name
        try {
            Copy-Item -LiteralPath $source -Destination $file
            $digest = dotnet msbuild tools/DesktopUI/DesktopUI.csproj -t:DesktopFingerprint -getProperty:DesktopFingerprint "-p:UiMode=$app" -p:Configuration=Release -nologo
            if ($LASTEXITCODE -ne 0 -or $digest -notmatch '^[A-F0-9]{64}$') { throw 'Cannot fingerprint desktop inputs.' }
            $start = [System.Diagnostics.ProcessStartInfo]::new($file,'--ui-check')
            $start.WorkingDirectory = $scratch.FullName
            $start.WindowStyle = [System.Diagnostics.ProcessWindowStyle]::Hidden
            $start.UseShellExecute = $false
            $start.Environment['STEAMSHIM_TEST_BUILD'] = $digest
            $process = [System.Diagnostics.Process]::Start($start)
            try {
                if (-not $process.WaitForExit(30000)) { throw "$app did not finish its window check." }
                if ($process.ExitCode -in 0,43) { throw "$app is outdated. Publish the current sources." }
                if ($process.ExitCode -ne 44) { throw "$app failed its window check with code $($process.ExitCode)." }
                Write-Output "$name matched $($digest.Substring(0,8)) and passed the isolated window check."
            } finally {
                $process.Dispose()
            }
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
