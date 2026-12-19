<#
  Makes the Store package icons from the application icon into OutDir; run by DosMemories.Msix.proj.
  The names carry the qualifiers makepri reads (scale, target size, unplated: without a coloured plate behind).
  This script is ASCII on purpose: Windows PowerShell reads a BOM-less script as ANSI.
#>
param(
    [Parameter(Mandatory)] [string] $Icon,
    [Parameter(Mandatory)] [string] $OutDir
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null

$path = (Resolve-Path $Icon).Path
$large = (New-Object System.Drawing.Icon $path, 256, 256).ToBitmap()

# Transparent square image with the icon centred, taking $fill of the side.
function New-Image([string] $name, [int] $side, [double] $fill) {
    $bitmap = New-Object System.Drawing.Bitmap $side, $side, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
    $graphics.InterpolationMode = [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $graphics.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $size = [int][Math]::Round($side * $fill)
    $at = [int](($side - $size) / 2)
    # The .ico has its own drawing for the small sizes.
    $source = $large
    if ($size -in 16, 24, 32, 48) { $source = (New-Object System.Drawing.Icon $path, $size, $size).ToBitmap() }
    $graphics.DrawImage($source, (New-Object System.Drawing.Rectangle $at, $at, $size, $size))
    $graphics.Dispose()
    $bitmap.Save((Join-Path $OutDir "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
    $bitmap.Dispose()
}

foreach ($scale in 100, 125, 150, 200, 400) {
    New-Image "StoreLogo.scale-$scale" ([int](50 * $scale / 100)) 1
    New-Image "Square44x44Logo.scale-$scale" ([int](44 * $scale / 100)) 1
    New-Image "Square150x150Logo.scale-$scale" ([int][Math]::Ceiling(150 * $scale / 100)) 0.6
}
foreach ($size in 16, 24, 32, 48, 256) {
    New-Image "Square44x44Logo.targetsize-$size" $size 1
    New-Image "Square44x44Logo.targetsize-${size}_altform-unplated" $size 1
    New-Image "Square44x44Logo.targetsize-${size}_altform-lightunplated" $size 1
}
$large.Dispose()
