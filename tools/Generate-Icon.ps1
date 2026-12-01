<#
.SYNOPSIS
    Generates multi-size transparent-corner AppIcon.ico and browser extension PNG icons
    from src/JustDownIt.Desktop/Resources/AppIconSource.png.
#>
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$csharpSource = @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

public static class IconBuilder
{
    public static Bitmap PrepareTransparentIconSource(string sourcePath)
    {
        using (Bitmap raw = new Bitmap(sourcePath))
        {
            Bitmap bmp = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.DrawImage(raw, 0, 0, raw.Width, raw.Height);
            }

            int width = bmp.Width;
            int height = bmp.Height;
            Rectangle lockRect = new Rectangle(0, 0, width, height);
            BitmapData data = bmp.LockBits(lockRect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int stride = data.Stride;
                int totalBytes = Math.Abs(stride) * height;
                byte[] pixels = new byte[totalBytes];
                Marshal.Copy(data.Scan0, pixels, 0, totalBytes);

                bool[] visited = new bool[width * height];
                bool[] transparent = new bool[width * height];
                Queue<int> queue = new Queue<int>();

                // Seed BFS flood-fill from all 4 outer edges to remove white matte without touching inner white shapes.
                for (int x = 0; x < width; x++)
                {
                    EnqueueIfNearWhite(pixels, stride, width, x, 0, visited, transparent, queue);
                    EnqueueIfNearWhite(pixels, stride, width, x, height - 1, visited, transparent, queue);
                }
                for (int y = 0; y < height; y++)
                {
                    EnqueueIfNearWhite(pixels, stride, width, 0, y, visited, transparent, queue);
                    EnqueueIfNearWhite(pixels, stride, width, width - 1, y, visited, transparent, queue);
                }

                int[] dx = new int[] { 1, -1, 0, 0 };
                int[] dy = new int[] { 0, 0, 1, -1 };

                while (queue.Count > 0)
                {
                    int idx = queue.Dequeue();
                    int px = idx % width;
                    int py = idx / width;

                    for (int dir = 0; dir < 4; dir++)
                    {
                        int nx = px + dx[dir];
                        int ny = py + dy[dir];
                        if (nx >= 0 && nx < width && ny >= 0 && ny < height)
                        {
                            EnqueueIfNearWhite(pixels, stride, width, nx, ny, visited, transparent, queue);
                        }
                    }
                }

                // Clear flooded background pixels and softly feather anti-aliased corner fringes touching transparent background.
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int pIndex = y * width + x;
                        int offset = y * stride + x * 4;
                        if (transparent[pIndex])
                        {
                            pixels[offset + 3] = 0;
                            continue;
                        }

                        byte b = pixels[offset];
                        byte g = pixels[offset + 1];
                        byte r = pixels[offset + 2];
                        int minChannel = Math.Min(r, Math.Min(g, b));
                        if (minChannel >= 185 && HasTransparentNeighbor(transparent, width, height, x, y))
                        {
                            // Smoothly reduce alpha for light gray fringe pixels on rounded dark-navy edges.
                            double alphaScale = Math.Max(0.0, Math.Min(1.0, (240.0 - minChannel) / 55.0));
                            pixels[offset + 3] = (byte)Math.Round(pixels[offset + 3] * alphaScale);
                        }
                    }
                }

                // Find tight bounding box of visible icon artwork.
                int minX = width;
                int minY = height;
                int maxX = -1;
                int maxY = -1;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte alpha = pixels[y * stride + x * 4 + 3];
                        if (alpha > 16)
                        {
                            if (x < minX) minX = x;
                            if (x > maxX) maxX = x;
                            if (y < minY) minY = y;
                            if (y > maxY) maxY = y;
                        }
                    }
                }

                Marshal.Copy(pixels, 0, data.Scan0, totalBytes);

                if (maxX <= minX || maxY <= minY)
                {
                    minX = 0;
                    minY = 0;
                    maxX = width - 1;
                    maxY = height - 1;
                }

                int cropW = (maxX - minX) + 1;
                int cropH = (maxY - minY) + 1;
                int side = Math.Max(cropW, cropH);
                int pad = Math.Max(4, (int)Math.Round(side * 0.02));
                int canvasSize = side + (pad * 2);

                Bitmap cropped = new Bitmap(canvasSize, canvasSize, PixelFormat.Format32bppArgb);
                bmp.UnlockBits(data);
                data = null;

                using (Graphics cg = Graphics.FromImage(cropped))
                {
                    cg.CompositingMode = CompositingMode.SourceCopy;
                    cg.Clear(Color.Transparent);
                    cg.CompositingMode = CompositingMode.SourceOver;
                    cg.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    cg.SmoothingMode = SmoothingMode.HighQuality;
                    cg.PixelOffsetMode = PixelOffsetMode.HighQuality;

                    int destX = (canvasSize - cropW) / 2;
                    int destY = (canvasSize - cropH) / 2;
                    cg.DrawImage(
                        bmp,
                        new Rectangle(destX, destY, cropW, cropH),
                        new Rectangle(minX, minY, cropW, cropH),
                        GraphicsUnit.Pixel);
                }

                bmp.Dispose();
                return cropped;
            }
            finally
            {
                if (data != null)
                {
                    bmp.UnlockBits(data);
                }
            }
        }
    }

    public static byte[] ResizeToPngBytes(Bitmap source, int size)
    {
        using (Bitmap resized = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        using (Graphics g = Graphics.FromImage(resized))
        using (MemoryStream ms = new MemoryStream())
        {
            g.Clear(Color.Transparent);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.DrawImage(source, 0, 0, size, size);
            resized.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
    }

    private static void EnqueueIfNearWhite(
        byte[] pixels,
        int stride,
        int width,
        int x,
        int y,
        bool[] visited,
        bool[] transparent,
        Queue<int> queue)
    {
        int pIndex = y * width + x;
        if (visited[pIndex])
        {
            return;
        }
        visited[pIndex] = true;

        int offset = y * stride + x * 4;
        byte b = pixels[offset];
        byte g = pixels[offset + 1];
        byte r = pixels[offset + 2];
        byte a = pixels[offset + 3];

        if (a < 32 || (r >= 232 && g >= 232 && b >= 232))
        {
            transparent[pIndex] = true;
            queue.Enqueue(pIndex);
        }
    }

    private static bool HasTransparentNeighbor(bool[] transparent, int width, int height, int x, int y)
    {
        for (int dy = -2; dy <= 2; dy++)
        {
            int ny = y + dy;
            if (ny < 0 || ny >= height) continue;
            for (int dx = -2; dx <= 2; dx++)
            {
                int nx = x + dx;
                if (nx < 0 || nx >= width) continue;
                if (transparent[ny * width + nx]) return true;
            }
        }
        return false;
    }
}
'@

Add-Type -TypeDefinition $csharpSource -ReferencedAssemblies System.Drawing

$root = Split-Path -Parent $PSScriptRoot
$sourcePng = Join-Path $root 'src/JustDownIt.Desktop/Resources/AppIconSource.png'
if (-not (Test-Path $sourcePng)) {
    throw "Source PNG not found: $sourcePng"
}

$outIco = Join-Path $root 'src/JustDownIt.Desktop/Resources/AppIcon.ico'
$extIconsDir = Join-Path $root 'src/JustDownIt.BrowserExtension/icons'
New-Item -ItemType Directory -Force -Path (Split-Path $outIco) | Out-Null
New-Item -ItemType Directory -Force -Path $extIconsDir | Out-Null

$prepared = [IconBuilder]::PrepareTransparentIconSource($sourcePng)
try {
    $sizes = 16, 20, 24, 32, 40, 48, 64, 256
    $images = foreach ($sz in $sizes) { , ([IconBuilder]::ResizeToPngBytes($prepared, $sz)) }

    $fs = [System.IO.File]::Create($outIco)
    $bw = New-Object System.IO.BinaryWriter $fs
    try {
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
    }
    finally {
        $bw.Close()
        $fs.Dispose()
    }

    # Export PNG icons for the browser extension as well
    foreach ($extSize in 16, 48, 128) {
        $extPath = Join-Path $extIconsDir ("icon{0}.png" -f $extSize)
        [System.IO.File]::WriteAllBytes($extPath, ([IconBuilder]::ResizeToPngBytes($prepared, $extSize)))
    }
}
finally {
    $prepared.Dispose()
}

Write-Host "Wrote $outIco and browser extension icons in $extIconsDir"
