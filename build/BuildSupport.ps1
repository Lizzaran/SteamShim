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

function Invoke-NativeFinalization([string]$RepositoryRoot, [string]$Source, [string]$Destination) {
    & python (Join-Path $RepositoryRoot 'tools\internal\finalize_pe.py') $Source $Destination
    if ($LASTEXITCODE -ne 0) {
        if (Test-Path -LiteralPath $Destination) {
            Remove-Item -LiteralPath $Destination -Force
        }
        throw "finalize_pe.py failed for '$Source' (exit $LASTEXITCODE)."
    }
}

function Invoke-OverlayFinalization {
    param(
        [Parameter(Mandatory)][string]$RepositoryRoot,
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination,
        [string]$Configuration = 'Release'
    )
    $destinationDirectory = Split-Path -Parent $Destination
    $null = [IO.Directory]::CreateDirectory($destinationDirectory)
    $temporary = Join-Path $destinationDirectory (
        '.{0}.{1}.tmp' -f [IO.Path]::GetFileName($Destination), [guid]::NewGuid().ToString('N')
    )
    try {
        & python (Join-Path $RepositoryRoot 'tools\internal\finalize_overlay.py') $Source $temporary --configuration $Configuration
        if ($LASTEXITCODE -ne 0) {
            throw "finalize_overlay.py failed for '$Source' (exit $LASTEXITCODE)."
        }
        Move-Item -LiteralPath $temporary -Destination $Destination -Force
    }
    finally {
        if (Test-Path -LiteralPath $temporary) {
            Remove-Item -LiteralPath $temporary -Force
        }
    }
    & python (Join-Path $RepositoryRoot 'tests\SteamShim.Overlay.Tests\verify_overlay_exports.py') $Destination
    if ($LASTEXITCODE -ne 0) {
        throw "verify_overlay_exports.py failed for '$Destination' (exit $LASTEXITCODE)."
    }
}

function Get-PeArchitecture([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        if ($stream.Length -lt 0x40) { return 'invalid' }
        $reader = [IO.BinaryReader]::new($stream)
        $stream.Position = 0x3C
        $peOffset = $reader.ReadUInt32()
        if ($peOffset -gt $stream.Length - 6) { return 'invalid' }
        $stream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x00004550) { return 'invalid' }
        $machine = $reader.ReadUInt16()
        if ($machine -eq 0x8664) { return 'x64' }
        if ($machine -eq 0x014C) { return 'x86' }
        return 'unknown(0x{0:X4})' -f $machine
    }
    finally {
        $stream.Dispose()
    }
}

function Assert-PeArchitecture {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ValidateSet('x64', 'x86')][string]$Expected,
        [string]$Label = ''
    )
    $actual = Get-PeArchitecture $Path
    if ($actual -cne $Expected) {
        $shown = if ($Label) { $Label } else { Split-Path -Leaf $Path }
        throw "PE architecture mismatch for '$shown': expected $Expected, got $actual."
    }
}

function Initialize-NativeAotEnvironment {
    $script:NativeAotBasePath = $env:PATH
    $script:MsvcRoot = $null
    $script:SdkRoot = $null
    $script:SdkVer = $null
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    if (-not (Test-Path -LiteralPath $vswhere)) {
        Write-Host 'vswhere not found - using the current MSVC environment.'
        return
    }
    $hasClassicVc =
        & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
    if ($hasClassicVc) {
        Write-Host 'Classic VC.Tools component found - plain publish.'
        return
    }
    $msvcLink =
        & $vswhere -latest -prerelease -products * -find 'VC\Tools\MSVC\*\bin\Hostx64\x64\link.exe' |
        Sort-Object { [version]([IO.FileInfo]::new($_).Directory.Parent.Parent.Parent.Name) } -Descending | Select-Object -First 1
    if (-not $msvcLink) { throw 'No MSVC (link.exe) found - please install the C++ workload.' }
    $msvcRoot = Split-Path (Split-Path (Split-Path (Split-Path $msvcLink)))  # bin\Hostx64\x64 -> MSVC root
    $sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
    $sdkLib = Join-Path $sdkRoot 'Lib'
    $sdkVer = (Get-ChildItem -LiteralPath $sdkLib -Directory | Where-Object { $_.Name -as [version] } | Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1).Name
    if (-not $sdkVer) { throw "No Windows SDK found under '$sdkLib'." }
    $script:MsvcRoot = $msvcRoot
    $script:SdkRoot = $sdkRoot
    $script:SdkVer = $sdkVer
    Write-Host "MSVC: $msvcRoot, SDK: $sdkVer (environment mode)"
}

function Invoke-NativeAotPublish {
    param(
        [Parameter(Mandatory)][string] $RepositoryRoot,
        [Parameter(Mandatory)][string] $Project,
        [Parameter(Mandatory)][string] $Rid,
        [Parameter(Mandatory)][string] $Configuration,
        [switch] $BestEffort
    )
    $label = "$Project [$Rid]"
    try {
        $projectPath = Join-Path $RepositoryRoot $Project
        $arguments = @('publish', $projectPath, '-c', $Configuration, '-r', $Rid)
        if ($script:MsvcRoot) {
            $arch = if ($Rid -eq 'win-x86') { 'x86' } else { 'x64' }
            $basePath = if ($script:NativeAotBasePath) { $script:NativeAotBasePath } else { $env:PATH }
            $env:PATH = "$($script:MsvcRoot)\bin\Hostx64\x64;$basePath"
            $env:LIB = "$($script:MsvcRoot)\lib\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\ucrt\$arch;$($script:SdkRoot)\Lib\$($script:SdkVer)\um\$arch"
            $env:INCLUDE = "$($script:MsvcRoot)\include;$($script:SdkRoot)\Include\$($script:SdkVer)\ucrt;$($script:SdkRoot)\Include\$($script:SdkVer)\um;$($script:SdkRoot)\Include\$($script:SdkVer)\shared;$($script:SdkRoot)\Include\$($script:SdkVer)\winrt;$($script:SdkRoot)\Include\$($script:SdkVer)\cppwinrt"
            $arguments += '-p:IlcUseEnvironmentalTools=true'
        }
        $output = & dotnet @arguments
        foreach ($line in $output) { Write-Host $line }
        if ($LASTEXITCODE -ne 0) {
            $tail = (@($output) | Select-Object -Last 15) -join [Environment]::NewLine
            throw "dotnet failed: $($arguments -join ' ')$([Environment]::NewLine)$tail"
        }
        return $true
    }
    catch {
        if ($BestEffort) {
            Write-Host "Publish SKIPPED: $label - $($_.Exception.Message)" -ForegroundColor Yellow
            return $false
        }
        throw
    }
}

function Invoke-SourceGeneration([string]$RepositoryRoot) {
    $tools = Join-Path $RepositoryRoot 'tools\internal'
    Invoke-Checked python @((Join-Path $tools 'generate.py'))
    Invoke-Checked python @((Join-Path $tools 'generate_legacy.py'))
    # Merge the extracted steam_api64 slot registries into the runtime table.
    $flatRegistries = @(Get-ChildItem -LiteralPath (Join-Path $RepositoryRoot 'build\metadata') -File -Filter 'flat-registry-*.json' |
        ForEach-Object FullName)
    if ($flatRegistries.Count -eq 0) { throw 'No flat-registry-*.json found under build\metadata.' }
    $arguments = @((Join-Path $tools 'generate_flat_registry.py'), '--emit-cs') +
        $flatRegistries +
        @((Join-Path $RepositoryRoot 'src\SteamShim.Native\Generated\FlatSlotRegistry.g.cs'))
    Invoke-Checked python $arguments
}
