# Builds the multi-size application icon from a master PNG.
# Run with Windows PowerShell 5.1 (System.Drawing): powershell -NoProfile -File .\design\icons\build-ico.ps1
param(
    [string]$Source = "$PSScriptRoot\icon-master.png",
    [string]$Out = "$PSScriptRoot\RevitMCP.ico"
)

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class IconBuilder
{
    // Flood-fills the uniform backdrop outside the rounded square (from the four
    // corners) into transparency so the .ico has no white corners.
    public static Bitmap MakeTransparentCorners(string path, int tolerance)
    {
        using (var src = new Bitmap(path))
        {
            var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
            Color target = bmp.GetPixel(0, 0);
            bool[,] seen = new bool[bmp.Width, bmp.Height];
            var queue = new Queue<int>();

            Enqueue(queue, seen, 0, 0, bmp);
            Enqueue(queue, seen, bmp.Width - 1, 0, bmp);
            Enqueue(queue, seen, 0, bmp.Height - 1, bmp);
            Enqueue(queue, seen, bmp.Width - 1, bmp.Height - 1, bmp);

            while (queue.Count > 0)
            {
                int v = queue.Dequeue();
                int x = v % bmp.Width;
                int y = v / bmp.Width;
                Color c = bmp.GetPixel(x, y);
                if (Math.Abs(c.R - target.R) + Math.Abs(c.G - target.G) + Math.Abs(c.B - target.B) <= tolerance)
                {
                    bmp.SetPixel(x, y, Color.FromArgb(0, 0, 0, 0));
                    Enqueue(queue, seen, x + 1, y, bmp);
                    Enqueue(queue, seen, x - 1, y, bmp);
                    Enqueue(queue, seen, x, y + 1, bmp);
                    Enqueue(queue, seen, x, y - 1, bmp);
                }
            }
            return bmp;
        }
    }

    private static void Enqueue(Queue<int> queue, bool[,] seen, int x, int y, Bitmap bmp)
    {
        if (x < 0 || y < 0 || x >= bmp.Width || y >= bmp.Height || seen[x, y])
            return;
        seen[x, y] = true;
        queue.Enqueue(y * bmp.Width + x);
    }

    public static byte[] ResizePng(Bitmap src, int size)
    {
        using (var dst = new Bitmap(size, size, PixelFormat.Format32bppArgb))
        {
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(src,
                    new Rectangle(0, 0, size, size),
                    new Rectangle(0, 0, src.Width, src.Height),
                    GraphicsUnit.Pixel);
            }
            using (var ms = new MemoryStream())
            {
                dst.Save(ms, ImageFormat.Png);
                return ms.ToArray();
            }
        }
    }

    // ICO container with PNG-compressed frames (Vista and later).
    public static void WriteIco(string outPath, List<byte[]> frames, int[] sizes)
    {
        using (var fs = File.Create(outPath))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write((short)0);
            bw.Write((short)1);
            bw.Write((short)frames.Count);
            int offset = 6 + 16 * frames.Count;
            for (int i = 0; i < frames.Count; i++)
            {
                int s = sizes[i];
                bw.Write((byte)(s >= 256 ? 0 : s));
                bw.Write((byte)(s >= 256 ? 0 : s));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((short)1);
                bw.Write((short)32);
                bw.Write(frames[i].Length);
                bw.Write(offset);
                offset += frames[i].Length;
            }
            foreach (var frame in frames)
                bw.Write(frame);
        }
    }
}
'@ -ReferencedAssemblies System.Drawing

$bitmap = [IconBuilder]::MakeTransparentCorners($Source, 240)
$sizes = @(256, 128, 64, 48, 32, 24, 16)
$frames = New-Object System.Collections.Generic.List[byte[]]
foreach ($s in $sizes) { $frames.Add([IconBuilder]::ResizePng($bitmap, $s)) }
[IconBuilder]::WriteIco($Out, $frames, $sizes)
$bitmap.Dispose()
Write-Host "written: $Out ($((Get-Item $Out).Length) bytes, frames: $($sizes -join ', '))"
