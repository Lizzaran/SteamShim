#requires -Version 7.0

# The published single-file executables and the SDK apphosts use separate paths.
function Get-DesktopProject(
    [ValidateSet('Launcher', 'Configurator', 'Updater', 'Both', 'All')][string] $Application = 'All',
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release'
) {
    $root = Split-Path -Parent $PSScriptRoot
    foreach ($app in 'Launcher', 'Configurator', 'Updater') {
        if ($Application -eq 'Both' -and $app -eq 'Updater') { continue }
        if ($Application -notin 'All', 'Both', $app) { continue }
        $name = "SteamShim.$app"
        $project = Join-Path $root "src/$name/$name.csproj"
        $directory = dotnet msbuild $project -nologo -p:Configuration=$Configuration -getProperty:DesktopReleaseDirectory
        if ($LASTEXITCODE -ne 0 -or $directory -isnot [string] -or ![IO.Path]::IsPathFullyQualified($directory)) {
            throw "Cannot resolve the output directory for $name."
        }
        [pscustomobject]@{
            Application = $app
            Project = $project
            Executable = Join-Path $directory "$name.exe"
        }
    }
}

# The same isolated check gates publishing and verifies copies of the release files.
function Invoke-DesktopWindowCheck(
    [string] $Project,
    [string] $Executable,
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    [switch] $ExpectMismatch
) {
    $name = Split-Path -Leaf $Executable
    $digest = dotnet msbuild $Project -nologo -t:DesktopFingerprint -getProperty:DesktopFingerprint -p:Configuration=$Configuration
    if ($LASTEXITCODE -ne 0 -or $digest -isnot [string] -or $digest -notmatch '^[A-F0-9]{64}$') {
        throw "Cannot determine the build ID for $name."
    }
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, '--ui-check')
    $start.WorkingDirectory = Split-Path -Parent $Executable
    $start.UseShellExecute = $false
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.Environment['STEAMSHIM_TEST_BUILD'] = $digest
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(45000)) {
            $process.Kill()
            $process.WaitForExit()
            throw "$name did not finish its window check."
        }
        if ($ExpectMismatch) {
            if ($process.ExitCode -ne 43) { throw "$name should reject the $Configuration build ID with code 43, got $($process.ExitCode)." }
            return
        }
        if ($process.ExitCode -in 0, 43) {
            throw "$name does not match the current sources (expected $($digest.Substring(0,8))). If files changed during the build, publish again."
        }
        if ($process.ExitCode -eq 41) {
            throw "$name failed a window or editor check (code 41). Run .\test.ps1 -Quick for detailed desktop test results."
        }
        if ($process.ExitCode -ne 44) { throw "$name failed its window check with code $($process.ExitCode)." }
        return $digest
    } finally {
        $process.Dispose()
    }
}
