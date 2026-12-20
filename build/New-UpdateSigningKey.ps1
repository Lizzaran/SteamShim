#requires -Version 7.0
# Run once on the release publisher's machine, before shipping the first updatable build.
[CmdletBinding()]
param([string] $KeyPath = (Join-Path $env:LOCALAPPDATA 'SteamShim-Release/update-signing.pem'))

$ErrorActionPreference = 'Stop'
$public = Join-Path $PSScriptRoot 'UpdateSigning.pub'
$private = [IO.Path]::GetFullPath($KeyPath, $PWD.ProviderPath)
$repo = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot)) + [IO.Path]::DirectorySeparatorChar
if ($private.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Keep the private key outside this repository.'
}
if ((Test-Path -LiteralPath $public) -or (Test-Path -LiteralPath $private)) {
    throw 'Refusing to overwrite an existing signing key or public pin.'
}
$null = [IO.Directory]::CreateDirectory((Split-Path -Parent $private))
$key = [Security.Cryptography.ECDsa]::Create([Security.Cryptography.ECCurve+NamedCurves]::nistP256)
try {
    $stream = [IO.File]::Open($private, 'CreateNew', 'Write', 'None')
    try { $stream.Write([Text.Encoding]::ASCII.GetBytes($key.ExportPkcs8PrivateKeyPem())) }
    finally { $stream.Dispose() }
    $stream = [IO.File]::Open($public, 'CreateNew', 'Write', 'None')
    try { $stream.Write([Text.Encoding]::ASCII.GetBytes($key.ExportSubjectPublicKeyInfoPem())) }
    finally { $stream.Dispose() }
} finally { $key.Dispose() }
Write-Host "Back up the private key securely outside the checkout. Never publish it. $private"
Write-Host "Commit only the public key. $public"
