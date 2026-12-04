namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>A chapter's pages and tiles for one version of its file.</summary>
public sealed class ChapterLayout
{
    private readonly int[] _firstTile;

    /// <exception cref="ChapterUnreadableException">The pages would cut into too many tiles.</exception>
    public ChapterLayout(string version, IReadOnlyList<(int Width, int Height)> pages)
    {
        TileLayout.Check(pages);
        Version = version;
        Pages = pages;
        Tiles = TileLayout.Tiles(pages);
        _firstTile = new int[pages.Count];
        for (var i = Tiles.Count - 1; i >= 0; i--) _firstTile[Tiles[i].Page] = i;
    }

    public string Version { get; }

    /// <summary>Source page sizes, in page order.</summary>
    public IReadOnlyList<(int Width, int Height)> Pages { get; }

    public IReadOnlyList<Tile> Tiles { get; }

    /// <summary>The index of the page's first tile.</summary>
    public int FirstTile(int page) => _firstTile[page];
}
