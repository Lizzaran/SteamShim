#requires -Version 7.0
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/DesktopUI/DesktopStage.ps1')

$root = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) "SteamShim-Stages-$([Guid]::NewGuid().ToString('N'))")
$other = New-Item -ItemType Directory -Path (Join-Path $root.FullName ".desktop-$([Guid]::NewGuid().ToString('N'))")
$foreign = $other.FullName + '.owner'
$keep = Join-Path $other.FullName 'keep.txt'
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
    [IO.File]::Delete($foreign)
    [IO.File]::Delete($keep)
    if ($other.Exists) { $other.Delete() }
    if (!$root.EnumerateFileSystemInfos().GetEnumerator().MoveNext()) { $root.Delete() }
}
