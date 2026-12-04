using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>Cuts one decoded page into JPEG tiles with Jellyfin's own SkiaSharp.</summary>
public static class TileRenderer
{
    public const int Quality = 80;

    /// <summary>Pages over this many pixels are decoded at a reduced scale, so one page never takes more than ~240 MB.</summary>
    public const long MaxDecodePixels = 60_000_000;

    /// <summary>The page's tiles as JPEG bytes, top to bottom, cut as <see cref="TileLayout.Cut"/> says.</summary>
    public static IReadOnlyList<byte[]> Render(byte[] page)
    {
        using var data = SKData.CreateCopy(page);
        using var codec = SKCodec.Create(data) ?? throw new ChapterUnreadableException("The page is not a supported image.");
        var source = codec.Info;
        if (source.Width <= 0 || source.Height <= 0) throw new ChapterUnreadableException("The page has no size.");

        var decodeSize = new SKSizeI(source.Width, source.Height);
        if ((long)source.Width * source.Height > MaxDecodePixels)
            decodeSize = codec.GetScaledDimensions((float)Math.Sqrt(MaxDecodePixels / ((double)source.Width * source.Height)));
        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new ChapterUnreadableException($"The page could not be decoded ({result}).");
        using var image = SKImage.FromBitmap(bitmap);

        // The layout is computed from the source size, so tiles match it even when decoding was scaled.
        var (outWidth, outHeight) = TileLayout.OutputSize(source.Width, source.Height);
        var scaleY = (float)decodeSize.Height / outHeight;
        var scaled = decodeSize.Width != outWidth || decodeSize.Height != outHeight;
        var sampling = scaled ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKFilterMode.Nearest);
        var tiles = new List<byte[]>();
        foreach (var cut in TileLayout.Cut(source.Width, source.Height))
        {
            using var tile = new SKBitmap(new SKImageInfo(outWidth, cut.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(tile))
            {
                // Transparent pages are drawn on white, as readers show them.
                canvas.Clear(SKColors.White);
                var from = new SKRect(0, cut.Top * scaleY, decodeSize.Width, (cut.Top + cut.Height) * scaleY);
                canvas.DrawImage(image, from, new SKRect(0, 0, outWidth, cut.Height), sampling);
            }
            using var encoded = tile.Encode(SKEncodedImageFormat.Jpeg, Quality)
                ?? throw new InvalidOperationException("JPEG encoding failed.");
            tiles.Add(encoded.ToArray());
        }
        return tiles;
    }
}
