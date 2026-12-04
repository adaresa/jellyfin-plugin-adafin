using System.IO.Compression;
using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Generated pages and chapters: nothing from real sources.</summary>
public static class TestImages
{
    /// <summary>Horizontal bands, 100 px each, alternating dark and light, so seams and order can be checked.</summary>
    public static SKColor Band(int y) => (y / 100) % 2 == 0 ? new SKColor(40, 40, 40) : new SKColor(220, 220, 220);

    public static byte[] Page(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg, bool transparent = false, int quality = 90)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            if (transparent) canvas.Clear(SKColors.Transparent);
            else
            {
                using var paint = new SKPaint();
                for (var top = 0; top < height; top += 100)
                {
                    paint.Color = Band(top);
                    canvas.DrawRect(0, top, width, Math.Min(100, height - top), paint);
                }
            }
        }
        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>Busy pixels (noise), so JPEG sizes resemble drawn art rather than flat colour.</summary>
    public static byte[] NoisyPage(int width, int height, int seed = 1)
    {
        var random = new Random(seed);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var baseShade = (byte)(80 + (y / 50 % 5) * 30);
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var noise = random.Next(-40, 40);
                pixels[i] = (byte)Math.Clamp(baseShade + noise, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp(baseShade + noise / 2 + x % 64, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp(baseShade - noise, 0, 255);
                pixels[i + 3] = 255;
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    public static void Cbz(string path, params (string Name, byte[] Bytes)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            // Pages are stored, as comic tools write them.
            var entry = zip.CreateEntry(name, name.EndsWith(".xml", StringComparison.Ordinal) ? CompressionLevel.Optimal : CompressionLevel.NoCompression);
            using var output = entry.Open();
            output.Write(bytes);
        }
    }

    public static SKBitmap Decode(byte[] bytes) => SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("Not an image.");
}
