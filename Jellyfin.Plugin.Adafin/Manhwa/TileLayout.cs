namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>One tile of a chapter: its size in pixels and the source page it was cut from (0-based).</summary>
public sealed record Tile(int Page, int Width, int Height);

/// <summary>Where one tile sits on its source page, in the page's (possibly scaled) output pixels.</summary>
public sealed record TileCut(int Top, int Height);

/// <summary>
/// How pages become tiles. Pure: the same page size always gives the same tiles, so a layout computed from
/// image headers matches the tiles rendered later.
/// </summary>
public static class TileLayout
{
    /// <summary>Wider pages are scaled down to this width. Narrower pages are never scaled up.</summary>
    public const int MaxWidth = 1080;

    /// <summary>A tile is at most this tall per pixel of width: 1,600 for a 720-wide strip.</summary>
    public const double MaxAspect = 1600.0 / 720.0;

    /// <summary>Bump when the cutting rules change, so old tiles are rendered again.</summary>
    public const int Revision = 1;

    /// <summary>The page's output size: scaled down to <see cref="MaxWidth"/> when wider, otherwise as is.</summary>
    public static (int Width, int Height) OutputSize(int width, int height)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "A page has a positive size.");
        if (width <= MaxWidth) return (width, height);
        var scaled = (int)Math.Max(1, Math.Round(height * (double)MaxWidth / width, MidpointRounding.AwayFromZero));
        return (MaxWidth, scaled);
    }

    /// <summary>
    /// The page's tiles, top to bottom, in output pixels. A page no taller than one tile stays whole; a taller one
    /// is cut into the fewest tiles that fit, of near-equal height (they differ by at most one pixel), so there is
    /// never a sliver at the bottom.
    /// </summary>
    public static IReadOnlyList<TileCut> Cut(int width, int height)
    {
        var (outWidth, outHeight) = OutputSize(width, height);
        var maxHeight = Math.Max(1, (int)Math.Floor(outWidth * MaxAspect));
        var count = (outHeight + maxHeight - 1) / maxHeight;
        var cuts = new TileCut[count];
        for (var i = 0; i < count; i++)
        {
            var top = (int)((long)outHeight * i / count);
            var bottom = (int)((long)outHeight * (i + 1) / count);
            cuts[i] = new TileCut(top, bottom - top);
        }
        return cuts;
    }

    /// <summary>Every tile of a chapter, in reading order, from its pages' source sizes.</summary>
    public static IReadOnlyList<Tile> Tiles(IReadOnlyList<(int Width, int Height)> pages)
    {
        var tiles = new List<Tile>();
        for (var page = 0; page < pages.Count; page++)
        {
            var (width, height) = pages[page];
            var outWidth = OutputSize(width, height).Width;
            foreach (var cut in Cut(width, height)) tiles.Add(new Tile(page, outWidth, cut.Height));
        }
        return tiles;
    }
}
