#requires -Version 7.0
[CmdletBinding()]
param([switch] $Clean, [switch] $Check, [switch] $Zip)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'BuildSupport.ps1')
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/SteamShim.Demo'
$tests = Join-Path $repo 'tests/SteamShim.Demo.Tests'
$artifacts = Join-Path $repo 'artifacts'
$dest = Join-Path $artifacts 'demo'
$state = Join-Path $artifacts 'managed/obj/SteamShim.Demo/native-build/Release/net11.0-windows/win-x64'
$key = Join-Path $state 'DemoSigningKey.pub'
$stamp = Join-Path $state 'DemoPackage.inputs'
$names = @('SteamShim.Demo.exe', 'SteamShim.Demo.exe.sha256', 'SteamShim.Demo.exe.sig',
    'steam_api64.dll', 'raylib.dll', 'steam_appid.txt')
$files = @($names | ForEach-Object { Join-Path $dest $_ })

function Get-DemoInputs {
    $inputs = @(Get-ChildItem -LiteralPath $project -File -Recurse |
        Where-Object { $_.Extension -in '.cs', '.csproj', '.targets', '.props', '.json', '.txt' -and
            [IO.Path]::GetRelativePath($project, $_.FullName) -notmatch '(^|[\\/])(bin|obj)[\\/]' } | ForEach-Object FullName)
    $inputs += @($PSCommandPath, "$PSScriptRoot/BuildSupport.ps1", "$repo/Directory.Build.props", "$repo/Directory.Build.targets",
        "$repo/Directory.Packages.props", "$repo/global.json", "$repo/.editorconfig")
    Get-BuildFingerprint -Files $inputs -Settings @($sdk, $revision, $env:VCToolsVersion, $env:WindowsSDKVersion)
}

function Test-DemoPackage([string] $Folder, [string] $PublicKey) {
    & (Join-Path $tests 'Check-Publish.ps1') -PublishDir $Folder -PublicKeyFile $PublicKey
    if ($LASTEXITCODE -ne 0) { throw 'Demo verification failed.' }
}

# Only replace outputs owned by this task. Leave local screenshots and reports in place.
function Install-DemoPackage([string] $Stage) {
    $backup = [IO.Directory]::CreateDirectory((Join-Path $work 'previous')).FullName
    $targets = [ordered]@{}
    foreach ($name in $names) { $targets[(Join-Path $dest $name)] = Join-Path $Stage $name }
    $targets[$key] = Join-Path $work 'key.pub'
    # Older releases included both these build products.
    $targets[(Join-Path $dest 'SteamShim.Demo.pdb')] = $null
    $targets[(Join-Path $dest 'steam_api64.lib')] = $null
    $installed = @()
    try {
        foreach ($path in $targets.Keys) {
            $saved = Join-Path $backup (Split-Path -Leaf $path)
            if ([IO.File]::Exists($path)) { [IO.File]::Move($path, $saved) }
            $installed += $path
            if ($targets[$path]) { [IO.File]::Move($targets[$path], $path) }
        }
    } catch {
        foreach ($path in $installed) {
            $saved = Join-Path $backup (Split-Path -Leaf $path)
            if ([IO.File]::Exists($saved)) { [IO.File]::Move($saved, $path, $true) }
            elseif ([IO.File]::Exists($path)) { [IO.File]::Delete($path) }
        }
        throw
    }
}

Push-Location -LiteralPath $repo
$lock = $null
$work = $null
try {
    foreach ($path in $dest, $state) {
        $directory = [IO.Directory]::CreateDirectory($path)
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Expected a regular directory at $path."
        }
    }
    $lock = [IO.File]::Open("$stamp.lock", 'OpenOrCreate', 'ReadWrite', 'None')
    $sdk = dotnet --version
    if ($LASTEXITCODE -ne 0) { throw 'Cannot determine the .NET SDK.' }
    $revision = if (Test-Path -LiteralPath "$repo/.git") { git rev-parse HEAD }
    $sourceHash = Get-DemoInputs
    $reuse = !$Clean -and [IO.File]::Exists($stamp) -and
        [IO.File]::ReadAllText($stamp) -eq (Get-BuildFingerprint -Files ($files + $key) -Settings $sourceHash)
    if ($Check) {
        Invoke-Checked dotnet @('run', '--project', $tests, '-c', 'Release', '-p:RestoreLockedMode=true')
    }
    if (!$reuse -or $Zip) {
        $work = (New-Item -ItemType Directory -Path (Join-Path $artifacts ".demo-$([guid]::NewGuid().ToString('N'))")).FullName
    }
    if ($reuse) {
        Write-Host 'Unchanged demo. Verifying the signed package.'
        Test-DemoPackage $dest $key
    } else {
        $stage = Join-Path $work 'package'
        $options = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '-o', $stage,
            '-p:SteamAppId=480', '-p:SteamDlcId=110902', '-p:RestoreLockedMode=true', "-p:DemoPublicKeyFile=$work/key.pub")
        if ($Clean) { $options += "-p:ArtifactsRoot=$work/managed" }
        Invoke-Checked dotnet $options
        if (Compare-Object $names @((Get-ChildItem -LiteralPath $stage -Force).Name)) {
            throw 'Unexpected files in the demo package.'
        }
        Test-DemoPackage $stage "$work/key.pub"
        if ($sourceHash -ne (Get-DemoInputs)) { throw 'Demo inputs changed during publish. Run the build again.' }
        Install-DemoPackage $stage
        [IO.File]::WriteAllText($stamp, (Get-BuildFingerprint -Files ($files + $key) -Settings $sourceHash))
    }
    if ($Zip) {
        $archive = Join-Path $artifacts 'SteamShim.Demo-win-x64.zip'
        $candidate = Join-Path $work 'package.zip'
        Compress-Archive -LiteralPath $files -DestinationPath $candidate
        [IO.File]::Move($candidate, $archive, $true)
        Write-Host "Archive: $archive"
    }
    $bytes = (Get-Item -LiteralPath $files | Measure-Object Length -Sum).Sum
    Write-Host ('Demo ready in {0} ({1:N2} MiB)' -f $dest, ($bytes / 1MB))
} finally {
    if ($lock) { $lock.Dispose() }
    if ($work -and (Test-Path -LiteralPath $work)) {
        $temp = Get-Item -LiteralPath $work -Force
        if ($temp.Parent.FullName -eq $artifacts -and $temp.Name -match '^\.demo-[a-f0-9]{32}$' -and
            !($temp.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $temp.FullName -Recurse -Force
        }
    }
    Pop-Location
}
