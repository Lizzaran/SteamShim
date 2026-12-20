#requires -Version 7.0
[CmdletBinding()]
param(
    [string] $PublishDir = (Join-Path $PSScriptRoot '../../artifacts/dist/demo/x64'),
    [string] $PublicKeyFile = '',
    [ValidateSet('x64', 'x86')][string] $Architecture = 'x64',
    [switch] $LiveOverlay
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
# Packaging checks exercise startup and CLI behavior, not the mandatory
# exposure audit; print that state so a green run is not mistaken for an audit.
Write-Output 'exposure audit: skipped (packaging check; STEAMSHIM_TEST_NO_EXPOSURE_AUDIT=1)'
$rid = if ($Architecture -eq 'x86') { 'win-x86' } else { 'win-x64' }
if (!$PublicKeyFile) {
    $PublicKeyFile = Join-Path $PSScriptRoot "../../artifacts/obj/SteamShim.Demo/native-build/Release/net11.0-windows/$rid/DemoSigningKey.pub"
}
$apiName = if ($Architecture -eq 'x86') { 'steam_api.dll' } else { 'steam_api64.dll' }
$root = (Resolve-Path -LiteralPath $PublishDir).Path
$exe = Join-Path $root 'SteamShim.Demo.exe'
$api = Join-Path $root $apiName
$signature = Get-AuthenticodeSignature -LiteralPath $api
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'CN=Valve Corp\.') {
    throw 'Expected the signed Valve redistributable.'
}
$hash = (Get-FileHash -LiteralPath $exe).Hash
if ($hash -ne (Get-Content -LiteralPath "$exe.sha256" -Raw).Trim()) {
    throw 'Published executable hash mismatch.'
}

# Verify against the separate build output before running any code from the package.
$parts = (Get-Content -LiteralPath $PublicKeyFile -Raw).Trim().Split('.')
$point = [System.Security.Cryptography.ECPoint]::new()
$point.X = [Convert]::FromBase64String($parts[0])
$point.Y = [Convert]::FromBase64String($parts[1])
$parameters = [System.Security.Cryptography.ECParameters]::new()
$parameters.Curve = [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256
$parameters.Q = $point
$key = [System.Security.Cryptography.ECDsa]::Create($parameters)
try {
    if (!$key.VerifyHash([Convert]::FromHexString($hash), [IO.File]::ReadAllBytes("$exe.sig"))) {
        throw 'EXE signature does not match the trusted public key for this build.'
    }
} finally {
    $key.Dispose()
}

# Run the published EXE from a separate working directory. Keep Steam messages out of test logs.
function Invoke-DemoProcess([string] $File, [string[]] $Arguments, [int] $ExpectedExit) {
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.WorkingDirectory = $caller
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.Environment['DOTNET_DISABLE_GUI_ERRORS'] = '1'
    # Packaging checks exercise startup/CLI behavior; they do not validate the
    # default exposure audit, so suppress it like the functional live harnesses.
    $info.Environment['STEAMSHIM_TEST_NO_EXPOSURE_AUDIT'] = '1'
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            $process.Kill()
            $process.WaitForExit()
            throw "Timed out running the demo with $Arguments."
        }
        if ($process.ExitCode -ne $ExpectedExit) {
            $detail = $stderr.GetAwaiter().GetResult().Trim()
            $suffix = if ($detail) { [Environment]::NewLine + $detail } else { '' }
            throw "Demo exited with $($process.ExitCode), expected $ExpectedExit for $Arguments.$suffix"
        }
        $output = $stdout.GetAwaiter().GetResult().Trim()
        if ($ExpectedExit -in 1, 64 -and ($output -or !$stderr.GetAwaiter().GetResult().Trim())) {
            throw "Expected diagnostic on stderr and empty stdout for $Arguments."
        }
        return $output
    } finally {
        $process.Dispose()
    }
}

function Test-OfflineProbe {
    param(
        [string] $SteamApi = 'match',
        [string] $Raylib = 'match',
        [string] $Executable = 'match',
        [string] $Signature = 'valid',
        [switch] $InvalidAppFile,
        [switch] $PassThru
    )
    $code = if ($InvalidAppFile) { 2 } else { 3 }
    $status = if ($InvalidAppFile) { 'invalidAppFile' } else { 'integrityFailed' }
    $relative = 'demo reports/state.json'
    $report = Join-Path $caller $relative
    if ([IO.File]::Exists($report)) { [IO.File]::Delete($report) }
    $json = Invoke-DemoProcess $copy @('--probe', '--report', $relative) $code
    if (!$json -or [IO.File]::ReadAllText($report) -cne $json) {
        throw 'Expected identical JSON on stdout and in the caller-relative report.'
    }
    $state = ConvertFrom-Json -InputObject $json
    $files = $state.integrity
    if ($state.schemaVersion -ne 1 -or $state.architecture -cne $Architecture -or
        $state.exitCode -ne $code -or $state.status -cne $status -or
        $state.launch -cne 'notChecked' -or $null -ne $state.steam -or $state.playable -ne $false -or
        $state.dlcUnlocked -ne $false -or $state.overlayRequested -or $state.overlayEvents -ne 0 -or
        $state.licenseChecks -ne 0 -or $state.licenseEvents -ne 0) {
        throw "Expected $status before contacting Steam or starting gameplay."
    }
    if (!$files.nativeAot -or !$files.windows.dllRestrictionsActive -or !$files.windows.controlFlowGuard) {
        throw 'Expected NativeAOT, DLL restrictions and CFG.'
    }
    $failure = if ($SteamApi -ne 'match') { 'steamApi' }
        elseif ($Raylib -ne 'match') { 'raylib' }
        elseif ($Executable -ne 'match') { 'executable' }
        elseif ($Signature -ne 'valid') { 'signature' }
    if ($files.failure -cne $failure -or $files.passed -ne $InvalidAppFile.IsPresent -or $files.signature -cne $Signature -or
        $files.executable -cne $Executable -or $files.raylib -cne $Raylib -or $files.steamApi -cne $SteamApi) {
        throw "Unexpected integrity result for $($PSBoundParameters.Keys -join ', '): $($files | ConvertTo-Json -Compress)"
    }
    if ($PassThru) { return $state }
}

# Always put an invalid development ID next to offline copies, even with missing files.
$fixture = [IO.Directory]::CreateTempSubdirectory('SolarRun-').FullName
try {
    $caller = [IO.Directory]::CreateDirectory((Join-Path $fixture 'caller')).FullName
    foreach ($file in 'SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig', 'raylib.dll') {
        Copy-Item -LiteralPath (Join-Path $root $file) -Destination $fixture
    }
    $copy = Join-Path $fixture 'SteamShim.Demo.exe'
    $sample = Join-Path $fixture $apiName
    $graphics = Join-Path $fixture 'raylib.dll'
    $idFile = Join-Path $fixture 'steam_appid.txt'
    Set-Content -LiteralPath $idFile -Value 'invalid test data'

    $null = Invoke-DemoProcess $copy @('--probe', '--seconds', '1') 64
    Set-Content -LiteralPath (Join-Path $caller 'blocked') -Value 'file in place of directory'
    $null = Invoke-DemoProcess $copy @('--probe', '--report', 'blocked/state.json') 1

    Test-OfflineProbe -SteamApi missing
    Set-Content -LiteralPath $sample -Value 'invalid test data'
    Test-OfflineProbe -SteamApi mismatch
    Copy-Item -LiteralPath $api -Destination $sample -Force
    Remove-Item -LiteralPath $graphics
    Test-OfflineProbe -Raylib missing
    Set-Content -LiteralPath $graphics -Value 'invalid test data'
    Test-OfflineProbe -Raylib mismatch
    Copy-Item -LiteralPath (Join-Path $root 'raylib.dll') -Destination $graphics -Force

    Remove-Item -LiteralPath "$copy.sha256"
    Test-OfflineProbe -Executable missing
    Set-Content -LiteralPath "$copy.sha256" -Value 'invalid test data'
    Test-OfflineProbe -Executable mismatch
    Copy-Item -LiteralPath "$exe.sha256" -Destination "$copy.sha256" -Force
    [IO.File]::WriteAllBytes("$copy.sig", [byte[]]::new(64))
    Test-OfflineProbe -Signature invalid
    Remove-Item -LiteralPath "$copy.sig"
    Test-OfflineProbe -Signature missing
    Copy-Item -LiteralPath "$exe.sig" -Destination "$copy.sig"

    $result = Test-OfflineProbe -InvalidAppFile -PassThru
    $protection = $result.integrity
    if ($protection.nativeDebugger -cne 'clear' -or $protection.hooking -cne 'clear' -or
        $protection.dllInjection -cne 'clear' -or $protection.codeIntegrity -cne 'clear' -or
        $protection.steamApiSignature -cne 'valid' -or $protection.emulator -cne 'clear' -or
        $null -ne $protection.protectionFinding) {
        throw "Runtime protection checks did not start clean: $($protection | ConvertTo-Json -Compress)"
    }
    $appFile = Join-Path $root 'steam_appid.txt'
    if ($result.expectedAppId -le 0 -or $result.dlcAppId -le 0 -or $result.dlcAppId -eq $result.expectedAppId) {
        throw 'Expected distinct, positive game and DLC IDs.'
    }
    if ($result.expectedAppId -eq 480) {
        $content = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($appFile))
        if ($content -notmatch '\A480(?:\r?\n)?\z') { throw 'Incorrect sample app ID or encoding.' }
        [IO.File]::WriteAllText($idFile, '480', [Text.Encoding]::Unicode)
        Test-OfflineProbe -InvalidAppFile
        [IO.File]::WriteAllText($idFile, ' 480')
        Test-OfflineProbe -InvalidAppFile
        [IO.File]::WriteAllText($idFile, '480'.PadRight(33))
        Test-OfflineProbe -InvalidAppFile
        Remove-Item -LiteralPath $idFile
        Test-OfflineProbe -InvalidAppFile
    } elseif (Test-Path -LiteralPath $appFile) {
        throw 'Unexpected development app ID in partner package.'
    }
    Write-Output "PASS: $Architecture Valve and EXE signatures, NativeAOT, Windows policies, startup checks, CLI and JSON reports"

    if ($LiveOverlay) {
        $report = Join-Path $caller 'window.json'
        $capture = Join-Path $caller 'window.png'
        $null = Invoke-DemoProcess $exe @('--report', $report, '--capture', $capture, '--seconds', '8', '--open-overlay') 0
        $window = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
        if ($window.architecture -cne $Architecture -or $window.status -cne 'ready' -or $window.exitCode -ne 0 -or !$window.playable -or
            !$window.steam.appLicensed -or $window.steam.appId -ne $result.expectedAppId -or
            $window.licenseChecks -lt 2 -or !$window.integrity.passed -or $null -ne $window.integrity.failure -or
            $window.steam.steamId -isnot [string] -or $window.steam.steamId -notmatch '^[1-9][0-9]*$') {
            throw 'Steam license or player information is inconsistent.'
        }
        if ($window.dlcUnlocked -ne ($window.steam.dlcLicensed -and $window.steam.dlcInstalled)) {
            throw 'Bonus course access does not match the live DLC state.'
        }
        if (!$window.overlayRequested -or $window.overlayEvents -lt 1) {
            throw 'Steam did not confirm opening the overlay.'
        }
        $live = $window.integrity
        if ($live.nativeDebugger -cne 'clear' -or $live.hooking -cne 'clear' -or
            $live.dllInjection -cne 'clear' -or $live.codeIntegrity -cne 'clear' -or
            $live.steamApiSignature -cne 'valid' -or $live.emulator -cne 'clear' -or
            $null -ne $live.protectionFinding) {
            throw "Runtime protection checks did not stay clear in the game window: $($live | ConvertTo-Json -Compress)"
        }
        $png = [IO.File]::ReadAllBytes($capture)
        if ($png.Length -lt 33 -or [Convert]::ToHexString($png, 0, 8) -ne '89504E470D0A1A0A') {
            throw 'Expected a PNG capture from the game window.'
        }
        Write-Output 'PASS: Live Steam license, DLC state, overlay callback and PNG capture'
    }
} finally {
    # Delete only the fresh test directory.
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
    $resolved = (Resolve-Path -LiteralPath $fixture).Path
    if ((Split-Path -Parent $resolved) -eq $tempRoot -and (Split-Path -Leaf $resolved) -like 'SolarRun-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
exit 0
