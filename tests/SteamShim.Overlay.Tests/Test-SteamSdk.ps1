#requires -Version 7.2
# Run only in the isolated Steamworks sample. Each configuration gets its own process.
[CmdletBinding(DefaultParameterSetName='Files')]
param(
    [Parameter(Mandatory,ParameterSetName='Files')][string[]]$ApiPath,
    [Parameter(Mandatory,ParameterSetName='Directory')][string]$SdkDirectory,
    [string]$ArtifactsDirectory,
    [string[]]$Graphics = @('D3D11'),
    [ValidateRange(0,31)][int[]]$Adapter = @(0),
    [ValidateRange(1,180)][int]$TimeoutSeconds = 20,
    [string]$ReportDirectory,
    [switch]$AllowFailures
)
$ErrorActionPreference = 'Stop'
# Accept both an array and a single comma-separated value (for example when a
# caller forwards "D3D9,D3D10,..." as one string). Normalize to the exact
# backend names the native sample compares case-sensitively.
$supportedGraphics = @('D3D9','D3D10','D3D11','D3D12','OpenGL','Vulkan')
$normalizedGraphics = [Collections.Generic.List[string]]::new()
foreach ($token in @($Graphics | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $canonical = $supportedGraphics | Where-Object { $_ -ieq $token } | Select-Object -First 1
    if (!$canonical) { throw "Unsupported graphics backend '$token'. Choose one of: $($supportedGraphics -join ', ')." }
    $normalizedGraphics.Add($canonical)
}
$Graphics = if ($normalizedGraphics.Count) { $normalizedGraphics.ToArray() } else { @('D3D11') }
if (-not [Environment]::Is64BitProcess -or $env:SteamAppId -or $env:SteamGameId) {
    throw 'Use an independent 64-bit PowerShell process outside a game.'
}
$root=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$ArtifactsDirectory) {
    $ArtifactsDirectory=Join-Path $root 'artifacts\overlay'
    if (!(Test-Path -LiteralPath "$ArtifactsDirectory\work\overlay-checks\NativeSdkCheck.exe")) {
        $ArtifactsDirectory=Join-Path $root 'artifacts'
    }
}
if ($PSCmdlet.ParameterSetName -eq 'Directory') {
    $ApiPath=@(Get-ChildItem -LiteralPath $SdkDirectory -File -Recurse -Filter steam_api64.dll | Sort-Object FullName | ForEach-Object {$_.FullName})
    if (!$ApiPath.Count) {throw 'No SDK files found.'}
}
$exe=Join-Path $ArtifactsDirectory 'work\overlay-checks\NativeSdkCheck.exe'
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Build NativeSdkCheck with Build-Overlay.ps1 first.' }
$exe=(Get-Item -LiteralPath $exe).FullName
$sample=Join-Path $PSScriptRoot 'Sample'
if ((Get-Content -Raw -LiteralPath (Join-Path $sample 'steam_appid.txt')).Trim() -ne '480') {
    throw 'Expected an unmodified Steamworks sample directory.'
}
if (!$ReportDirectory) { $ReportDirectory=Join-Path $ArtifactsDirectory 'reports' }
$reports=New-Item -Path $ReportDirectory -ItemType Directory -Force
$rows=[Collections.Generic.List[object]]::new()
$reason=@{
    1='Bad sample arguments';2='SDK load failed';3='Unexpected initial state';4='SDK initialization failed';
    5='Window creation failed';6='Shutdown failed';10='Device creation failed';11='Graphics resources unavailable';
    12='Presentation failed';13='Overlay inactive or not ready';14='Window closed';15='Requested adapter unavailable';
    16='Graphics fence timed out';17='Backend unavailable';18='Vulkan call failed'
}
function Invoke-GraphicsSample([string]$Path,[string]$Backend,[int]$Index) {
    $psi=[Diagnostics.ProcessStartInfo]::new($exe)
    $psi.WorkingDirectory=$sample
    $psi.CreateNoWindow=$true
    $psi.UseShellExecute=$false
    $psi.RedirectStandardOutput=$true
    $psi.RedirectStandardError=$true
    foreach($arg in @($Path,$Backend,[string]$Index)) { $psi.ArgumentList.Add($arg) }
    $process=[Diagnostics.Process]::new()
    $process.StartInfo=$psi
    $started=$false
    try {
        $started=$process.Start()
        if (!$started) {throw 'Sample failed to start.'}
        $stdout=$process.StandardOutput.ReadToEndAsync()
        $stderr=$process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($TimeoutSeconds*1000)) {
            throw [TimeoutException]::new("Sample exceeded $TimeoutSeconds seconds.")
        }
        if (!$stdout.Wait(2000) -or !$stderr.Wait(2000)) {throw [TimeoutException]::new('Sample output did not close.')}
        $lines=($stdout.Result + [Environment]::NewLine + $stderr.Result) -split '\r?\n'
        $status=$lines | Where-Object {$_ -match '^SDK: '} | Select-Object -Last 1
        $gpu=$lines | Where-Object {$_ -match '^GPU: '} | Select-Object -Last 1
        $detail=$lines | Where-Object {$_ -match '^ERROR: '} | Select-Object -Last 1
        [pscustomobject]@{Code=$process.ExitCode;Status=$status;GPU=([string]$gpu -replace '^GPU: ','');Detail=$detail}
    } finally {
        if ($started -and !$process.HasExited) {
            # Only terminate this sample, never Steam or other processes.
            $process.Kill()
            $null=$process.WaitForExit(3000)
        }
        $process.Dispose()
    }
}

function Save-GraphicsReport([string]$State) {
    $document=[ordered]@{
        State=$State; Updated=[DateTimeOffset]::UtcNow
        System=[Runtime.InteropServices.RuntimeInformation]::OSDescription
        Architecture=[Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
        HostSHA256=(Get-FileHash -LiteralPath $exe).Hash
        OverlaySHA256=(Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $exe) 'SteamShim.Overlay.dll')).Hash
        Results=$rows
    }
    $tmp=Join-Path $reports.FullName "matrix-$PID.tmp"
    $document | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $tmp -Encoding utf8
    [IO.File]::Move($tmp,(Join-Path $reports.FullName 'graphics.json'),$true)
    $content=$rows | Select-Object FileVersion,Graphics,Adapter,GPU,Outcome,Milliseconds,Result,SHA256 |
        ConvertTo-Html -Title 'Steamworks graphics checks' -PreContent "<h1>Steamworks · $State</h1><p>$($document.System) · $($document.Architecture)</p>" -Head '<meta charset="utf-8"><style>body{font:15px system-ui;color:#162c3c;margin:2em}table{border-collapse:collapse;font-size:14px}th,td{padding:9px;text-align:left;border-bottom:1px solid #cde}th{position:sticky;top:0;background:#103b50;color:white}td:last-child{max-width:250px;overflow-wrap:anywhere;font:12px monospace}tr:nth-child(even){background:#f3f7fa}</style>'
    $content | Set-Content -LiteralPath $tmp -Encoding utf8
    [IO.File]::Move($tmp,(Join-Path $reports.FullName 'graphics.html'),$true)
}

Save-GraphicsReport 'Running'
foreach($path in $ApiPath) {
    $lock=$null
    $version=''
    $hash=''
    $invalid=$null
    try {
        try {
            $file=Get-Item -LiteralPath $path
            if ($file.PSIsContainer -or $file.Name -ne 'steam_api64.dll') {throw 'Expected steam_api64.dll.'}
            $lock=[IO.File]::OpenRead($file.FullName)
            $signature=Get-AuthenticodeSignature -LiteralPath $file.FullName
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '^CN=Valve (Corp\.|Corporation),' -or $file.VersionInfo.ProductName -ne 'Steam Client API') {
                throw 'Expected a Valve-signed original Steam Client API.'
            }
            $version=$file.VersionInfo.FileVersion
            $hash=(Get-FileHash -LiteralPath $file.FullName).Hash
        } catch { $invalid=$_.Exception.Message }
        foreach($backend in $Graphics) {
            foreach($index in $Adapter) {
                $row=[pscustomobject]@{File=$path;FileVersion=$version;SHA256=$hash;Graphics=$backend;Adapter=$index;GPU='';Outcome='Failed';ExitCode=$null;Milliseconds=$null;Result=''}
                try {
                    if ($invalid) {$row.Outcome='Rejected';throw $invalid}
                    $r=Invoke-GraphicsSample $file.FullName $backend $index
                    $row.GPU=$r.GPU
                    $row.ExitCode=$r.Code
                    if ($r.Code -ne 0) {
                        if ($r.Code -in 15,17) {$row.Outcome='Unavailable'}
                        if ($r.Code -in 13,16) {$row.Outcome='NotReady'}
                        throw "Exit $($r.Code) $($reason[$r.Code]) $($r.Detail) $($r.Status)"
                    }
                    if ($r.Status -notmatch "^SDK: $backend, init=0, status=1, ms=(\d+), frames=(\d+)$" -or [int]$Matches[2] -lt 3) {
                        throw 'Missing or invalid SDK status.'
                    }
                    $row.Milliseconds=[int]$Matches[1]
                    $row.Outcome='Passed'
                    $row.Result=$r.Status
                } catch [TimeoutException] {
                    $row.Outcome='TimedOut'
                    $row.Result=$_.Exception.Message
                } catch { $row.Result=$_.Exception.Message.Trim() }
                $rows.Add($row)
                $row
            }
        }
    } finally {
        if ($lock) { $lock.Dispose() }
        Save-GraphicsReport 'Running'
    }
}
# Exit 15 means the requested adapter index does not exist. Extra indices
# beyond the installed adapters are not failures once the same backend has
# passed on at least one adapter; a backend with no passing adapter still is.
$failures=0
foreach($group in ($rows | Group-Object File,Graphics)) {
    $entries=@($group.Group)
    $passed=@($entries | Where-Object Outcome -eq 'Passed').Count
    $unexpected=@($entries | Where-Object {
        $_.Outcome -ne 'Passed' -and -not ($_.Outcome -eq 'Unavailable' -and $_.ExitCode -eq 15)
    })
    if (!$passed -or $unexpected.Count) { $failures++ }
}
if (!$rows.Count -or $failures) {
    Save-GraphicsReport 'Incomplete'
    if (!$AllowFailures) {throw "Graphics checks incomplete. $failures of $(@($rows | Group-Object File,Graphics).Count) graphics checks did not pass. See graphics.json."}
} else {Save-GraphicsReport 'Passed'}
