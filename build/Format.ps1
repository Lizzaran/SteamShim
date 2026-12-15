param(
    [switch]$Check,
    [string]$DotNetExecutable = 'dotnet',
    [string]$ArtifactsDirectory = '',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
$taskRoot = Split-Path -Parent $PSScriptRoot
$localDotNet = Join-Path $taskRoot '.dotnet\dotnet.exe'
if ($DotNetExecutable -eq 'dotnet' -and (Test-Path -LiteralPath $localDotNet)) { $DotNetExecutable = $localDotNet }
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $taskRoot 'artifacts' }
$managedRoot = Join-Path ([IO.Path]::GetFullPath($ArtifactsDirectory)) 'managed'
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
Push-Location $taskRoot
try {
    if (!$NoRestore) {
        Invoke-Checked $DotNetExecutable @('tool','restore','--tool-manifest',(Join-Path $taskRoot '.config\dotnet-tools.json'))
    }
    if ($Check) {
        Invoke-Checked $DotNetExecutable @('tool','run','csharpier','check','src','tests','tools','Directory.Build.props','--include-generated')
    } else {
        Invoke-Checked $DotNetExecutable @('tool','run','csharpier','format','src','tests','tools','Directory.Build.props','--include-generated')
    }
} finally { Pop-Location }
