#requires -Version 7.0
[CmdletBinding()]
param([switch] $Clean, [switch] $Check, [switch] $Zip)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
. (Join-Path $PSScriptRoot 'Artifacts.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/SteamShim.Demo'
$tests = Join-Path $repo 'tests/SteamShim.Demo.Tests'
$layout = Get-ArtifactsLayout -RepositoryRoot $repo
$targets = @(
    [pscustomobject]@{
        Architecture = 'x64'
        Rid = 'win-x64'
        Dest = $layout.DemoX64
        State = Join-Path $layout.Obj 'SteamShim.Demo/native-build/Release/net11.0-windows/win-x64'
        Names = @('SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
            'steam_api64.dll', 'raylib.dll', 'steam_appid.txt')
        Archive = Join-Path $layout.Demo 'SteamShim.Demo-win-x64.zip'
        Key = $null
        Stamp = $null
        Files = @()
    },
    [pscustomobject]@{
        Architecture = 'x86'
        Rid = 'win-x86'
        Dest = $layout.DemoX86
        State = Join-Path $layout.Obj 'SteamShim.Demo/native-build/Release/net11.0-windows/win-x86'
        Names = @('SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
            'steam_api.dll', 'raylib.dll', 'steam_appid.txt')
        Archive = Join-Path $layout.Demo 'SteamShim.Demo-win-x86.zip'
        Key = $null
        Stamp = $null
        Files = @()
    }
)
foreach ($target in $targets) {
    $target.Key = Join-Path $target.State 'DemoSigningKey.pub'
    $target.Stamp = Join-Path $target.State 'DemoPackage.inputs'
    $target.Files = @($target.Names | ForEach-Object { Join-Path $target.Dest $_ })
}
$stampLock = "$($targets[0].Stamp).lock"

function Get-DemoInputs {
    $inputs = @(Get-ChildItem -LiteralPath $project -File -Recurse |
        Where-Object { $_.Extension -in '.cs', '.csproj', '.targets', '.props', '.json', '.txt' -and
            [IO.Path]::GetRelativePath($project, $_.FullName) -notmatch '(^|[\\/])(bin|obj)[\\/]' } | ForEach-Object FullName)
    $inputs += @($PSCommandPath, "$PSScriptRoot/BuildSupport.ps1", "$repo/Directory.Build.props", "$repo/Directory.Build.targets",
        "$repo/Directory.Packages.props", "$repo/global.json", "$repo/.editorconfig")
    Get-BuildFingerprint -Files $inputs -Settings @($sdk, $revision, $env:VCToolsVersion, $env:WindowsSDKVersion)
}

function Get-DemoPackageFingerprint([string] $SourceHash, $Targets) {
    $files = [Collections.Generic.List[string]]::new()
    foreach ($target in $Targets) {
        foreach ($file in $target.Files) { $files.Add($file) }
        $files.Add($target.Key)
    }
    Get-BuildFingerprint -Files $files.ToArray() -Settings @($SourceHash)
}

function Test-DemoPackage([string] $Folder, [string] $PublicKey, [string] $Architecture) {
    & (Join-Path $tests 'Check-Publish.ps1') -PublishDir $Folder -PublicKeyFile $PublicKey -Architecture $Architecture
    if ($LASTEXITCODE -ne 0) { throw "Demo verification failed for $Architecture." }
}

# Only replace outputs owned by this task. Leave local screenshots and reports in place.
function Install-DemoPackages([object[]] $Entries, [string] $BackupRoot) {
    $installed = [Collections.Generic.List[object]]::new()
    try {
        foreach ($entry in $Entries) {
            $path = $entry.Path
            $directory = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            $backupDirectory = [IO.Directory]::CreateDirectory((Join-Path $BackupRoot $entry.Architecture))
            $saved = Join-Path $backupDirectory.FullName (Split-Path -Leaf $path)
            $hadOld = [IO.File]::Exists($path)
            if ($hadOld) { [IO.File]::Move($path, $saved) }
            $installed.Add([pscustomobject]@{ Path = $path; Saved = $saved; HadOld = $hadOld })
            if ($entry.Source) { [IO.File]::Move($entry.Source, $path) }
        }
    } catch {
        for ($i = $installed.Count - 1; $i -ge 0; $i--) {
            $item = $installed[$i]
            try {
                if ($item.HadOld) {
                    if ([IO.File]::Exists($item.Saved)) { [IO.File]::Move($item.Saved, $item.Path, $true) }
                } elseif ([IO.File]::Exists($item.Path)) {
                    [IO.File]::Delete($item.Path)
                }
            } catch {
                # Continue restoring the remaining files before surfacing the original error.
            }
        }
        throw
    }
}

Push-Location -LiteralPath $repo
$lock = $null
$work = $null
try {
    foreach ($target in $targets) {
        foreach ($path in $target.Dest, $target.State) {
            $directory = [IO.Directory]::CreateDirectory($path)
            if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Expected a regular directory at $path."
            }
        }
    }
    $lock = [IO.File]::Open($stampLock, 'OpenOrCreate', 'ReadWrite', 'None')
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the .NET SDK.' }
    $revision = if (Test-Path -LiteralPath "$repo/.git") { git rev-parse HEAD }
    $sourceHash = Get-DemoInputs
    $fingerprint = Get-DemoPackageFingerprint $sourceHash $targets
    $reuse = !$Clean -and @($targets | Where-Object {
            [IO.File]::Exists($_.Stamp) -and [IO.File]::ReadAllText($_.Stamp) -eq $fingerprint
        }).Count -eq $targets.Count
    if ($Check) {
        # The shared test runner is restored for both x64 and x86 contexts, so
        # its RID-specific lock section depends on the preceding restore.
        # Locked mode would fail with NU1004 after a full solution or x86 run.
        Invoke-Checked dotnet @('run', '--project', $tests, '-c', 'Release')
    }
    if (!$reuse -or $Zip) {
        $work = (New-Item -ItemType Directory -Path (Join-Path $layout.Work ".demo-$([guid]::NewGuid().ToString('N'))")).FullName
    }
    if ($reuse) {
        Write-Host 'Unchanged demo. Verifying the signed x64 and x86 packages.'
        foreach ($target in $targets) {
            Test-DemoPackage $target.Dest $target.Key $target.Architecture
        }
    } else {
        $staged = [Collections.Generic.List[object]]::new()
        foreach ($target in $targets) {
            $stage = Join-Path $work "package-$($target.Rid)"
            $stageKey = Join-Path $work "key-$($target.Rid).pub"
            $options = @('publish', $project, '-c', 'Release', '-r', $target.Rid, '-o', $stage,
                '-p:SteamAppId=480', '-p:SteamDlcId=110902',
                "-p:DemoPublicKeyFile=$stageKey")
            if ($Clean) { $options += "-p:ArtifactsRoot=$work" }
            Invoke-Checked dotnet $options
            if (Compare-Object $target.Names @((Get-ChildItem -LiteralPath $stage -Force).Name)) {
                throw "Unexpected files in the $($target.Architecture) demo package."
            }
            Test-DemoPackage $stage $stageKey $target.Architecture
            if ($sourceHash -ne (Get-DemoInputs)) { throw 'Demo inputs changed during publish. Run the build again.' }
            $staged.Add([pscustomobject]@{ Target = $target; Stage = $stage; Key = $stageKey })
        }
        $entries = [Collections.Generic.List[object]]::new()
        foreach ($item in $staged) {
            $target = $item.Target
            foreach ($name in $target.Names) {
                $entries.Add([pscustomobject]@{
                    Architecture = $target.Architecture
                    Path = Join-Path $target.Dest $name
                    Source = Join-Path $item.Stage $name
                })
            }
            $entries.Add([pscustomobject]@{
                Architecture = $target.Architecture
                Path = $target.Key
                Source = $item.Key
            })
            # Older releases and architecture import libraries are not package assets.
            foreach ($stale in 'SteamShim.Demo.pdb', 'steam_api64.lib', 'steam_api.lib') {
                $entries.Add([pscustomobject]@{
                    Architecture = $target.Architecture
                    Path = Join-Path $target.Dest $stale
                    Source = $null
                })
            }
        }
        Install-DemoPackages $entries.ToArray() $work
        $installedFingerprint = Get-DemoPackageFingerprint $sourceHash $targets
        foreach ($target in $targets) {
            [IO.File]::WriteAllText($target.Stamp, $installedFingerprint)
        }
    }
    if ($Zip) {
        foreach ($target in $targets) {
            $archive = $target.Archive
            $candidate = Join-Path $work "package-$($target.Rid).zip"
            Compress-Archive -LiteralPath $target.Files -DestinationPath $candidate
            [IO.File]::Move($candidate, $archive, $true)
            Write-Host "Archive: $archive"
        }
    }
    $allFiles = @($targets | ForEach-Object { $_.Files })
    $bytes = (Get-Item -LiteralPath $allFiles | Measure-Object Length -Sum).Sum
    Write-Host ('Demo ready in {0} (x64) and {1} (x86) ({2:N2} MiB)' -f $targets[0].Dest, $targets[1].Dest, ($bytes / 1MB))
} finally {
    if ($lock) { $lock.Dispose() }
    if ($work -and (Test-Path -LiteralPath $work)) {
        $temp = Get-Item -LiteralPath $work -Force
        if ($temp.Parent.FullName -eq $layout.Work -and $temp.Name -match '^\.demo-[a-f0-9]{32}$' -and
            !($temp.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $temp.FullName -Recurse -Force
        }
    }
    Pop-Location
}
