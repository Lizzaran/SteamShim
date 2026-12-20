#requires -Version 7.0

# Single definition of the artifacts tree. Publishing and verification scripts
# resolve their paths here instead of hard-coding folder names. Keep the
# top-level layout in step with the Outputs table in build/README.md:
#
#   artifacts/
#     bin/, obj/     MSBuild and dotnet output ( ArtifactsRoot defaults to artifacts/ )
#     dist/          Ready-to-use development distributions, one folder per product
#     verify/        Canonical verified runtime images
#     reports/       Generation, native, overlay and test reports
#     cache/         Reusable inputs and fingerprints ( SDK headers, generator cache )
#     work/          Transient publish intermediates and scratch directories
#     matrix/        game-matrix.ps1 logs, data, results and saved INIs
function Get-ArtifactsLayout {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepositoryRoot,
        # Replaces the entire artifacts tree. Used by verification and tests.
        [string] $Root = '',
        # Redirects only the MSBuild/dotnet bin and obj roots. Used by -Clean.
        [string] $BuildRoot = ''
    )

    $repository = [IO.Path]::GetFullPath($RepositoryRoot)
    $artifacts = if ($Root) { [IO.Path]::GetFullPath($Root) } else { Join-Path $repository 'artifacts' }
    $build = if ($BuildRoot) { [IO.Path]::GetFullPath($BuildRoot) } else { $artifacts }
    $dist = Join-Path $artifacts 'dist'
    $demo = Join-Path $dist 'demo'
    $reports = Join-Path $artifacts 'reports'
    $cache = Join-Path $artifacts 'cache'
    $work = Join-Path $artifacts 'work'
    $matrix = Join-Path $artifacts 'matrix'

    [pscustomobject][ordered]@{
        RepositoryRoot = $repository
        Root = $artifacts
        BuildRoot = $build
        Bin = Join-Path $build 'bin'
        Obj = Join-Path $build 'obj'
        Dist = $dist
        Runtime = Join-Path $dist 'runtime'
        Loader = Join-Path $dist 'loader'
        Launcher = Join-Path $dist 'launcher'
        Demo = $demo
        DemoX64 = Join-Path $demo 'x64'
        DemoX86 = Join-Path $demo 'x86'
        Verified = Join-Path $artifacts 'verify'
        VerifiedX64 = Join-Path $artifacts 'verify\win-x64'
        Reports = $reports
        GenerationReports = Join-Path $reports 'generation'
        OverlayReports = Join-Path $reports 'overlay'
        OverlaySymbolReports = Join-Path $reports 'overlay-symbols'
        TestResults = Join-Path $reports 'test-results'
        Cache = $cache
        SdkHeaders = Join-Path $cache 'sdk-headers'
        GenerationCache = Join-Path $cache 'generation-cache.json'
        VulkanHeaders = Join-Path $cache 'vulkan-headers'
        Work = $work
        DistFinal = Join-Path $work 'dist-final'
        OverlayChecks = Join-Path $work 'overlay-checks'
        OverlayPublish = Join-Path $work 'overlay-publish'
        OverlaySymbols = Join-Path $work 'overlay-symbols'
        Matrix = $matrix
        MatrixLog = Join-Path $matrix 'game-matrix.log'
        MatrixSummary = Join-Path $matrix 'summary.json'
        MatrixData = Join-Path $matrix 'data'
        MatrixResults = Join-Path $matrix 'results'
        MatrixLogs = Join-Path $matrix 'logs'
        MatrixSavedIni = Join-Path $matrix 'saved-ini'
    }
}
