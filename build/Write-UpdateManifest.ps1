#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Archive,
    [Parameter(Mandatory)][string] $Version,
    [Parameter(Mandatory)][string] $KeyPath
)
$ErrorActionPreference = 'Stop'
$files = [ordered]@{}
$zip = [IO.Compression.ZipFile]::OpenRead($Archive)
try {
    foreach ($entry in $zip.Entries) {
        $stream = $entry.Open()
        try { $files.Add($entry.FullName, (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash) }
        finally { $stream.Dispose() }
    }
} finally { $zip.Dispose() }
$required = @('SteamShim.Launcher.exe', 'SteamShim.Updater.exe', 'SteamShim.Configurator.exe',
    'SteamShim.ini', 'SteamShim.Loader.exe', 'SteamShim.dll', 'SteamShim.Overlay.dll',
    'x86/SteamShim.Loader.exe', 'x86/SteamShim.dll', 'x86/SteamShim.Overlay.dll')
if ($files.Count -ne $required.Count -or (Compare-Object $required @($files.Keys) -CaseSensitive)) {
    throw 'Only complete desktop distributions can be signed for updates.'
}
$manifest = [ordered]@{
    Version = $Version
    Size = (Get-Item -LiteralPath $Archive).Length
    Sha256 = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash
    Files = $files
}
$bytes = [Text.Encoding]::UTF8.GetBytes(($manifest | ConvertTo-Json -Depth 3))
$key = [Security.Cryptography.ECDsa]::Create()
$verifier = [Security.Cryptography.ECDsa]::Create()
try {
    $key.ImportFromPem([IO.File]::ReadAllText($KeyPath))
    $verifier.ImportFromPem([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'UpdateSigning.pub')))
    $signature = $key.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256)
    if (!$verifier.VerifyData($bytes, $signature, [Security.Cryptography.HashAlgorithmName]::SHA256)) {
        throw 'The signing key does not match the pinned public key.'
    }
    $json = [IO.Path]::ChangeExtension($Archive, '.json')
    [IO.File]::WriteAllBytes($json, $bytes)
    [IO.File]::WriteAllBytes("$json.sig", $signature)
} finally {
    $key.Dispose()
    $verifier.Dispose()
}
