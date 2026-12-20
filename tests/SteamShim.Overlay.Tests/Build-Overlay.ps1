#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ArtifactsDirectory,
    [string]$PortableToolchainRoot,
    [string]$DotNetExecutable,
    [switch]$OfflineOnly,
    [switch]$WithVulkan,
    [switch]$WithSymbols,
    [switch]$CheckFormatting
)
$ErrorActionPreference='Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $root 'build\Artifacts.ps1')
if (!$ArtifactsDirectory) { $ArtifactsDirectory = Join-Path $root 'artifacts' }
$layout = Get-ArtifactsLayout -RepositoryRoot $root -Root $ArtifactsDirectory
$ArtifactsDirectory = $layout.Root
# -WithSymbols is a separate diagnostic build: it gets its own bin/obj root,
# report directory and raw publish directory so it cannot replace the normal
# overlay output.
$managed = if ($WithSymbols) { $layout.OverlaySymbols } else { $layout.BuildRoot }
$native = $layout.OverlayChecks
$reports = if ($WithSymbols) { $layout.OverlaySymbolReports } else { $layout.OverlayReports }
$publish = if ($WithSymbols) { Join-Path $layout.Work 'overlay-symbols-publish' } else { $layout.OverlayPublish }
$vulkan = $layout.VulkanHeaders
$null=New-Item -ItemType Directory -Force -Path $native,$reports
if (!$DotNetExecutable) {
    $DotNetExecutable = Join-Path $root '.dotnet\dotnet.exe'
    if (!(Test-Path -LiteralPath $DotNetExecutable)) { $DotNetExecutable='dotnet' }
}
$dotnet=(Get-Command $DotNetExecutable -ErrorAction Stop).Source
. (Join-Path $root 'build\BuildSupport.ps1')
$original=@{}
foreach($key in 'PATH','LIB','INCLUDE','DOTNET_ROOT','DOTNET_ROOT_X64') {
    $original[$key]=[Environment]::GetEnvironmentVariable($key,'Process')
}
$project=Join-Path $PSScriptRoot 'SteamShim.Overlay.Tests.csproj'
$source=Join-Path $root 'src\SteamShim.Overlay'
$props=@("-p:ArtifactsRoot=$managed",'-p:IlcUseEnvironmentalTools=true')
if ($WithSymbols) { $props+='-p:OverlaySymbols=true' }
$run=[ordered]@{started=[DateTimeOffset]::UtcNow; state='running'; offline=0; native='not run'; vulkan=$WithVulkan.IsPresent}
function Save-OverlayBuild {
    $tmp=Join-Path $reports "build-$PID.tmp"
    $run | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $tmp -Encoding utf8
    [IO.File]::Move($tmp,(Join-Path $reports 'overlay-build.json'),$true)
}
Push-Location -LiteralPath $root
try {
    Save-OverlayBuild
    $env:DOTNET_ROOT=Split-Path -Parent $dotnet
    $env:DOTNET_ROOT_X64=$env:DOTNET_ROOT
    $env:PATH="$env:DOTNET_ROOT;$env:PATH"
    if ($CheckFormatting) {
        Invoke-Checked $dotnet @('tool','restore')
        Invoke-Checked $dotnet @('tool','run','csharpier','--','check',$source,$PSScriptRoot)
    }
    Invoke-Checked $dotnet (@('restore',$project,'--locked-mode') + $props)
    Invoke-Checked $dotnet (@('test',$project,'--no-restore','-c','Release','--nologo','--logger','trx;LogFileName=offline.trx','--results-directory',$reports,'--blame-hang-timeout','120s') + $props)
    [xml]$trx=Get-Content -LiteralPath (Join-Path $reports 'offline.trx') -Raw
    $counts=$trx.TestRun.ResultSummary.Counters
    $run.offline=[int]$counts.passed
    $testsDll=Join-Path $managed 'bin\SteamShim.Overlay.Tests\Release\net11.0-windows\win-x64\SteamShim.Overlay.Tests.dll'
    # The expected count is the runner's own inventory, not a hard-coded
    # number that drifts whenever a scenario is added.
    $scenarioLine=& $dotnet $testsDll --count
    if ($LASTEXITCODE -ne 0) {throw 'Scenario inventory failed.'}
    $expected=[int]($scenarioLine | Select-Object -Last 1)
    if ($run.offline -ne $expected -or $run.offline -ne [int]$counts.total) {throw 'Incomplete offline suite.'}
    $bench=& $dotnet $testsDll --benchmark
    if ($LASTEXITCODE -ne 0) {throw 'Polling benchmark failed.'}
    $run.benchmark=$bench | ConvertFrom-Json
    $bench | Set-Content -LiteralPath "$reports\performance.json" -Encoding utf8
    if (!$OfflineOnly) {
        if ($PortableToolchainRoot) { Set-PortableCppToolchain ([IO.Path]::GetFullPath($PortableToolchainRoot)) }
        $null=Get-Command cl.exe,link.exe -ErrorAction Stop
        Invoke-Checked $dotnet (@('publish',(Join-Path $source 'SteamShim.Overlay.csproj'),'-c','Release','--no-restore','--nologo','-o',$publish) + $props)
        $lib=Join-Path $managed 'bin\SteamShim.Overlay\Release\net11.0-windows\win-x64\native\SteamShim.Overlay.lib'
        $extra=@()
        if ($WithVulkan) {
            $include=New-Item -ItemType Directory -Force -Path $vulkan
            $hashes=@{
                'vk_platform.h'='DFCA6A95C7B511FDCF731D09C30FC145EF1801BEF53799F4BCFDBE00A936CD48'
                'vulkan_core.h'='B2E7E3BE29A4CCB12FF169C8EBB4850EE9295CC1904F74D795CAB5DD64BA1060'
                'vulkan_win32.h'='428652600E7245708EAD75BFADF2D9FF4F6C1DA8E063479AD33D3D09230E699D'
            }
            foreach($file in $hashes.Keys) {
                $path=Join-Path $include.FullName $file
                if (!(Test-Path -LiteralPath $path)) {
                    Invoke-WebRequest -Uri "https://raw.githubusercontent.com/KhronosGroup/Vulkan-Headers/v1.2.198/include/vulkan/$file" -OutFile $path -TimeoutSec 30
                }
                if ((Get-FileHash -LiteralPath $path).Hash -ne $hashes[$file]) {throw "Unexpected header digest for $file"}
            }
            $extra=@('/DCHECK_VULKAN',"/I$($include.FullName)")
        }
        Push-Location -LiteralPath $native
        try {
            Copy-Item -LiteralPath (Join-Path $publish 'SteamShim.Overlay.dll') -Destination $native -Force
            $flags=@('/nologo','/O2','/MT','/Brepro','/W3','/WX',"/I$source")
            Invoke-Checked cl.exe ($flags + @('/Fe:NativeCheck.exe',"$PSScriptRoot\NativeCheck.c",'/link',$lib,'/Brepro'))
            Invoke-Checked cl.exe ($flags + $extra + @('/EHsc','/std:c++17','/Fe:NativeSdkCheck.exe',"$PSScriptRoot\NativeSdkCheck.cpp",'/link',$lib,'d3d11.lib','dxgi.lib','user32.lib','/Brepro'))
            $proc=Start-Process -FilePath "$native\NativeCheck.exe" -WindowStyle Hidden -WorkingDirectory $native -PassThru -RedirectStandardOutput "$reports\native.log" -RedirectStandardError "$reports\native-errors.log"
            try {
                if (!$proc.WaitForExit(20000)) {
                    $proc.Kill()
                    $null=$proc.WaitForExit(3000)
                    throw 'Native overlay test exceeded 20 seconds.'
                }
                $proc.WaitForExit()
                $nativeLog=Get-Content -LiteralPath "$reports\native.log"
                if ($proc.ExitCode -ne 0 -or $nativeLog -cnotcontains 'PASS: native Windows x64 API (host-driven, name resolution)') {
                    throw "Native check failed ($($proc.ExitCode)) $nativeLog"
                }
            } finally { $proc.Dispose() }
            $nativeLog | Write-Host
            $run.native=if($nativeLog -match '^SKIP:'){'exports only'}else{'passed'}
            $run.sha256=(Get-FileHash -LiteralPath "$native\SteamShim.Overlay.dll").Hash
        } finally {Pop-Location}
    }
    $run.state='passed'
} catch {
    $run.state='failed'
    $run.error=$_.Exception.Message
    throw
} finally {
    Pop-Location
    foreach($key in $original.Keys) {[Environment]::SetEnvironmentVariable($key,$original[$key],'Process')}
    $run.finished=[DateTimeOffset]::UtcNow
    Save-OverlayBuild
}
