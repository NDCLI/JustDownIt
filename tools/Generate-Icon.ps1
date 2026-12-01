<#
.SYNOPSIS
    Renders the JustDownIt application icon (multi-size, PNG-compressed ICO)
    matching the minimalist JustCryptDns desktop ecosystem to src/JustDownIt.Desktop/Resources/AppIcon.ico.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root 'src/JustDownIt.Desktop/Resources/AppIcon.ico'
New-Item -ItemType Directory -Force -Path (Split-Path $out) | Out-Null

function New-IconPng([int]$size) {
    $bmp = New-Object System.Drawing.Bitmap $size, $size, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = 'AntiAlias'
    $g.PixelOffsetMode = 'HighQuality'
    $g.Clear([System.Drawing.Color]::Transparent)

    $s = $size / 24.0
    $r = 6 * $s
    $rect = New-Object System.Drawing.RectangleF 0, 0, ($size - 1), ($size - 1)
    $bg = New-Object System.Drawing.Drawing2D.GraphicsPath
    $bg.AddArc($rect.X, $rect.Y, $r * 2, $r * 2, 180, 90)
    $bg.AddArc($rect.Right - $r * 2, $rect.Y, $r * 2, $r * 2, 270, 90)
    $bg.AddArc($rect.Right - $r * 2, $rect.Bottom - $r * 2, $r * 2, $r * 2, 0, 90)
    $bg.AddArc($rect.X, $rect.Bottom - $r * 2, $r * 2, $r * 2, 90, 90)
    $bg.CloseFigure()

    $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush $rect, ([System.Drawing.Color]::FromArgb(255, 37, 99, 235)), ([System.Drawing.Color]::FromArgb(255, 109, 40, 217)), 45
    $g.FillPath($brush, $bg)

    $m = 0.18 * $size
    $k = (24 - 2 * ($m / $s)) / 24.0
    function P([double]$x, [double]$y) {
        New-Object System.Drawing.PointF ($m + $x * $s * $k), ($m + $y * $s * $k)
    }

    # Soft translucent badge behind download arrow
    $badgeRect = New-Object System.Drawing.RectangleF ($m + 3.5 * $s * $k), ($m + 2.5 * $s * $k), (17 * $s * $k), (19 * $s * $k)
    $badgeBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(40, 255, 255, 255))
    $g.FillEllipse($badgeBrush, $badgeRect)

    $strokeWidth = [Math]::Max(1.4, 2.3 * $s * $k)
    $pen = New-Object System.Drawing.Pen ([System.Drawing.Color]::White), $strokeWidth
    $pen.StartCap = 'Round'
    $pen.EndCap = 'Round'
    $pen.LineJoin = 'Round'

    # Vertical stem of download arrow
    $g.DrawLine($pen, (P 12 4.5), (P 12 14.5))
    # Chevron head
    $g.DrawLines($pen, [System.Drawing.PointF[]]@((P 7.5 10.5), (P 12 15), (P 16.5 10.5)))
    # Slim horizontal tray / base bar
    $g.DrawLine($pen, (P 6 18.8), (P 18 18.8))

    $pen.Dispose()
    $badgeBrush.Dispose()
    $brush.Dispose()
    $bg.Dispose()
    $g.Dispose()

    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    return , $ms.ToArray()
}

$sizes = 16, 20, 24, 32, 40, 48, 64, 256
$images = foreach ($sz in $sizes) { , (New-IconPng $sz) }
$fs = [System.IO.File]::Create($out)
$bw = New-Object System.IO.BinaryWriter $fs
$bw.Write([UInt16]0)
$bw.Write([UInt16]1)
$bw.Write([UInt16]$sizes.Count)

$offset = 6 + 16 * $sizes.Count
for ($i = 0; $i -lt $sizes.Count; $i++) {
    $sz = $sizes[$i]
    $dim = if ($sz -ge 256) { 0 } else { $sz }
    $bw.Write([byte]$dim)
    $bw.Write([byte]$dim)
    $bw.Write([byte]0)
    $bw.Write([byte]0)
    $bw.Write([UInt16]1)
    $bw.Write([UInt16]32)
    $bw.Write([UInt32]$images[$i].Length)
    $bw.Write([UInt32]$offset)
    $offset += $images[$i].Length
}

foreach ($img in $images) { $bw.Write($img) }
$bw.Close()
$fs.Dispose()
Write-Host "Wrote $out"
