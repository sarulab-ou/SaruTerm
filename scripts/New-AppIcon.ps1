using namespace System.Drawing
using namespace System.Drawing.Drawing2D
using namespace System.IO

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$target = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\SaruTerm\SaruTerm.ico'

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$radius) {
    $path = [GraphicsPath]::new()
    $d = 2 * $radius
    $path.AddArc($x, $y, $d, $d, 180, 90)
    $path.AddArc(($x + $w - $d), $y, $d, $d, 270, 90)
    $path.AddArc(($x + $w - $d), ($y + $h - $d), $d, $d, 0, 90)
    $path.AddArc($x, ($y + $h - $d), $d, $d, 90, 90)
    $path.CloseFigure()
    return $path
}

function New-IconFrame([int]$size) {
    # Draw on a 16-unit grid with supersampling. Align the cursor to whole pixels.
    $scale = $size / 16
    $rim = [Math]::Max(1.0, [Math]::Round(0.39 * $scale)) / $scale
    $width = 16 - 2 * $rim
    $base = New-RoundedPath 0 0 16 16 3.5
    $face = New-RoundedPath $rim $rim $width $width (3.5 - $rim)
    $cursor = New-RoundedPath ([Math]::Round(8.4 * $scale) / $scale) `
        ([Math]::Round(10.45 * $scale) / $scale) ([Math]::Round(4.65 * $scale) / $scale) `
        ([Math]::Round(1.92 * $scale) / $scale) 0.3
    $edge = [LinearGradientBrush]::new([Point]::new(0,0), [Point]::new(0,16),
        [Color]::FromArgb(105,121,140), [Color]::FromArgb(54,64,77))
    $graphite = [LinearGradientBrush]::new([Point]::new(0,0), [Point]::new(0,16),
        [Color]::FromArgb(37,43,53), [Color]::FromArgb(12,15,20))
    $prompt = [LinearGradientBrush]::new([Point]::new(5,3), [Point]::new(6,13),
        [Color]::FromArgb(72,177,255), [Color]::FromArgb(95,244,199))
    $white = [SolidBrush]::new([Color]::FromArgb(219,255,248))
    $canvas = [Bitmap]::new(($size * 4), ($size * 4))
    $g = [Graphics]::FromImage($canvas)
    $image = [Bitmap]::new($size, $size)
    $preview = [Graphics]::FromImage($image)
    $stream = [MemoryStream]::new()
    try {
        $g.SmoothingMode = [SmoothingMode]::AntiAlias
        $g.PixelOffsetMode = [PixelOffsetMode]::Half
        $g.ScaleTransform(($scale * 4), ($scale * 4))
        $g.FillPath($edge, $base)
        $g.FillPath($graphite, $face)
        $g.FillPolygon($prompt, [PointF[]]@(
            [PointF]::new(4.25,3.25), [PointF]::new(9,8), [PointF]::new(4.25,12.75),
            [PointF]::new(2.75,11.25), [PointF]::new(6,8), [PointF]::new(2.75,4.75)
        ))
        $g.FillPath($white, $cursor)
        $preview.InterpolationMode = [InterpolationMode]::HighQualityBicubic
        $preview.PixelOffsetMode = [PixelOffsetMode]::Half
        $preview.DrawImage($canvas, 0, 0, $size, $size)
        $image.Save($stream, [Imaging.ImageFormat]::Png)
        return ,$stream.ToArray()
    } finally {
        foreach ($item in $stream, $preview, $image, $g, $canvas, $white, $prompt, $graphite, $edge, $cursor, $face, $base) {
            $item.Dispose()
        }
    }
}

# ICONDIR and one ICONDIRENTRY per PNG. A zero dimension denotes 256 pixels.
$sizes = 16, 20, 24, 32, 40, 48, 64, 128, 256
$icon = [MemoryStream]::new()
$writer = [BinaryWriter]::new($icon)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]$sizes.Count)
    $offset = 6 + 16 * $sizes.Count
    $frames = foreach ($size in $sizes) {
        $png = New-IconFrame $size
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
    [File]::WriteAllBytes($target, $icon.ToArray())
} finally {
    $writer.Dispose()
}
