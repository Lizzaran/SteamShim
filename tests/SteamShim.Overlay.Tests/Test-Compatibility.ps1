#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SdkDirectory,
    [Parameter(Mandatory)][string]$RendererDirectory,
    [Parameter(Mandatory)][string]$ArtifactsDirectory,
    [string]$DotNetExecutable,
    [datetime]$AsOf = [datetime]::Today,
    [switch]$WithGraphics
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$DotNetExecutable) { $DotNetExecutable = Join-Path $root '.dotnet\dotnet.exe' }
$DotNetExecutable = (Get-Command $DotNetExecutable -ErrorAction Stop).Source
$ArtifactsDirectory = [IO.Path]::GetFullPath($ArtifactsDirectory)
$checks = Join-Path $ArtifactsDirectory 'managed\bin\SteamShim.Overlay.Tests\Release\net11.0-windows\win-x64\SteamShim.Overlay.Tests.dll'
if (!(Test-Path -LiteralPath $checks -PathType Leaf)) { throw 'Build-Overlay.ps1 must complete first.' }
if ($env:SteamAppId -or $env:SteamGameId) { throw 'Run outside a game process.' }
$reports = Join-Path $ArtifactsDirectory 'reports\compatibility'
$negative = Join-Path $ArtifactsDirectory 'work\sdk-without-appid'
$sample = Join-Path $ArtifactsDirectory 'work\sdk-sample'
$null = New-Item -ItemType Directory -Force -Path $reports,$negative,$sample
if (Test-Path -LiteralPath (Join-Path $negative 'steam_appid.txt')) { throw 'Negative probe directory contains an app ID.' }
[IO.File]::WriteAllText((Join-Path $sample 'steam_appid.txt'), '480')
$records = [Collections.Generic.List[object]]::new()
$probes = [Collections.Generic.List[object]]::new()
$summaryPath = Join-Path $reports 'summary.json'
@{Passed=$false; State='Running'; AsOf=$AsOf.ToString('yyyy-MM-dd')} | ConvertTo-Json |
    Set-Content -LiteralPath $summaryPath -Encoding utf8

function Invoke-Probe([string[]]$Arguments,[string]$WorkingDirectory) {
    $start = [Diagnostics.ProcessStartInfo]::new($DotNetExecutable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WorkingDirectory = $WorkingDirectory
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.ArgumentList.Add($checks)
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    $started = $false
    try {
        $started = $process.Start()
        if (!$started) { throw 'Probe failed to start.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) { throw 'Probe exceeded 30 seconds.' }
        if (!$stdout.Wait(2000) -or !$stderr.Wait(2000)) { throw 'Probe output did not close.' }
        if ($process.ExitCode -ne 0) { throw "Probe failed ($($process.ExitCode)): $($stderr.Result) $($stdout.Result)" }
        return $stdout.Result.Trim()
    } finally {
        if ($started -and !$process.HasExited) { $process.Kill(); $null = $process.WaitForExit(3000) }
        $process.Dispose()
    }
}

try {
    $files = @(Get-ChildItem -LiteralPath $SdkDirectory,$RendererDirectory -Recurse -File |
        Where-Object Name -in @('steam_api64.dll','GameOverlayRenderer64.dll') | Sort-Object FullName)
    if (!$files.Count) { throw 'No compatibility files found.' }
    foreach ($file in $files) {
        $stream = [IO.File]::OpenRead($file.FullName)
        try {
            $signature = Get-AuthenticodeSignature -LiteralPath $file.FullName
            $reader = [IO.BinaryReader]::new($stream,[Text.Encoding]::UTF8,$true)
            try {
                if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Invalid DOS header: $file" }
                $stream.Position = 60
                $offset = $reader.ReadInt32()
                if ($offset -lt 64 -or $offset -gt $stream.Length - 26) { throw "Invalid PE offset: $file" }
                $stream.Position = $offset
                if ($reader.ReadUInt32() -ne 0x4550 -or $reader.ReadUInt16() -ne 0x8664) { throw "Expected x64 PE: $file" }
                $stream.Position = $offset + 8
                $stamp = [DateTimeOffset]::FromUnixTimeSeconds($reader.ReadUInt32()).UtcDateTime.Date
                $stream.Position = $offset + 24
                if ($reader.ReadUInt16() -ne 0x20b) { throw "Expected PE32+: $file" }
            } finally { $reader.Dispose() }
            $product = if ($file.Name -eq 'steam_api64.dll') { 'Steam Client API' } else { 'Steam Game Overlay Renderer' }
            $valid = $signature.Status -eq 'Valid' -and $signature.SignerCertificate.Subject -match '^CN=Valve (Corp\.|Corporation),' -and
                $null -ne $signature.TimeStamperCertificate -and $file.VersionInfo.ProductName -eq $product -and
                $stamp -ge $AsOf.Date.AddYears(-5) -and $stamp -le $AsOf.Date
            $row = [pscustomobject]@{
                Name=$file.Name; Key=$file.Directory.Name; Version=$file.VersionInfo.FileVersion; Product=$file.VersionInfo.ProductName
                Status=$signature.Status.ToString(); Verified=$valid; Stamp=$stamp.ToString('yyyy-MM-dd')
                SHA256=(Get-FileHash -LiteralPath $file.FullName).Hash; Path=$file.FullName
            }
            $records.Add($row)
            if (!$valid) { throw "Unverified or out-of-range file: $($file.FullName)" }
        } finally { $stream.Dispose() }
    }
    $records | Export-Csv -LiteralPath (Join-Path $reports 'signatures.csv') -NoTypeInformation
    $apis = @($records | Where-Object Name -eq 'steam_api64.dll' | Sort-Object SHA256 -Unique)
    $renderers = @($records | Where-Object Name -eq 'GameOverlayRenderer64.dll' | Sort-Object SHA256 -Unique)
    if (!$apis.Count -or !$renderers.Count) { throw 'Both API and renderer files are required.' }
    foreach ($api in $apis) {
        foreach ($mode in '--probe-sdk','--probe-sample') {
            $directory = if ($mode -eq '--probe-sdk') { $negative } else { $sample }
            $output = Invoke-Probe @($mode,$api.Path,$api.SHA256) $directory
            $probes.Add([pscustomobject]@{Version=$api.Key; SHA256=$api.SHA256; Mode=$mode; Result=$output})
            Write-Host "PASS: $($api.Key) $mode"
            $probes | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $reports 'sdk-probes.json') -Encoding utf8
        }
    }
    for ($i=0; $i -lt $renderers.Count; $i+=40) {
        $batch = @($renderers | Select-Object -Skip $i -First 40)
        $output = Invoke-Probe (@('--check-renderers') + $batch.Path) $negative
        foreach ($renderer in $batch) {
            if (($output -split '\r?\n') -notcontains "PASS: renderer file $($renderer.SHA256)") { throw "Missing renderer result: $($renderer.Path)" }
        }
    }
    $renderers | Export-Csv -LiteralPath (Join-Path $reports 'static-renderers.csv') -NoTypeInformation
    if ($WithGraphics) {
        & (Join-Path $PSScriptRoot 'Test-SteamSdk.ps1') -ApiPath $apis.Path -ArtifactsDirectory $ArtifactsDirectory `
            -Graphics D3D9,D3D10,D3D11,D3D12,OpenGL,Vulkan -ReportDirectory $reports |
            ForEach-Object { Write-Host "$($_.Outcome): $($_.FileVersion) $($_.Graphics) $($_.Milliseconds) ms" }
    }
    [ordered]@{
        Passed=$true; State='Passed'; AsOf=$AsOf.ToString('yyyy-MM-dd'); ApiVersions=$apis.Count; ApiProbes=$probes.Count
        RendererFiles=@($records | Where-Object Name -eq 'GameOverlayRenderer64.dll').Count
        UniqueRendererStaticChecks=$renderers.Count; GraphicsRequested=$WithGraphics.IsPresent
        ArchivedRenderersExecuted=$false
    } | ConvertTo-Json | Set-Content -LiteralPath $summaryPath -Encoding utf8
    Write-Host "PASS: $($apis.Count) APIs, $($probes.Count) probes, $($renderers.Count) distinct archived renderers checked statically."
} catch {
    @{Passed=$false; State='Failed'; AsOf=$AsOf.ToString('yyyy-MM-dd'); Error=$_.Exception.Message} |
        ConvertTo-Json | Set-Content -LiteralPath $summaryPath -Encoding utf8
    throw
}
