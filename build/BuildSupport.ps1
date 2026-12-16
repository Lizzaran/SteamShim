function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Program failed with exit code $LASTEXITCODE"
    }
}

function Invoke-BuildStep([string]$Name, [scriptblock]$Action) {
    Write-Host "[$Name]"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try { & $Action }
    finally {
        $timer.Stop()
        $script:buildTimings[$Name] = [Math]::Round($timer.Elapsed.TotalSeconds, 3)
    }
}

function Get-BuildFingerprint([string[]]$Files, [string[]]$Settings = @()) {
    $entries = [Collections.Generic.List[string]]::new()
    foreach ($setting in $Settings) { $entries.Add($setting) }
    foreach ($file in ($Files | Sort-Object -Unique)) {
        $fullPath = [IO.Path]::GetFullPath($file)
        $entries.Add($fullPath)
        if (Test-Path -LiteralPath $fullPath -PathType Leaf) {
            $entries.Add((Get-FileHash -LiteralPath $fullPath -Algorithm SHA256).Hash)
        } else {
            $entries.Add('missing')
        }
    }
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($entries -join "`n"))))
}

function Set-PortableCppToolchain([string]$Root) {
    $msvcRoot = Join-Path $Root 'VC\Tools\MSVC'
    $compiler = Get-ChildItem -LiteralPath $msvcRoot -Directory | Where-Object { $_.Name -as [version] } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $sdkRoot = Join-Path $Root 'Windows Kits\10'
    $sdk = Get-ChildItem -LiteralPath (Join-Path $sdkRoot 'Lib') -Directory | Where-Object { $_.Name -as [version] } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
    $env:PATH = (Join-Path $compiler.FullName 'bin\Hostx64\x64') + ';' + $env:PATH
    $env:LIB = (Join-Path $compiler.FullName 'lib\x64') + ';' + (Join-Path $sdk.FullName 'ucrt\x64') + ';' + (Join-Path $sdk.FullName 'um\x64')
    $includeRoot = Join-Path $sdkRoot ('Include\' + $sdk.Name)
    $env:INCLUDE = (Join-Path $compiler.FullName 'include') + ';' + (Join-Path $includeRoot 'ucrt') + ';' + (Join-Path $includeRoot 'shared') + ';' + (Join-Path $includeRoot 'um') + ';' + (Join-Path $includeRoot 'winrt') + ';' + (Join-Path $includeRoot 'cppwinrt')
}
