using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>Cuts one decoded page into JPEG tiles with Jellyfin's own SkiaSharp.</summary>
public static class TileRenderer
{
    public const int Quality = 80;

    /// <summary>
    /// The most pixels one page is decoded to: ~96 MB of RGBA. With the page's bytes (at most
    /// <see cref="ChapterArchive.MaxPageBytes"/>, held twice), mipmaps when scaling and one tile, a render holds at
    /// most ~270 MB. Larger JPEGs are decoded at a smaller scale; other formats that large are refused.
    /// </summary>
    public const long MaxDecodePixels = 24_000_000;

    /// <summary>
    /// The size a page is decoded at: its own size when that fits under <see cref="MaxDecodePixels"/>; for a
    /// decoder that can scale (JPEG), the largest scale it offers that fits; otherwise null (refused).
    /// </summary>
    public static SKSizeI? DecodeSize(SKSizeI source, bool scalable, Func<float, SKSizeI> scaled)
    {
        static long Pixels(SKSizeI size) => (long)size.Width * size.Height;
        if (source.Width <= 0 || source.Height <= 0) return null;
        if (Pixels(source) <= MaxDecodePixels) return source;
        if (!scalable) return null;
        // JPEG decoders scale in eighths; try each step down from the one that should fit.
        for (var scale = (float)Math.Sqrt(MaxDecodePixels / (double)Pixels(source)); scale >= 0.125f; scale -= 0.125f)
        {
            var size = scaled(scale);
            if (size.Width > 0 && size.Height > 0 && Pixels(size) <= MaxDecodePixels) return size;
        }
        return null;
    }

    public static SKSizeI? DecodeSize(SKCodec codec) =>
        DecodeSize(new SKSizeI(codec.Info.Width, codec.Info.Height), codec.EncodedFormat == SKEncodedImageFormat.Jpeg, codec.GetScaledDimensions);

    /// <summary>The page's tiles as JPEG bytes, top to bottom, cut as <see cref="TileLayout.Cut"/> says.</summary>
    /// <exception cref="ChapterUnreadableException">The page cannot be decoded, is too large, or encoding failed.</exception>
    public static IReadOnlyList<byte[]> Render(byte[] page)
    {
        try
        {
            return RenderPage(page);
        }
        catch (Exception ex) when (ex is not (ChapterUnreadableException or OutOfMemoryException))
        {
            // SkiaSharp reports allocation and codec failures as plain exceptions.
            throw new ChapterUnreadableException("The page could not be rendered.", ex);
        }
    }

    private static IReadOnlyList<byte[]> RenderPage(byte[] page)
    {
        using var data = SKData.CreateCopy(page);
        using var codec = SKCodec.Create(data) ?? throw new ChapterUnreadableException("The page is not a supported image.");
        var source = codec.Info;
        TileLayout.Check([(source.Width, source.Height)]);
        var decodeSize = DecodeSize(codec) ?? throw new ChapterUnreadableException("The page is too large to decode.");
        var decodeInfo = new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(decodeInfo)) throw new ChapterUnreadableException("The page's pixels could not be allocated.");
        var result = codec.GetPixels(decodeInfo, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new ChapterUnreadableException($"The page could not be decoded ({result}).");
        // Immutable, so the image shares the decoded pixels instead of copying them.
        bitmap.SetImmutable();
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
                ?? throw new ChapterUnreadableException("JPEG encoding failed.");
            tiles.Add(encoded.ToArray());
        }
        return tiles;
    }
}
