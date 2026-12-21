function Invoke-Checked([string]$Program, [string[]]$Arguments) {
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Program failed with exit code $LASTEXITCODE"
    }
}

function Test-LocalSdkSnapshot {
    param([AllowNull()] $Snapshot)
    if ($null -eq $Snapshot) { return $false }
    $local = $Snapshot.PSObject.Properties['local']
    return ($null -ne $local) -and ($local.Value -eq $true)
}

function Get-MissingLocalSdkCache {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Snapshots,
        [Parameter(Mandatory)][string]$SdkRoot,
        [Parameter(Mandatory)][string]$CacheRoot,
        [string[]]$SkipLabel = @(),
        [switch]$SkipUnavailable
    )
    $skip = @{}
    foreach ($value in $SkipLabel) {
        if ($value) {
            $skip[[string]$value] = $true
        }
    }
    $missing = @()
    foreach ($snapshot in $Snapshots) {
        if (!(Test-LocalSdkSnapshot $snapshot)) {
            continue
        }
        $label = [string]$snapshot.label
        if ($skip.ContainsKey($label)) {
            continue
        }
        $target = Join-Path $CacheRoot $label
        if (Test-Path -LiteralPath $target -PathType Container) {
            continue
        }
        $directory = Join-Path $SdkRoot $label
        if (!(Test-Path -LiteralPath $directory -PathType Container)) {
            if ($SkipUnavailable) { continue }
            throw "Header cache for local snapshot '$label' is missing and no extracted SDK is available at $directory; extract the partner SDK or register the snapshot explicitly."
        }
        if (!@(Get-ChildItem -LiteralPath $directory -File -Recurse -Filter 'isteam*.h').Count) {
            if ($SkipUnavailable) { continue }
            throw "No isteam*.h headers found under $directory for local snapshot '$label'."
        }
        $missing += [pscustomobject]@{
            Label = $label
            Directory = $directory
            Target = $target
        }
    }
    return @($missing)
}

function Restore-MissingLocalSdkCache {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][AllowEmptyCollection()][object[]]$Missing,
        [Parameter(Mandatory)][string]$RegisterScript,
        [switch]$DryRun
    )
    foreach ($snapshot in $Missing) {
        $verb = if ($DryRun) { 'Would reconstruct' } else { 'Reconstructing' }
        Write-Host "$verb local SDK header cache for $($snapshot.Label) from $($snapshot.Directory)."
        $arguments = @(
            $RegisterScript,
            '--sdk', $snapshot.Directory,
            '--label', $snapshot.Label,
            '--partial',
            '--baseline-only',
            '--require-existing-match'
        )
        if ($DryRun) {
            $arguments += '--dry-run'
        }
        Invoke-Checked python $arguments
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

function Initialize-CppBuildEnvironment {
    [CmdletBinding()]
    param([ValidateSet('x64', 'x86')][string]$Architecture = 'x64')

    if ((Get-Command cl.exe -ErrorAction SilentlyContinue) -and
        (Get-Command link.exe -ErrorAction SilentlyContinue)) {
        return $true
    }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (!(Test-Path -LiteralPath $vswhere -PathType Leaf)) { return $false }
    $installation = @(
        & $vswhere -latest -prerelease -products * `
            -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
            -property installationPath
    ) | Where-Object { $_ } | Select-Object -First 1
    if (!$installation) { return $false }
    $devShell = Join-Path $installation 'Common7\Tools\Microsoft.VisualStudio.DevShell.dll'
    if (!(Test-Path -LiteralPath $devShell -PathType Leaf)) { return $false }
    Import-Module $devShell -Force
    Enter-VsDevShell -VsInstallPath $installation -SkipAutomaticLocation `
        -DevCmdArguments "-arch=$Architecture -host_arch=$Architecture" | Out-Null
    return [bool]((Get-Command cl.exe -ErrorAction SilentlyContinue) -and
        (Get-Command link.exe -ErrorAction SilentlyContinue))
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

function Invoke-SourceGeneration(
    [string]$RepositoryRoot,
    [string]$PartnerSdkRoot = '',
    [string]$PartnerReportPath = ''
) {
    $tools = Join-Path $RepositoryRoot 'tools\internal'
    Invoke-Checked python @((Join-Path $tools 'generate.py'))
    Invoke-Checked python @((Join-Path $tools 'generate_legacy.py'))
    # The fallback table comes from the extracted partner SDK x64 DLLs, never
    # from per-game binaries. A filtered or absent extraction keeps the
    # checked-in fallback rather than silently emitting a smaller table.
    if (!$PartnerSdkRoot) {
        $PartnerSdkRoot = Join-Path $RepositoryRoot 'artifacts\cache\partner-sdk\extracted'
    }
    if (!$PartnerReportPath) {
        $PartnerReportPath = Join-Path $RepositoryRoot 'artifacts\reports\partner-sdk\releases.json'
    }
    $flatOutput = Join-Path $RepositoryRoot 'src\SteamShim.Native\Generated\FlatSlotRegistry.g.cs'
    $partnerReady = $false
    $partnerCacheSeen = Test-Path -LiteralPath $PartnerSdkRoot -PathType Container
    if ($partnerCacheSeen) {
        $inventory = Get-Content -LiteralPath (Join-Path $RepositoryRoot 'build\metadata\partner-releases.json') -Raw | ConvertFrom-Json
        $labels = @($inventory.releases | ForEach-Object { [string]$_.label })
        if (!(Test-Path -LiteralPath $PartnerReportPath -PathType Leaf)) {
            Write-Host "Partner SDK metadata report is missing ($PartnerReportPath); keeping checked-in FlatSlotRegistry.g.cs."
        } else {
            $report = Get-Content -LiteralPath $PartnerReportPath -Raw | ConvertFrom-Json
            $releases = @($report.releases)
            $reportLabels = @($releases | ForEach-Object { [string]$_.label })
            $missing = @($labels | Where-Object {
                !(Test-Path -LiteralPath (Join-Path $PartnerSdkRoot $_) -PathType Container)
            })
            $inventoryByLabel = @{}
            foreach ($entry in $inventory.releases) {
                $inventoryByLabel[[string]$entry.label] = $entry
            }
            $reportValid = (
                [string]$report.schema -eq 'steamshim.partner-sdk-metadata/2' -and
                [string]$report.generatedBy -eq 'tools/internal/partner_sdk.py metadata'
            )
            $reportByLabel = @{}
            foreach ($entry in $releases) {
                $reportByLabel[[string]$entry.label] = $entry
            }
            $archiveMismatch = @()
            foreach ($entry in $releases) {
                $label = [string]$entry.label
                $known = $inventoryByLabel[$label]
                if ($null -eq $known) { continue }
                if (
                    [string]$entry.archive -ne [string]$known.archive -or
                    [string]$entry.archiveSha256 -ne [string]$known.sha256 -or
                    [long]$entry.archiveBytes -ne [long]$known.bytes
                ) {
                    $archiveMismatch += $label
                }
            }
            # Derive the expected DLL set from the pinned archives rather than
            # from the report being validated. A partial report must not be
            # able to hide a DLL that its own archive contains.
            $archiveRoot = Join-Path $RepositoryRoot 'artifacts\cache\partner-sdk\zips'
            $expectedX64 = @()
            $expectedX86 = @()
            $archiveMissing = @()
            foreach ($label in $labels) {
                $known = $inventoryByLabel[$label]
                if ($null -eq $known) { continue }
                $archivePath = Join-Path $archiveRoot ([string]$known.archive)
                if (!(Test-Path -LiteralPath $archivePath -PathType Leaf)) {
                    $archiveMissing += $label
                    continue
                }
                $archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
                try {
                    $members = @($archive.Entries | ForEach-Object FullName)
                    if ($members -contains 'sdk/redistributable_bin/win64/steam_api64.dll') {
                        $expectedX64 += $label
                    }
                    if ($members -contains 'sdk/redistributable_bin/steam_api.dll') {
                        $expectedX86 += $label
                    }
                } finally {
                    $archive.Dispose()
                }
            }
            $missingX64 = @($expectedX64 | Where-Object {
                !(Test-Path -LiteralPath (Join-Path $PartnerSdkRoot "$_\win64\steam_api64.dll") -PathType Leaf)
            })
            $missingX86 = @($expectedX86 | Where-Object {
                !(Test-Path -LiteralPath (Join-Path $PartnerSdkRoot "$_\win32\steam_api.dll") -PathType Leaf)
            })
            $reportX86 = @($releases | Where-Object {
                $null -ne $_.dlls -and
                @($_.dlls.PSObject.Properties.Name) -contains 'win32/steam_api.dll'
            } | ForEach-Object { [string]$_.label })
            $reportX86Missing = @($labels | Where-Object { $_ -notin $reportX86 })
            $reportX64 = @($releases | Where-Object {
                $null -ne $_.dlls -and
                @($_.dlls.PSObject.Properties.Name) -contains 'win64/steam_api64.dll'
            } | ForEach-Object { [string]$_.label })
            $reportX64Missing = @($expectedX64 | Where-Object { $_ -notin $reportX64 })
            $hashMismatch = @()
            foreach ($label in $labels) {
                $entry = $reportByLabel[$label]
                if ($null -eq $entry -or $null -eq $entry.dlls) { continue }
                foreach ($relative in @('win64/steam_api64.dll', 'win32/steam_api.dll')) {
                    $property = $entry.dlls.PSObject.Properties[$relative]
                    if ($null -eq $property) { continue }
                    $path = Join-Path $PartnerSdkRoot (Join-Path $label $relative)
                    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { continue }
                    $actualBytes = (Get-Item -LiteralPath $path).Length
                    $actualSha = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
                    if (
                        [long]$property.Value.bytes -ne $actualBytes -or
                        [string]$property.Value.sha256 -ne $actualSha
                    ) {
                        $hashMismatch += "$label/$relative"
                    }
                }
            }
            $labelMismatch = @(
                Compare-Object -ReferenceObject $labels -DifferenceObject $reportLabels
            )
            $partnerReady = (
                $labels.Count -gt 0 -and
                $expectedX64.Count -gt 0 -and
                $expectedX86.Count -gt 0 -and
                $labelMismatch.Count -eq 0 -and
                $archiveMissing.Count -eq 0 -and
                $missing.Count -eq 0 -and
                $missingX64.Count -eq 0 -and
                $missingX86.Count -eq 0 -and
                $archiveMismatch.Count -eq 0 -and
                $reportX86Missing.Count -eq 0 -and
                $reportX64Missing.Count -eq 0 -and
                $hashMismatch.Count -eq 0 -and
                $reportValid
            )
            if (!$partnerReady) {
                Write-Host "Partner SDK cache is incomplete ($($archiveMissing.Count) missing archives, $($missing.Count) release folders, $($missingX64.Count) x64 DLLs, $($missingX86.Count) x86 DLLs, $($labelMismatch.Count) report/lockfile differences, $($archiveMismatch.Count) archive pin differences, $($reportX86Missing.Count) report x86 omissions, $($reportX64Missing.Count) report x64 omissions, $($hashMismatch.Count) DLL hash mismatches, report accepted: $reportValid); keeping checked-in FlatSlotRegistry.g.cs."
            }
        }
    }
    if ($partnerReady) {
        Invoke-Checked python @(
            (Join-Path $tools 'generate_flat_registry.py'),
            '--emit-cs-partner-sdk',
            $PartnerSdkRoot,
            $flatOutput
        )
    } elseif (!(Test-Path -LiteralPath $flatOutput -PathType Leaf)) {
        throw "FlatSlotRegistry.g.cs is missing and no complete extracted partner SDK cache is available at $PartnerSdkRoot."
    } elseif (!$partnerCacheSeen) {
        Write-Host 'No extracted partner SDK cache; keeping checked-in FlatSlotRegistry.g.cs.'
    }
}
