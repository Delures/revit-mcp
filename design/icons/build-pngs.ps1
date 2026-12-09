# Regenerates the small PNG icons (ribbon, window header, tray balloon) from the master PNG.
# Run with Windows PowerShell 5.1 (System.Drawing): powershell -NoProfile -File .\design\icons\build-pngs.ps1
param(
    [string]$Source = "$PSScriptRoot\icon-master.png",
    [string]$OutDir = "$PSScriptRoot\..\..\src\RevitMCP.Plugin\Resources"
)

Add-Type -TypeDefinition @'
using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class PngIconBuilder
{
    // Flood-fills the uniform backdrop outside the rounded square (from the four
    // corners) into transparency so small sizes keep a clean silhouette.
    public static Bitmap MakeTransparentCorners(string path, int tolerance)
    {
        using (var src = new Bitmap(path))
        {
            var bmp = src.Clone(new Rectangle(0, 0, src.Width, src.Height), PixelFormat.Format32bppArgb);
            Color target = bmp.GetPixel(0, 0);
            bool[,] seen = new bool[bmp.Width, bmp.Height];
            var queue = new System.Collections.Generic.Queue<int>();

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

    private static void Enqueue(System.Collections.Generic.Queue<int> queue, bool[,] seen, int x, int y, Bitmap bmp)
    {
        if (x < 0 || y < 0 || x >= bmp.Width || y >= bmp.Height || seen[x, y])
            return;
        seen[x, y] = true;
        queue.Enqueue(y * bmp.Width + x);
    }

    public static void SaveResized(Bitmap src, int size, string outPath)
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
            dst.Save(outPath, ImageFormat.Png);
        }
    }
}
'@ -ReferencedAssemblies System.Drawing

$bitmap = [PngIconBuilder]::MakeTransparentCorners($Source, 240)
foreach ($s in @(16, 32, 64)) {
    $out = Join-Path $OutDir "icon$s.png"
    [PngIconBuilder]::SaveResized($bitmap, $s, $out)
    Write-Host "written: $out ($((Get-Item $out).Length) bytes)"
}
$bitmap.Dispose()
