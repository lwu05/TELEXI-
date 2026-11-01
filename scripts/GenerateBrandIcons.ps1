Add-Type -AssemblyName System.Drawing

$root = (Resolve-Path (Join-Path $PSScriptRoot '..\wwwroot')).Path
$size = 512
$bitmap = [Drawing.Bitmap]::new($size, $size)
$graphics = [Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
$graphics.Clear([Drawing.Color]::White)
$graphics.ScaleTransform(4, 4)

$green = [Drawing.SolidBrush]::new([Drawing.ColorTranslator]::FromHtml('#0b8a63'))
$mint = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#37b995'), 10)
$dark = [Drawing.Pen]::new([Drawing.ColorTranslator]::FromHtml('#0b8a63'), 8)
$mint.StartCap = $mint.EndCap = [Drawing.Drawing2D.LineCap]::Round
$dark.StartCap = $dark.EndCap = [Drawing.Drawing2D.LineCap]::Round

$graphics.DrawBezier($mint, 9, 106, 32, 98, 50, 87, 64, 70)
$graphics.DrawBezier($dark, 23, 113, 50, 108, 70, 99, 85, 85)

$pin = [Drawing.Drawing2D.GraphicsPath]::new()
$pin.AddBezier(78, 8, 54, 8, 36, 26, 36, 50)
$pin.AddBezier(36, 50, 36, 76, 63, 102, 73, 113)
$pin.AddBezier(73, 113, 76, 117, 81, 117, 84, 113)
$pin.AddBezier(84, 113, 95, 101, 120, 75, 120, 50)
$pin.AddBezier(120, 50, 120, 26, 102, 8, 78, 8)
$pin.CloseFigure()
$graphics.FillPath($green, $pin)
$graphics.FillEllipse([Drawing.Brushes]::White, 62, 33, 32, 32)

$graphics.Dispose()
$pin.Dispose()
$green.Dispose()
$mint.Dispose()
$dark.Dispose()

$sizes = @(16, 32, 180, 192, 512)
$pngs = @{}
foreach ($side in $sizes) {
    $scaled = [Drawing.Bitmap]::new($side, $side)
    $g = [Drawing.Graphics]::FromImage($scaled)
    $g.InterpolationMode = [Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
    $g.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::HighQuality
    $g.DrawImage($bitmap, 0, 0, $side, $side)
    $g.Dispose()
    $name = switch ($side) {
        16 { 'favicon-16x16.png' }
        32 { 'favicon-32x32.png' }
        180 { 'apple-touch-icon.png' }
        default { "icon-$side.png" }
    }
    $path = Join-Path $root $name
    $scaled.Save($path, [Drawing.Imaging.ImageFormat]::Png)
    $pngs[$side] = [IO.File]::ReadAllBytes($path)
    $scaled.Dispose()
}
$bitmap.Dispose()

$icoPath = Join-Path $root 'favicon.ico'
$stream = [IO.File]::Create($icoPath)
$writer = [IO.BinaryWriter]::new($stream)
try {
    $writer.Write([uint16]0)
    $writer.Write([uint16]1)
    $writer.Write([uint16]2)
    $offset = 6 + 16 * 2
    foreach ($side in @(16, 32)) {
        $writer.Write([byte]$side)
        $writer.Write([byte]$side)
        $writer.Write([byte]0)
        $writer.Write([byte]0)
        $writer.Write([uint16]1)
        $writer.Write([uint16]32)
        $writer.Write([uint32]$pngs[$side].Length)
        $writer.Write([uint32]$offset)
        $offset += $pngs[$side].Length
    }
    foreach ($side in @(16, 32)) { $writer.Write($pngs[$side]) }
}
finally { $writer.Dispose() }
