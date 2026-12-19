#requires -Version 7.0

# Keep the marker format stable so interrupted publishes can be cleaned after an upgrade.
function Get-DesktopStageSignature([string] $Id) {
    return "SteamShim.DesktopUI/$Id"
}

# Only a matching lease identifies an output folder created by this publisher.
# Holding the file open prevents another publisher from cleaning an active build.
function New-DesktopStage([IO.DirectoryInfo] $Destination) {
    $id = [Guid]::NewGuid().ToString('N')
    $path = Join-Path $Destination.FullName ".desktop-$id"
    $lease = [IO.File]::Open("$path.owner", 'CreateNew', 'ReadWrite', 'None')
    try {
        $lease.Write([Text.Encoding]::ASCII.GetBytes((Get-DesktopStageSignature $id)))
        $lease.Flush($true)
        $folder = New-Item -ItemType Directory -Path $path -ErrorAction Stop
        return [pscustomobject]@{ Folder = $folder; Lease = $lease }
    } catch {
        $lease.Dispose()
        [IO.File]::Delete("$path.owner")
        throw
    }
}

function Close-DesktopStage([IO.DirectoryInfo] $Destination, [IO.FileStream] $Lease) {
    $clean = $false
    try {
        $marker = [IO.FileInfo]::new($Lease.Name)
        if ($marker.DirectoryName -ne $Destination.FullName -or $marker.Name -cnotmatch '^\.desktop-([0-9a-f]{32})\.owner$') {
            throw 'Unexpected desktop staging location.'
        }
        $id = $Matches[1]
        $expected = Get-DesktopStageSignature $id
        $signature = [Text.Encoding]::ASCII.GetBytes($expected)
        if ($Lease.Length -ne $signature.Length) { return }
        $Lease.Position = 0
        $data = [byte[]]::new($signature.Length)
        if ($Lease.Read($data, 0, $data.Length) -ne $data.Length) { return }
        if ([Text.Encoding]::ASCII.GetString($data) -cne $expected) { return }

        $target = [IO.Path]::GetFullPath((Join-Path $Destination.FullName ".desktop-$id"))
        if (Test-Path -LiteralPath $target) {
            $folder = Get-Item -LiteralPath $target -Force
            if ($folder -isnot [IO.DirectoryInfo] -or $folder.Parent.FullName -ne $Destination.FullName -or
                (Resolve-Path -LiteralPath $target).ProviderPath -ne $target) { throw 'Unexpected desktop staging directory.' }
            # Check the staging folder up to (and including) Destination. Ancestors
            # above Destination are outside this publisher's control: a drive root
            # or volume mount point can legitimately carry a reparse attribute.
            for ($item = $folder; $null -ne $item; $item = $item.Parent) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Linked staging paths are not removed.' }
                if ([string]::Equals($item.FullName, $Destination.FullName, [StringComparison]::OrdinalIgnoreCase)) { break }
            }
            if (Get-ChildItem -LiteralPath $target -Force -Recurse -Attributes ReparsePoint -ErrorAction Stop | Select-Object -First 1) {
                throw 'Staging contains a link. The folder was left in place.'
            }
            # The exact lease, resolved parent, leaf name and complete tree have been checked.
            $folder.Delete($true)
        }
        $clean = $true
    } catch {
        Write-Warning "Desktop staging cleanup postponed. $($_.Exception.Message)"
    } finally {
        $Lease.Dispose()
        if ($clean) {
            try { [IO.File]::Delete($marker.FullName) }
            catch { Write-Warning "Desktop marker cleanup postponed. $($_.Exception.Message)" }
        }
    }
}

function Clear-AbandonedDesktopStages([IO.DirectoryInfo] $Destination) {
    foreach ($marker in $Destination.EnumerateFiles('.desktop-*.owner')) {
        if ($marker.Name -cnotmatch '^\.desktop-[0-9a-f]{32}\.owner$' -or
            ($marker.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        try {
            $lease = [IO.File]::Open($marker.FullName, 'Open', 'ReadWrite', 'None')
        } catch [IO.IOException], [UnauthorizedAccessException] {
            # Another publisher may be using the directory.
            continue
        }
        Close-DesktopStage $Destination $lease
    }
}
