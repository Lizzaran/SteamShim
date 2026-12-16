[CmdletBinding()]
param(
    [switch]$Check,
    [string]$DotNetExecutable = 'dotnet',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$localDotNet = Join-Path $taskRoot '.dotnet\dotnet.exe'
if ($DotNetExecutable -eq 'dotnet' -and (Test-Path -LiteralPath $localDotNet)) { $DotNetExecutable = $localDotNet }
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
Push-Location $taskRoot
try {
    if (!$NoRestore) {
        Invoke-Checked $DotNetExecutable @('tool','restore','--tool-manifest',(Join-Path $taskRoot '.config\dotnet-tools.json'))
    }
    $action = if ($Check) { 'check' } else { 'format' }
    Invoke-Checked $DotNetExecutable @(
        'tool','run','csharpier',$action,'src','tests','tools','Directory.Build.props',
        'build/Desktop.props','build/Desktop.targets','--include-generated'
    )
} finally { Pop-Location }
