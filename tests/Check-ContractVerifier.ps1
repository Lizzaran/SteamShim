#requires -Version 7.0
param([string] $Verifier, [string] $DotNetExecutable = 'dotnet')

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$work = Join-Path ([IO.Path]::GetTempPath()) "ContractVerifier $([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $work
$sample = Join-Path $work 'Sample.dll'
$core = Join-Path $work 'api-core.json'
$native = Join-Path $work 'api-native.json'
$previous = $env:STEAMSHIM_CAPTURE_CONTRACTS

function Invoke-VerifierCheck([string[]] $Arguments, [int] $Code, [string] $Pattern) {
    $PSNativeCommandUseErrorActionPreference = $false
    $log = & $DotNetExecutable $Verifier @Arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne $Code -or $log -notmatch $Pattern) {
        throw "Expected exit $Code and '$Pattern'. Got $LASTEXITCODE with output $log"
    }
}

try {
    if (!$Verifier) {
        $project = Join-Path $root 'tools/ContractVerifier/ContractVerifier.csproj'
        $output = Join-Path $work 'out'
        & $DotNetExecutable build $project -c Release --nologo -o $output "-p:ArtifactsRoot=$work/build"
        if ($LASTEXITCODE) { throw 'ContractVerifier build failed.' }
        $Verifier = Join-Path $output 'ContractVerifier.dll'
    }

    Add-Type -TypeDefinition 'public class Card { public int Read() => 5; }' -OutputAssembly $sample
    $inputs = @($sample, $sample, $work)
    $verify = @('--verify') + $inputs
    $capture = @('--capture') + $inputs
    $env:STEAMSHIM_CAPTURE_CONTRACTS = '0'
    Invoke-VerifierCheck @('--help') 0 '--verify'
    Invoke-VerifierCheck (@('--unknown') + $inputs) 2 'ContractVerifier'
    Invoke-VerifierCheck $capture 0 'Updated 2 of 2'
    $json = [IO.File]::ReadAllText($core)
    if ($json.Contains([char]13) -or !$json.EndsWith([char]10)) { throw 'Expected LF snapshots.' }

    # Older captures use Windows line endings, including in otherwise unchanged files.
    [IO.File]::WriteAllText($core, $json.Replace([string][char]10, [Environment]::NewLine))
    $stamp = [DateTime]::UtcNow.AddDays(-1)
    [IO.File]::SetLastWriteTimeUtc($core, $stamp)
    $stamp = [IO.File]::GetLastWriteTimeUtc($core)
    Invoke-VerifierCheck $capture 0 'Updated 0 of 2'
    if ([IO.File]::GetLastWriteTimeUtc($core) -ne $stamp) { throw 'Unchanged snapshot rewritten.' }

    # Stop at the second snapshot. The fixture is a plain managed class with no native layouts.
    [IO.File]::WriteAllText($native, '{}')
    $env:STEAMSHIM_CAPTURE_CONTRACTS = '1'
    Invoke-VerifierCheck $verify 1 '(?s)PASS: core.*api-native.json.*Added \$.Card'
    $fields = (ConvertFrom-Json $json -AsHashtable).Card
    $reordered = [ordered]@{}
    foreach ($key in ($fields.Keys | Sort-Object -Descending)) { $reordered[$key] = $fields[$key] }
    [IO.File]::WriteAllText($core, (ConvertTo-Json @{ Card = $reordered } -Depth 10 -Compress))
    Invoke-VerifierCheck $verify 1 '(?s)PASS: core.*api-native.json'

    $edited = $json.Replace(' Read(', ' OldRead(')
    [IO.File]::WriteAllText($core, $edited)
    Invoke-VerifierCheck $verify 1 'Card.Methods\[0\].*OldRead.* Read\('
    if ([IO.File]::ReadAllText($core) -ne $edited) { throw 'Verification changed the snapshot.' }

    foreach ($broken in '{', '{"Card": {}, "Card": {}}') {
        [IO.File]::WriteAllText($core, $broken)
        Invoke-VerifierCheck $verify 1 'Invalid API snapshot .*api-core.json'
    }

    Invoke-VerifierCheck @('--capture', $sample, (Join-Path $work 'missing.dll'), $work) 1 'missing.dll'
    if ([IO.File]::ReadAllText($core) -ne $broken) { throw 'Incomplete capture modified the first file.' }
    Invoke-VerifierCheck $inputs 0 'Updated 2 of 2'
    if ([IO.File]::ReadAllText($core) -ne $json) { throw 'Legacy capture changed the snapshot format.' }
    $nullDefault = Join-Path $work 'Null.dll'
    Add-Type -TypeDefinition 'public class Demo { public string Read(string label = null) => label; }' -OutputAssembly $nullDefault
    Invoke-VerifierCheck @('--capture', $nullDefault, $sample, $work) 0 'Updated 1 of 2'
    foreach ($literal in '""', '"null"') {
        $other = Join-Path $work "$([guid]::NewGuid()).dll"
        Add-Type -TypeDefinition "public class Demo { public string Read(string label = $literal) => label; }" -OutputAssembly $other
        Invoke-VerifierCheck @('--verify', $other, $sample, $work) 1 'Demo.Methods\[0\]'
    }
    if (Get-ChildItem -LiteralPath $work -Filter '.edit-*' -Force) { throw 'Temporary files were left behind.' }
    # The negative checks above intentionally leave a non-zero native exit code.
    # Clear it so the successful script isn't reported as a failed CI step.
    $global:LASTEXITCODE = 0
    Write-Output 'ContractVerifier checks passed.'
} finally {
    $env:STEAMSHIM_CAPTURE_CONTRACTS = $previous
    $resolved = (Resolve-Path -LiteralPath $work).ProviderPath
    if ($resolved -eq $work -and (Split-Path -Leaf $resolved) -match '^ContractVerifier [a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
