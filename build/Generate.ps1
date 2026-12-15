param(
    [string]$DotNetExecutable = 'dotnet',
    [string]$ArtifactsDirectory = '',
    [switch]$NoRestore
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$taskRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $taskRoot 'artifacts' }
$ArtifactsDirectory = [IO.Path]::GetFullPath($ArtifactsDirectory)
$localDotNet = Join-Path $taskRoot '.dotnet\dotnet.exe'
if ($DotNetExecutable -eq 'dotnet' -and (Test-Path -LiteralPath $localDotNet)) { $DotNetExecutable = $localDotNet }
$reportDirectory = Join-Path $ArtifactsDirectory 'reports\generation'
$cachePath = Join-Path $ArtifactsDirectory 'work\generation-cache.json'
$null = New-Item -ItemType Directory -Force $reportDirectory,(Split-Path -Parent $cachePath)
$savedReports = $env:STEAMSHIM_GENERATION_REPORTS
$savedPythonCache = $env:PYTHONDONTWRITEBYTECODE
$env:STEAMSHIM_GENERATION_REPORTS = $reportDirectory
$env:PYTHONDONTWRITEBYTECODE = '1'
Push-Location $taskRoot
try {
    $sdk = & $DotNetExecutable --version
    if ($LASTEXITCODE -ne 0) { throw 'Unable to select the .NET SDK.' }
    $inputs = @(
        'build\Generate.ps1','build\BuildSupport.ps1','build\Format.ps1','Directory.Build.props','global.json',
        'tools\generate.py','tools\generate_legacy.py','.editorconfig','.csharpierignore','.csharpierrc.json',
        '.config\dotnet-tools.json'
    ) | ForEach-Object { Join-Path $taskRoot $_ }
    $inputs += @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'build\metadata') -File -Filter '*.json' | ForEach-Object FullName)
    $inputs += @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'src\SteamShim.Native\Interfaces\Legacy') -File -Filter '*.cs' | ForEach-Object FullName)
    $inputs += @(Get-ChildItem -LiteralPath (Join-Path $taskRoot 'tools\Common') -Recurse -File |
        Where-Object { $_.Extension -in @('.cs','.csproj') -and $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | ForEach-Object FullName)
    $names = Get-Content -LiteralPath (Join-Path $taskRoot 'build\metadata\steam-methods.json') -Raw | ConvertFrom-Json | Select-Object -ExpandProperty interface -Unique
    $outputs = @($names | ForEach-Object { Join-Path $taskRoot "src\SteamShim.Native\Generated\$_.g.cs" }) + @(
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\InterfaceRouting.g.cs'),
        (Join-Path $taskRoot 'src\SteamShim.Native\Generated\LegacyInterfaces.g.cs'),
        (Join-Path $reportDirectory 'implementation-coverage.json'),
        (Join-Path $reportDirectory 'msvc-overload-corrections.json'),
        (Join-Path $reportDirectory 'legacy-coverage.json')
    )
    $cached = $false
    if (Test-Path -LiteralPath $cachePath) {
        try {
            $record = Get-Content -LiteralPath $cachePath -Raw | ConvertFrom-Json
            $cached = $record.inputs -eq (Get-BuildFingerprint $inputs @($sdk)) -and
                $record.outputs -eq (Get-BuildFingerprint $outputs)
        } catch { $cached = $false }
    }
    if ($cached) {
        Write-Host 'ABI adapters unchanged; reused verified generated sources.'
    } else {
        Invoke-Checked python @((Join-Path $taskRoot 'tools\generate.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tools\generate_legacy.py'))
    }
    & (Join-Path $PSScriptRoot 'Format.ps1') -DotNetExecutable $DotNetExecutable -ArtifactsDirectory $ArtifactsDirectory -NoRestore:$NoRestore
    foreach ($path in $outputs) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing generated output: $path" }
    }
    $record = [ordered]@{
        inputs = Get-BuildFingerprint $inputs @($sdk)
        outputs = Get-BuildFingerprint $outputs
        cached = $cached
    }
    [IO.File]::WriteAllText($cachePath,($record | ConvertTo-Json),[Text.UTF8Encoding]::new($false))
} finally {
    Pop-Location
    $env:STEAMSHIM_GENERATION_REPORTS = $savedReports
    $env:PYTHONDONTWRITEBYTECODE = $savedPythonCache
}
