#requires -Version 7.0

# Shared runner for the x86 suites. Both scripts execute the test host in a
# real 32-bit process and verify the host architecture marker.
function Invoke-X86TestProject {
    param(
        [Parameter(Mandatory)][string] $Name,
        [Parameter(Mandatory)][string] $Project,
        [Parameter(Mandatory)][string] $Configuration,
        [string[]] $RestoreArguments = @('--force-evaluate'),
        [switch] $SkipRestore,
        [switch] $SkipDependencies
    )

    if (!$SkipRestore) {
        dotnet restore $Project @RestoreArguments
        if ($LASTEXITCODE -ne 0) { throw "Restore failed for $Name." }
    }
    $options = @('--configuration', $Configuration, '--runtime', 'win-x86', '--self-contained', '--no-restore', '--nologo')
    if ($SkipDependencies) { $options += '--no-dependencies' }
    dotnet build $Project @options
    if ($LASTEXITCODE -ne 0) { throw "x86 build failed for $Name." }
    $assembly = dotnet msbuild $Project -nologo -p:Configuration=$Configuration -p:RuntimeIdentifier=win-x86 -getProperty:TargetPath
    if ($LASTEXITCODE -ne 0 -or $assembly -isnot [string] -or ![IO.Path]::IsPathFullyQualified($assembly)) {
        throw "Could not resolve the x86 build of $Name."
    }
    $application = [IO.Path]::ChangeExtension($assembly, '.exe')
    $results = & $application
    $results
    if ($LASTEXITCODE -ne 0 -or $results -cnotcontains 'Test process architecture X86' -or !($results -cmatch '^PASS:')) {
        throw "$Name did not complete successfully in a 32-bit x86 process."
    }
}
