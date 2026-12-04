using System.IO.Compression;
using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => Now.UtcTicks;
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

    public static void Cbz(string path, params (string Name, byte[] Bytes)[] entries) => Cbz(path, CompressionLevel.NoCompression, entries);

    public static void Cbz(string path, CompressionLevel pages, params (string Name, byte[] Bytes)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            // Pages are stored by default, as comic tools write them.
            var entry = zip.CreateEntry(name, name.EndsWith(".xml", StringComparison.Ordinal) ? CompressionLevel.Optimal : pages);
            using var output = entry.Open();
            output.Write(bytes);
        }
    }

    /// <summary>
    /// Only a PNG signature and header claiming <paramref name="width"/> × <paramref name="height"/>, plus a few
    /// bytes of data (<paramref name="data"/>, a cut-off stream by default): what a damaged or hostile page looks like.
    /// </summary>
    public static byte[] PngHeader(int width, int height, byte[]? data = null)
    {
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 6; // RGBA
        var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        Chunk(output, "IHDR", header);
        Chunk(output, "IDAT", data ?? [0x78, 0x9C, 0x01, 0x02, 0x03]);
        return output.ToArray();
    }

    private static void Chunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        output.Write(length);
        var typed = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        output.Write(typed);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(length, Crc32(typed));
        output.Write(length);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>Makes the archive's directory claim the first entry runs past the end of the file, as in a cut-off copy.</summary>
    public static void TruncateFirstEntry(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var central = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4B, 0x01, 0x02 });
        var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(central + 24));
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(central + 24), size + 8 * 1024 * 1024);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(central + 20), size + 8 * 1024 * 1024);
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>Flips bytes near the end of the first entry's compressed data: its start still reads.</summary>
    public static void DamageFirstEntryTail(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var local = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4B, 0x03, 0x04 });
        var compressed = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(local + 18));
        var nameLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(local + 26));
        var extraLength = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(local + 28));
        var end = local + 30 + nameLength + extraLength + compressed;
        // Wide enough to hit a block header even when the data went into stored blocks.
        for (var i = end - 140_000; i < end - 1000; i++) bytes[i] ^= 0x5A;
        File.WriteAllBytes(path, bytes);
    }

    public static SKBitmap Decode(byte[] bytes) => SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("Not an image.");
}
