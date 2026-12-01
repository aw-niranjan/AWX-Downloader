# Draws the AWX Downloader icon (a white rocket on a teal tile) and writes:
#   src\AWXDownloader.App\app.ico      for the app, its window and the tray
#   extension\icons\icon{16,32,48,128}.png   for the browser extension
# Re-run after changing the drawing below.

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent

function New-IconBitmap([int]$size) {
    $bitmap = New-Object System.Drawing.Bitmap($size, $size, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bitmap)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.ScaleTransform($size / 256.0, $size / 256.0)   # everything below is drawn on a 256 x 256 canvas

    # Rounded teal tile
    $tile = New-Object System.Drawing.Drawing2D.GraphicsPath
    $r = 56
    $tile.AddArc(8, 8, $r, $r, 180, 90); $tile.AddArc(248 - $r, 8, $r, $r, 270, 90)
    $tile.AddArc(248 - $r, 248 - $r, $r, $r, 0, 90); $tile.AddArc(8, 248 - $r, $r, $r, 90, 90)
    $tile.CloseFigure()
    $teal = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 15, 118, 110))
    $g.FillPath($teal, $tile)

    # The rocket is drawn pointing up, then tilted to climb to the upper right.
    $g.TranslateTransform(128, 128); $g.RotateTransform(45); $g.ScaleTransform(0.98, 0.98); $g.TranslateTransform(-128, -122)

    $flame = New-Object System.Drawing.Drawing2D.GraphicsPath
    $flame.AddBezier(108, 156, 104, 186, 120, 204, 128, 226)
    $flame.AddBezier(128, 226, 136, 204, 152, 186, 148, 156)
    $flame.CloseFigure()
    $g.FillPath((New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(255, 251, 191, 36))), $flame)

    $white = [System.Drawing.Brushes]::White
    $fins = New-Object System.Drawing.Drawing2D.GraphicsPath
    $fins.AddPolygon([System.Drawing.PointF[]]@((New-Object System.Drawing.PointF(96, 112)), (New-Object System.Drawing.PointF(58, 172)), (New-Object System.Drawing.PointF(98, 158))))
    $fins.AddPolygon([System.Drawing.PointF[]]@((New-Object System.Drawing.PointF(160, 112)), (New-Object System.Drawing.PointF(198, 172)), (New-Object System.Drawing.PointF(158, 158))))
    $g.FillPath($white, $fins)

    $body = New-Object System.Drawing.Drawing2D.GraphicsPath
    $body.AddBezier(128, 24, 160, 54, 170, 104, 162, 160)
    $body.AddLine(162, 160, 94, 160)
    $body.AddBezier(94, 160, 86, 104, 96, 54, 128, 24)
    $body.CloseFigure()
    $g.FillPath($white, $body)

    $g.FillEllipse($teal, 110, 76, 36, 36)   # porthole

    $g.Dispose()
    return $bitmap
}

function Get-PngBytes($bitmap) {
    $stream = New-Object System.IO.MemoryStream
    $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
    return ,$stream.ToArray()
}

# --- .ico: a small directory followed by one PNG per size ---
$sizes = 16, 24, 32, 48, 64, 256
$images = foreach ($size in $sizes) { ,(Get-PngBytes (New-IconBitmap $size)) }
$ico = New-Object System.IO.MemoryStream
$writer = New-Object System.IO.BinaryWriter($ico)
$writer.Write([uint16]0); $writer.Write([uint16]1); $writer.Write([uint16]$sizes.Count)
$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $dimension = if ($sizes[$i] -ge 256) { 0 } else { $sizes[$i] }
    $writer.Write([byte]$dimension); $writer.Write([byte]$dimension); $writer.Write([byte]0); $writer.Write([byte]0)
    $writer.Write([uint16]1); $writer.Write([uint16]32)
    $writer.Write([uint32]$images[$i].Length); $writer.Write([uint32]$offset)
    $offset += $images[$i].Length
}
foreach ($image in $images) { $writer.Write($image) }
$icoPath = Join-Path $root 'src\AWXDownloader.App\app.ico'
[System.IO.File]::WriteAllBytes($icoPath, $ico.ToArray())
Write-Host "Wrote $icoPath"

# --- logo for the README ---
$docs = Join-Path $root 'docs'
New-Item -ItemType Directory -Force $docs | Out-Null
$logoPath = Join-Path $docs 'logo.png'
[System.IO.File]::WriteAllBytes($logoPath, (Get-PngBytes (New-IconBitmap 256)))
Write-Host "Wrote $logoPath"

# --- extension icons ---
$iconDir = Join-Path $root 'extension\icons'
New-Item -ItemType Directory -Force $iconDir | Out-Null
foreach ($size in 16, 32, 48, 128) {
    $path = Join-Path $iconDir "icon$size.png"
    [System.IO.File]::WriteAllBytes($path, (Get-PngBytes (New-IconBitmap $size)))
    Write-Host "Wrote $path"
}
