[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Release',
    [string]$DotNetExecutable = 'dotnet',
    [string]$PortableToolchainRoot = '',
    [string]$ArtifactsDirectory = '',
    [switch]$SkipNativeSmoke
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$taskRoot = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
. (Join-Path $PSScriptRoot 'Artifacts.ps1')
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $taskRoot 'artifacts' }
$layout = Get-ArtifactsLayout -RepositoryRoot $taskRoot -Root $ArtifactsDirectory
$ArtifactsDirectory = $layout.Root
$managedRoot = $layout.BuildRoot
$workRoot = $layout.Work
$outputRoot = $layout.VerifiedX64
$reportsRoot = $layout.Reports
$localDotNet = Join-Path $taskRoot '.dotnet\dotnet.exe'
if ($DotNetExecutable -eq 'dotnet' -and (Test-Path -LiteralPath $localDotNet)) { $DotNetExecutable = $localDotNet }
$DotNetExecutable = (Get-Command $DotNetExecutable -ErrorAction Stop).Source
$savedEnvironment = @{}
foreach ($name in @('PATH','LIB','INCLUDE','DOTNET_ROOT','DOTNET_ROOT_X64','STEAMSHIM_GENERATION_REPORTS','PYTHONDONTWRITEBYTECODE')) {
    $savedEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
$script:buildTimings = [ordered]@{}
$totalTimer = [Diagnostics.Stopwatch]::StartNew()
Push-Location $taskRoot
try {
    Invoke-BuildStep 'Build scripts' {
        & (Join-Path $taskRoot 'tests/Check-Build.ps1') 6>$null
    }
    $null = New-Item -ItemType Directory -Force $managedRoot,$workRoot,$outputRoot,$reportsRoot
    $dotnetRoot = Split-Path -Parent $DotNetExecutable
    $env:DOTNET_ROOT = $dotnetRoot
    $env:DOTNET_ROOT_X64 = $dotnetRoot
    $env:PATH = $dotnetRoot + ';' + $env:PATH
    $env:STEAMSHIM_GENERATION_REPORTS = Join-Path $reportsRoot 'generation'
    $env:PYTHONDONTWRITEBYTECODE = '1'
    if ($PortableToolchainRoot) { Set-PortableCppToolchain ([IO.Path]::GetFullPath($PortableToolchainRoot)) }
    else { $null = Initialize-CppBuildEnvironment }
    $null = Get-Command python,cl,link
    [xml]$properties = Get-Content -LiteralPath (Join-Path $taskRoot 'Directory.Build.props') -Raw
    $framework = [string]$properties.Project.PropertyGroup.TargetFramework
    $minhookDependency = Get-Content -LiteralPath (Join-Path $taskRoot 'dependencies\MinHook\dependency.json') -Raw | ConvertFrom-Json
    $buildProperties = @(('-p:ArtifactsRoot=' + $managedRoot),'-p:IlcUseEnvironmentalTools=true','-p:CppCompiler=cl')
    $solution = Join-Path $taskRoot 'SteamShim.sln'
    Invoke-BuildStep 'Restore' {
        Invoke-Checked $DotNetExecutable (@('restore',$solution,'-r','win-x64','--nologo') + $buildProperties)
        Invoke-Checked $DotNetExecutable @('tool','restore','--tool-manifest',(Join-Path $taskRoot '.config\dotnet-tools.json'))
    }
    Invoke-BuildStep 'Generate and format' {
        & (Join-Path $PSScriptRoot 'Generate.ps1') -DotNetExecutable $DotNetExecutable -ArtifactsDirectory $ArtifactsDirectory -NoRestore
    }
    Invoke-BuildStep 'Evidence tool checks' {
        Invoke-Checked python @((Join-Path $taskRoot 'tools\internal\derive_abi_history.py'),'--download-only')
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\catalog_import_checks.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\struct_layout_checks.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\snapshot_register_checks.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\generator_evidence_checks.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\flat_registry_checks.py'))
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\partner_sdk_checks.py'))
    }
    Invoke-BuildStep 'Solution build and managed checks' {
        Invoke-Checked $DotNetExecutable (@('build',$solution,'-c',$Configuration,'--no-restore','--nologo','-m') + $buildProperties)
        Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Native.Tests\$Configuration\$framework\SteamShim.Native.Tests.dll"),(Join-Path $workRoot 'tests'))
        Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Core.Tests\$Configuration\$framework\SteamShim.Core.Tests.dll"))
        Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Shell.Tests\$Configuration\$framework\SteamShim.Shell.Tests.dll"))
        Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Launcher.Tests\$Configuration\$framework\win-x64\SteamShim.Launcher.Tests.dll"))
        Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Overlay.Tests\$Configuration\$framework-windows\win-x64\SteamShim.Overlay.Tests.dll"))
    }
    Invoke-BuildStep 'API snapshots' {
        $verifier = Join-Path $managedRoot "bin\ContractVerifier\$Configuration\$framework\ContractVerifier.dll"
        & (Join-Path $taskRoot 'tests/Check-ContractVerifier.ps1') -Verifier $verifier -DotNetExecutable $DotNetExecutable
        Invoke-Checked $DotNetExecutable @($verifier,'--verify',
            (Join-Path $managedRoot "bin\SteamShim.Core\$Configuration\$framework\SteamShim.Core.dll"),
            (Join-Path $managedRoot "bin\SteamShim.Native\$Configuration\$framework\SteamShim.dll"),(Join-Path $taskRoot 'tests\Shared\Contracts'))
    }
    Invoke-BuildStep 'NativeAOT publish' {
        # The Native x86 runtime suite at the end of the previous verification
        # restores SteamShim.Native with win-x86 assets. Re-assert both x64
        # NativeAOT graphs immediately before the --no-restore publishes so a
        # stale project.assets.json cannot fail with NETSDK1047.
        foreach ($projectName in @('SteamShim.Native', 'SteamShim.Overlay')) {
            Invoke-Checked $DotNetExecutable (@(
                'restore', (Join-Path $taskRoot "src\$projectName\$projectName.csproj"),
                '-r', 'win-x64', '--nologo'
            ) + $buildProperties)
        }
        foreach ($projectName in @('SteamShim.Native','SteamShim.Overlay')) {
            $project = Join-Path $taskRoot "src\$projectName\$projectName.csproj"
            $publishArguments = @('publish',$project,'-c',$Configuration,'--no-restore','-o',(Join-Path $workRoot $projectName),'--nologo')
            if ($projectName -eq 'SteamShim.Native') { $publishArguments += '-r','win-x64' }
            Invoke-Checked $DotNetExecutable ($publishArguments + $buildProperties)
        }
    }
    $nativeDll = Join-Path $outputRoot 'SteamShim.dll'
    $overlayPublish = Join-Path $workRoot 'SteamShim.Overlay'
    $overlayDll = Join-Path $outputRoot 'SteamShim.Overlay.dll'
    Invoke-BuildStep 'Package and verify native DLLs' {
        Invoke-NativeFinalization $taskRoot (Join-Path $workRoot 'SteamShim.Native\SteamShim.dll') $nativeDll
        # The Overlay host ABI is ordinal-only in every configuration: hide
        # the seven export names and pin ordinals 1..7 before the C tests.
        # Prefer the raw native\ image, so a previously finalized publish\ copy
        # can never be fed into the finalizer a second time.
        $overlayNative = Join-Path $managedRoot "bin\SteamShim.Overlay\$Configuration\net11.0-windows\win-x64\native\SteamShim.Overlay.dll"
        $overlayRaw = if (Test-Path -LiteralPath $overlayNative -PathType Leaf) {
            $overlayNative
        } else {
            Join-Path $overlayPublish 'SteamShim.Overlay.dll'
        }
        Invoke-OverlayFinalization $taskRoot $overlayRaw $overlayDll -Configuration $Configuration
        # MinHook is linked statically into SteamShim.dll - no hook DLL ships.
        Copy-Item -LiteralPath (Join-Path $taskRoot 'src\SteamShim.Overlay\SteamShim.Overlay.h') -Destination $outputRoot -Force
        if (!(Test-Path -LiteralPath (Join-Path $outputRoot 'SteamShim.ini'))) {
            Copy-Item -LiteralPath (Join-Path $taskRoot 'config\SteamShim.ini') -Destination $outputRoot
        }
        Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\verify_pe.py'),$nativeDll,(Join-Path $workRoot 'SteamShim.Native\SteamShim.dll'),'--configuration',$Configuration)
    }
    if (!$SkipNativeSmoke) {
        Invoke-BuildStep 'Native runtime checks' {
            $lifetimeRoot = Join-Path $workRoot 'sdk-lifetime'
            $null = New-Item -ItemType Directory -Force $lifetimeRoot
            Push-Location $lifetimeRoot
            try {
                Invoke-Checked cl @('/nologo','/LD','/O2','/MT','/Fe:steam_api64.dll',(Join-Path $taskRoot 'tests\SteamShim.Native.Tests\steam_api_lifetime.c'),'/link','/Brepro')
                $incomplete = Join-Path $lifetimeRoot 'incomplete'
                $null = New-Item -ItemType Directory -Force $incomplete
                Invoke-Checked cl @('/nologo','/LD','/O2','/MT','/DOMIT_UTILITIES',('/Fe:' + (Join-Path $incomplete 'steam_api64.dll')),('/Fo:' + (Join-Path $incomplete 'steam_api_lifetime.obj')),(Join-Path $taskRoot 'tests\SteamShim.Native.Tests\steam_api_lifetime.c'),'/link','/Brepro')
            } finally { Pop-Location }
            Invoke-Checked $DotNetExecutable @((Join-Path $managedRoot "bin\SteamShim.Overlay.Tests\$Configuration\$framework-windows\win-x64\SteamShim.Overlay.Tests.dll"),'--probe-lifetime',(Join-Path $lifetimeRoot 'steam_api64.dll'))
            $smokeRoot = Join-Path $workRoot 'smoke'
            $null = New-Item -ItemType Directory -Force $smokeRoot
            $mockDll = Join-Path $smokeRoot 'steamclient-mock.dll'
            Push-Location $smokeRoot
            try { Invoke-Checked cl @('/nologo','/LD','/O2','/MT',('/Fe:' + $mockDll),(Join-Path $taskRoot 'tests\SteamShim.Native.Tests\native_mock.c'),'/link','/Brepro') }
            finally { Pop-Location }
            Copy-Item -LiteralPath $nativeDll -Destination $smokeRoot -Force
            Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\native_smoke.py'),(Join-Path $smokeRoot 'SteamShim.dll'),'--result',(Join-Path $reportsRoot 'native.json'))
            Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\native_smoke.py'),(Join-Path $smokeRoot 'SteamShim.dll'),'--hide-module','--result',(Join-Path $reportsRoot 'native-extra.json'))
            $protocolRoot = Join-Path $workRoot ('protocol-' + [guid]::NewGuid().ToString('N'))
            $null = New-Item -ItemType Directory -Force $protocolRoot
                Copy-Item -LiteralPath $nativeDll,$mockDll -Destination $protocolRoot -Force
            Invoke-Checked python @((Join-Path $taskRoot 'tests\SteamShim.Native.Tests\native_protocol_snapshot.py'),$protocolRoot,
                (Join-Path $reportsRoot 'protocol.json'),'--expected',(Join-Path $taskRoot 'tests\Shared\Contracts\native-protocol.json'))
            $overlayChecks = Join-Path $workRoot 'overlay-checks'
            $null = New-Item -ItemType Directory -Force $overlayChecks
            $overlayLibrary = Join-Path $managedRoot "bin\SteamShim.Overlay\$Configuration\$framework-windows\win-x64\native\SteamShim.Overlay.lib"
            if (!(Test-Path -LiteralPath $overlayLibrary -PathType Leaf)) {
                $alternateLibrary = Join-Path $managedRoot "bin\SteamShim.Overlay\x64\$Configuration\$framework-windows\win-x64\native\SteamShim.Overlay.lib"
                if (Test-Path -LiteralPath $alternateLibrary -PathType Leaf) { $overlayLibrary = $alternateLibrary }
            }
            if (!(Test-Path -LiteralPath $overlayLibrary -PathType Leaf)) {
                throw "SteamShim.Overlay import library is missing after publish: $overlayLibrary"
            }
            Copy-Item -LiteralPath $overlayDll -Destination $overlayChecks -Force
            Push-Location $overlayChecks
            try {
                $header = Join-Path $taskRoot 'src\SteamShim.Overlay'
                Invoke-Checked cl @('/nologo','/O2','/MT',('/I' + $header),'/Fe:NativeCheck.exe',(Join-Path $taskRoot 'tests\SteamShim.Overlay.Tests\NativeCheck.c'),'/link',$overlayLibrary,'/Brepro')
                Invoke-Checked (Join-Path $overlayChecks 'NativeCheck.exe') @()
                Invoke-Checked cl @('/nologo','/O2','/MT','/EHsc',('/I' + $header),'/Fe:NativeSdkCheck.exe',(Join-Path $taskRoot 'tests\SteamShim.Overlay.Tests\NativeSdkCheck.cpp'),'/link',$overlayLibrary,'d3d11.lib','dxgi.lib','user32.lib','/Brepro')
            } finally { Pop-Location }
        }
    }
    Invoke-BuildStep 'Native x86 runtime checks' {
        # Keep this after all x64 restore/build/publish consumers: restoring
        # the Native project for win-x86 rewrites its assets for that RID.
        & (Join-Path $taskRoot 'tests/Check-NativeX86.ps1') -Configuration $Configuration
    }
    $totalTimer.Stop()
    $summary = [ordered]@{
        configuration = $Configuration; runtime = 'win-x64'; passed = $true
        native_checks_run = !$SkipNativeSmoke; minhook_implementation = 'static link into SteamShim.dll'; minhook_version = $minhookDependency.version
        seconds = [Math]::Round($totalTimer.Elapsed.TotalSeconds, 3); steps = $script:buildTimings
        dlls = @(Get-ChildItem -LiteralPath $outputRoot -Filter '*.dll' | ForEach-Object {
            [ordered]@{ name = $_.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
        })
    }
    [IO.File]::WriteAllText((Join-Path $reportsRoot 'build.json'),($summary | ConvertTo-Json -Depth 6),[Text.UTF8Encoding]::new($false))
    Write-Host "Built and verified: $outputRoot"
} finally {
    Pop-Location
    foreach ($name in $savedEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name,$savedEnvironment[$name],'Process') }
}
