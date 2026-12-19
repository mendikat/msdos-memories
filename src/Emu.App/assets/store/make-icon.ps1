<#
  Draws the icon of the Microsoft Store edition (dosmemories.ico and dosmemories-256.png): an old beige monitor with
  a DOS prompt, in 32x32 pixel art (16x16 for the smallest size). ASCII on purpose: Windows PowerShell reads a
  BOM-less script as ANSI. Usage: powershell -File make-icon.ps1
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

function New-Art([int] $side, $rects) {
    $bitmap = New-Object System.Drawing.Bitmap $side, $side, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    foreach ($r in $rects) {
        $brush = New-Object System.Drawing.SolidBrush ([System.Drawing.ColorTranslator]::FromHtml($r[0]))
        $g.FillRectangle($brush, $r[1], $r[2], $r[3], $r[4])
        $brush.Dispose()
    }
    $g.Dispose()
    $bitmap
}

$dark = '#4A4438'; $case = '#E4D9BC'; $light = '#F7F0DC'; $shade = '#B8AC8C'; $glass = '#0B1A12'; $glow = '#12301F'; $green = '#4DFF88'; $amber = '#FFB02E'
$large = New-Art 32 @(
    # Case, with its corners cut
    @($dark, 2, 1, 28, 24), @($dark, 1, 2, 30, 22),
    @($case, 2, 2, 28, 22), @($light, 2, 2, 28, 1), @($light, 2, 2, 1, 21), @($shade, 2, 23, 28, 1), @($shade, 29, 3, 1, 21),
    # Glass
    @($dark, 4, 4, 24, 16), @($glass, 5, 5, 22, 14), @($glow, 6, 6, 20, 12),
    # Prompt: > _
    @($green, 8, 8, 2, 2), @($green, 10, 10, 2, 2), @($green, 12, 11, 1, 2), @($green, 10, 12, 2, 2), @($green, 8, 14, 2, 2), @($green, 16, 14, 7, 2),
    # Power light, and vents
    @($amber, 25, 21, 2, 1), @($shade, 5, 21, 8, 1),
    # Stand
    @($dark, 10, 25, 12, 2), @($shade, 11, 25, 10, 1),
    @($dark, 5, 27, 22, 4), @($case, 6, 28, 20, 2), @($light, 6, 28, 20, 1)
)
$small = New-Art 16 @(
    @($dark, 0, 0, 16, 13), @($case, 1, 1, 14, 11), @($glass, 2, 2, 12, 8),
    @($green, 3, 3, 1, 1), @($green, 4, 4, 1, 1), @($green, 5, 5, 1, 1), @($green, 4, 6, 1, 1), @($green, 3, 7, 1, 1), @($green, 7, 7, 5, 1),
    @($amber, 12, 11, 1, 1), @($dark, 6, 13, 4, 1), @($dark, 3, 14, 10, 2), @($case, 4, 14, 8, 1)
)

function Resize([System.Drawing.Bitmap] $art, [int] $size) {
    $bitmap = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    # Whole multiple first, so the pixels stay square; only the last step is smoothed
    $factor = [int][Math]::Ceiling($size / $art.Width)
    $big = New-Object System.Drawing.Bitmap ($art.Width * $factor), ($art.Width * $factor), ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($big)
    $g.InterpolationMode = 'NearestNeighbor'; $g.PixelOffsetMode = 'Half'
    $g.DrawImage($art, 0, 0, $big.Width, $big.Height); $g.Dispose()
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.InterpolationMode = 'HighQualityBicubic'; $g.PixelOffsetMode = 'HighQuality'
    if ($big.Width -eq $size) { $g.InterpolationMode = 'NearestNeighbor'; $g.PixelOffsetMode = 'Half' }
    $g.DrawImage($big, (New-Object System.Drawing.Rectangle 0, 0, $size, $size)); $g.Dispose(); $big.Dispose()
    $bitmap
}

$images = foreach ($size in 16, 24, 32, 48, 64, 128, 256) {
    $bitmap = Resize $(if ($size -eq 16) { $small } else { $large }) $size
    $stream = New-Object System.IO.MemoryStream
    # PNG only at 256: System.Drawing cannot read smaller PNG images out of an .ico
    if ($size -eq 256) { $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png) }
    else {
        $b = New-Object System.IO.BinaryWriter $stream
        $b.Write([int]40); $b.Write([int]$size); $b.Write([int](2 * $size)); $b.Write([int16]1); $b.Write([int16]32)
        foreach ($n in 1..6) { $b.Write([int]0) }
        for ($y = $size - 1; $y -ge 0; $y--) { for ($x = 0; $x -lt $size; $x++) { $b.Write([int]$bitmap.GetPixel($x, $y).ToArgb()) } }
        $b.Write((New-Object byte[] ([int][Math]::Ceiling($size / 32) * 4 * $size)))  # empty mask: the alpha channel is enough
    }
    if ($size -eq 256) { $bitmap.Save((Join-Path $PSScriptRoot 'dosmemories-256.png'), [System.Drawing.Imaging.ImageFormat]::Png) }
    , @($size, $stream.ToArray())
}
$file = [System.IO.File]::Create((Join-Path $PSScriptRoot 'dosmemories.ico'))
$w = New-Object System.IO.BinaryWriter $file
$w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]$images.Count)
$offset = 6 + 16 * $images.Count
foreach ($i in $images) {
    $side = [byte]($i[0] % 256)
    $w.Write($side); $w.Write($side); $w.Write([uint16]0); $w.Write([uint16]1); $w.Write([uint16]32)
    $w.Write([uint32]$i[1].Length); $w.Write([uint32]$offset); $offset += $i[1].Length
}
foreach ($i in $images) { $w.Write([byte[]]$i[1]) }
$w.Dispose()
