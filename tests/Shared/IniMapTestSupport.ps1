#requires -Version 7.0

# Named shared-memory INI transport used by the live and Loader harnesses.
# The first 8 bytes hold the little-endian UTF-8 payload length.

function New-TestIniMap([string] $Text) {
    $payload = [Text.Encoding]::UTF8.GetBytes($Text)
    $capacity = 8 + $payload.Length
    # Keep the object namespace neutral so hidden-map scenarios remain hidden.
    $name = 'Local\' + [Guid]::NewGuid().ToString('N')
    $file = [IO.MemoryMappedFiles.MemoryMappedFile]::CreateNew($name, $capacity)
    $view = $file.CreateViewAccessor(0, $capacity, [IO.MemoryMappedFiles.MemoryMappedFileAccess]::ReadWrite)
    $header = [byte[]]::new(8)
    [BitConverter]::GetBytes([int]$payload.Length).CopyTo($header, 0)
    $view.WriteArray(0, $header, 0, 8)
    $view.WriteArray(8, $payload, 0, $payload.Length)
    $view.Flush()
    return [pscustomobject]@{ Name = $name; File = $file; View = $view }
}

function Close-TestIniMap($Map) {
    if ($null -eq $Map) { return }
    try { $Map.View.Dispose() } catch { }
    try { $Map.File.Dispose() } catch { }
}
