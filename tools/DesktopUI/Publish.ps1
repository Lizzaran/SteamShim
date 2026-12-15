#requires -Version 7.0
param(
    [ValidateSet('Launcher','Configurator','Both')][string] $Application='Both',
    [switch] $NoRestore
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$project=Join-Path $PSScriptRoot 'DesktopUI.csproj'
$options=@()
if ($NoRestore) { $options+='--no-restore' }
Push-Location -LiteralPath $root
try {
    foreach ($mode in 'Launcher','Configurator') {
        if ($Application -notin 'Both',$mode) { continue }
        $dest=[IO.Directory]::CreateDirectory((Join-Path $root "artifacts\managed\bin\SteamShim.$mode\Release\net11.0"))
        $name="SteamShim$mode.GUI.exe"
        $release=Join-Path $dest.FullName $name
        $old=if (Test-Path -LiteralPath $release){(Get-FileHash -LiteralPath $release).Hash}
        # Only the single published file is staged. Reuse SDK intermediates across builds.
        $stage=New-Item -ItemType Directory -Path (Join-Path $dest.FullName ('.desktop-'+[Guid]::NewGuid().ToString('N')))
        $candidate=Join-Path $stage.FullName $name
        try {
            dotnet publish $project -c Release "-p:UiMode=$mode" -o $stage.FullName --nologo @options
            if ($LASTEXITCODE -ne 0){throw "$mode publish failed"}
            if (@(Get-ChildItem -LiteralPath $stage.FullName -Force).Count -ne 1 -or !(Test-Path -LiteralPath $candidate -PathType Leaf)){throw "Expected only $name in publish output"}
            $digest=dotnet msbuild $project -nologo -t:DesktopFingerprint -getProperty:DesktopFingerprint "-p:UiMode=$mode" -p:Configuration=Release
            if ($LASTEXITCODE -ne 0 -or $digest -notmatch '^[A-F0-9]{64}$'){throw 'Cannot determine desktop build ID'}
            $start=[Diagnostics.ProcessStartInfo]::new($candidate,'--ui-check')
            $start.WorkingDirectory=$stage.FullName
            $start.UseShellExecute=$false
            $start.WindowStyle=[Diagnostics.ProcessWindowStyle]::Hidden
            $start.Environment['STEAMSHIM_TEST_BUILD']=$digest
            $child=[Diagnostics.Process]::Start($start)
            try {
                if(!$child.WaitForExit(45000)){
                    $child.Kill()
                    $child.WaitForExit()
                    throw "$name window test timed out"
                }
                if($child.ExitCode -ne 44){throw "$name window or version check failed ($($child.ExitCode))"}
            } finally { $child.Dispose() }
            if($old -and (Get-FileHash -LiteralPath $release).Hash -ne $old){throw "Another process updated $name during publish"}
            $hash=(Get-FileHash -LiteralPath $candidate).Hash
            [IO.File]::Move($candidate,$release,[bool]$old)
            if ((Get-FileHash -LiteralPath $release).Hash -ne $hash){throw "Release verification failed for $name"}
            Write-Output "$name $($digest.Substring(0,8)) verified, $((Get-Item -LiteralPath $release).Length) bytes"
        } finally {
            if(Test-Path -LiteralPath $candidate -PathType Leaf){Remove-Item -LiteralPath $candidate -Force}
            if (@(Get-ChildItem -LiteralPath $stage.FullName -Force).Count -eq 0){$stage.Delete()}
        }
    }
} finally { Pop-Location }
