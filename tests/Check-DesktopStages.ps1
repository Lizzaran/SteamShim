#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'build/DesktopStage.ps1')

$root = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "SteamShim-Stages-$([Guid]::NewGuid().ToString('N'))")
$other = New-Item -ItemType Directory -Path (Join-Path $root.FullName ".desktop-$([Guid]::NewGuid().ToString('N'))")
$foreign = $other.FullName + '.owner'
$keep = Join-Path $other.FullName 'keep.txt'
$junctionParent = $null
$junction = $null
$junctionTarget = $null
try {
    [IO.File]::WriteAllText($keep, 'keep')
    [IO.File]::WriteAllText($foreign, 'invalid marker')
    $active = New-DesktopStage $root
    try {
        $extra = New-Item -ItemType Directory -Path (Join-Path $active.Folder.FullName 'unexpected')
        $file = Join-Path $extra.FullName 'output.tmp'
        [IO.File]::WriteAllText($file, 'temporary')
        [IO.File]::SetAttributes($file, [IO.FileAttributes]::Hidden)
        Clear-AbandonedDesktopStages $root
        if (!(Test-Path -LiteralPath $file)) { throw 'Active build removed.' }
    } finally {
        Close-DesktopStage $root $active.Lease
    }
    if ((Test-Path -LiteralPath $active.Folder.FullName) -or (Test-Path -LiteralPath ($active.Folder.FullName + '.owner'))) {
        throw 'Nested build output was left behind.'
    }

    # A drive root or volume mount point above Destination may itself have a
    # reparse attribute. Only the staging folder up to Destination is checked.
    # A linked ancestor above Destination must not make cleanup leak staging.
    $junctionParent = New-Item -ItemType Directory -Path (Join-Path $root.FullName 'linked-ancestor')
    $junctionTarget = New-Item -ItemType Directory -Path (Join-Path $root.FullName 'junction-target')
    $junction = Join-Path $junctionParent.FullName 'drive'
    New-Item -ItemType Junction -Path $junction -Target $junctionTarget.FullName | Out-Null
    $linkedDestination = New-Item -ItemType Directory -Path (Join-Path $junction 'destination')
    $linkedStage = New-DesktopStage $linkedDestination
    try {
        [IO.File]::WriteAllText((Join-Path $linkedStage.Folder.FullName 'output.tmp'), 'temporary')
    } finally {
        Close-DesktopStage $linkedDestination $linkedStage.Lease
    }
    if ((Test-Path -LiteralPath $linkedStage.Folder.FullName) -or (Test-Path -LiteralPath ($linkedStage.Folder.FullName + '.owner'))) {
        throw 'Staging below a linked ancestor was left behind.'
    }
    Write-Output 'Desktop staging cleanup across a linked ancestor passed.'

    $orphan = New-DesktopStage $root
    $orphan.Lease.Dispose() # Simulate the publisher exiting before its finally block.
    Clear-AbandonedDesktopStages $root
    if ((Test-Path -LiteralPath $orphan.Folder.FullName) -or (Test-Path -LiteralPath ($orphan.Folder.FullName + '.owner'))) {
        throw 'Abandoned build was not recovered.'
    }
    if (!(Test-Path -LiteralPath $foreign) -or [IO.File]::ReadAllText($keep) -ne 'keep') {
        throw 'Foreign output was modified.'
    }
    [IO.File]::Delete($foreign)
    Clear-AbandonedDesktopStages $root
    if (!(Test-Path -LiteralPath $keep)) { throw 'Unmarked folder removed.' }
    Write-Output 'Desktop staging checks passed.'
} finally {
    if ($junction -and (Test-Path -LiteralPath $junction)) { [IO.Directory]::Delete($junction) }
    if ($junctionTarget -and $junctionTarget.Exists) { $junctionTarget.Delete($true) }
    if ($junctionParent -and $junctionParent.Exists) { $junctionParent.Delete($true) }
    [IO.File]::Delete($foreign)
    [IO.File]::Delete($keep)
    if ($other.Exists) { $other.Delete() }
    if (!$root.EnumerateFileSystemInfos().GetEnumerator().MoveNext()) { $root.Delete() }
}
