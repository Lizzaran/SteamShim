#requires -Version 7.0
# Optional regeneration of the checked-in Windows icons. Requires Inkscape 1.4.
param([string] $Inkscape = 'inkscape')

$ErrorActionPreference = 'Stop'
$names = 'Launcher', 'Configurator', 'Loader', 'Updater'
$sizes = 16, 20, 24, 28, 32, 36, 40, 44, 48, 60, 64, 72, 80, 96, 128, 256
$work = [IO.Directory]::CreateTempSubdirectory('SteamShim-Icons-')
Push-Location -LiteralPath $work.FullName
try {
    $jobs = foreach ($name in $names) {
        $art = Get-Content -LiteralPath (Join-Path $PSScriptRoot "$name.svg") -Raw
        # Enlarge only the symbol at taskbar sizes and omit its fine highlight.
        $small = $art.Replace('id="symbol"', 'id="symbol" transform="translate(128 79) scale(1.12) translate(-128 -79)"')
        $small = $small -replace '<use xlink:href="#symbol" y="2" [^>]+/>', ''
        Set-Content -LiteralPath "$name-small.svg" -Value $small
        Set-Content -LiteralPath "$name.svg" -Value $art
        "file-open:$name-small.svg"
        foreach ($size in $sizes) {
            if ($size -eq 32) {
                'file-close'
                "file-open:$name.svg"
            }
            "export-area-page;export-width:$size;export-height:$size;export-filename:$name-$size.png;export-do"
        }
        'file-close'
    }
    $jobs | & $Inkscape --shell | Out-Null
    if ($LASTEXITCODE) { throw 'Inkscape failed to render the icon set.' }

    foreach ($name in $names) {
        # The ICO directory points at one independent RGBA PNG per size.
        $ico = [IO.MemoryStream]::new()
        $writer = [IO.BinaryWriter]::new($ico)
        try {
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]$sizes.Count)
            $offset = 6 + 16 * $sizes.Count
            $frames = foreach ($size in $sizes) {
                $png = [IO.File]::ReadAllBytes((Resolve-Path "$name-$size.png").Path)
                if ($png[18] * 256 + $png[19] -ne $size -or $png[22] * 256 + $png[23] -ne $size -or $png[25] -ne 6) {
                    throw "Expected an RGBA PNG of size $size for $name."
                }
                $writer.Write([byte]($size % 256))
                $writer.Write([byte]($size % 256))
                $writer.Write([uint16]0)
                $writer.Write([uint16]1)
                $writer.Write([uint16]32)
                $writer.Write([uint32]$png.Length)
                $writer.Write([uint32]$offset)
                $offset += $png.Length
                ,$png
            }
            foreach ($frame in $frames) { $writer.Write($frame) }
            [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "$name.ico"), $ico.ToArray())
            [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot "$name.png"), $frames[-1])
        } finally {
            $writer.Dispose()
            $ico.Dispose()
        }
    }
} finally {
    Pop-Location
    foreach ($file in $work.EnumerateFiles()) { $file.Delete() }
    $work.Delete()
}
