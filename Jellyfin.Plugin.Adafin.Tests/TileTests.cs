using Jellyfin.Plugin.Adafin.Manhwa;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>Cutting pages into tiles: geometry, pixels, the archive, the disk cache and the render service.</summary>
public sealed class TileTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-tile-tests-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();

    public TileTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static void AssertEvenCut(IReadOnlyList<TileCut> cuts, int height)
    {
        Assert.Equal(height, cuts.Sum(cut => cut.Height));
        Assert.True(cuts.Max(cut => cut.Height) - cuts.Min(cut => cut.Height) <= 1);
        for (var i = 1; i < cuts.Count; i++) Assert.Equal(cuts[i - 1].Top + cuts[i - 1].Height, cuts[i].Top);
    }

    [Fact]
    public void ATallStripIsCutIntoScreenHeightTiles()
    {
        var cuts = TileLayout.Cut(720, 10_500);
        Assert.Equal(7, cuts.Count);
        Assert.All(cuts, cut => Assert.Equal(1500, cut.Height));
        AssertEvenCut(cuts, 10_500);
    }

    [Theory]
    [InlineData(720, 1600, 1)]
    [InlineData(720, 1601, 2)]
    [InlineData(720, 900, 1)]
    [InlineData(400, 300, 1)]
    [InlineData(1, 1, 1)]
    [InlineData(720, 3201, 3)]
    [InlineData(719, 10_001, 7)]
    public void PagesAreCutIntoTheFewestNearEqualTiles(int width, int height, int count)
    {
        var cuts = TileLayout.Cut(width, height);
        Assert.Equal(count, cuts.Count);
        AssertEvenCut(cuts, TileLayout.OutputSize(width, height).Height);
        Assert.All(cuts, cut => Assert.True(cut.Height <= Math.Floor(TileLayout.OutputSize(width, height).Width * TileLayout.MaxAspect)));
    }

    [Fact]
    public void WidePagesAreScaledDownAndNarrowOnesNeverUp()
    {
        Assert.Equal((1080, 1500), TileLayout.OutputSize(2160, 3000));
        Assert.Equal((1080, 1), TileLayout.OutputSize(5000, 1));
        Assert.Equal((300, 5000), TileLayout.OutputSize(300, 5000));
        var tiles = TileLayout.Tiles([(2160, 3000), (300, 5000)]);
        Assert.Equal(new Tile(0, 1080, 1500), tiles[0]);
        // 300 wide: at most 666 tall per tile, so the same screen share as a 720 × 1,600 tile.
        Assert.Equal(8, tiles.Count(tile => tile.Page == 1));
        Assert.All(tiles.Where(tile => tile.Page == 1), tile => Assert.Equal(300, tile.Width));
    }

    [Fact]
    public void RenderedTilesMatchTheLayoutAndJoinWithoutSeams()
    {
        var tiles = TileRenderer.Render(TestImages.Page(720, 10_000));
        var cuts = TileLayout.Cut(720, 10_000);
        Assert.Equal(cuts.Count, tiles.Count);
        for (var i = 0; i < tiles.Count; i++)
        {
            using var tile = TestImages.Decode(tiles[i]);
            Assert.Equal(720, tile.Width);
            Assert.Equal(cuts[i].Height, tile.Height);
            // Band centres stay where they were on the page: no row is lost or repeated at a seam.
            for (var y = 0; y < tile.Height; y++)
            {
                var pageY = cuts[i].Top + y;
                if (pageY % 100 is < 10 or > 90) continue;
                var expected = TestImages.Band(pageY);
                var actual = tile.GetPixel(360, y);
                Assert.InRange(actual.Red, expected.Red - 20, expected.Red + 20);
            }
        }
    }

    [Fact]
    public void ATransparentWidePngBecomesOneWhiteScaledTile()
    {
        var tiles = TileRenderer.Render(TestImages.Page(2000, 1200, SKEncodedImageFormat.Png, transparent: true));
        using var tile = TestImages.Decode(Assert.Single(tiles));
        Assert.Equal(1080, tile.Width);
        Assert.Equal(648, tile.Height);
        Assert.True(tile.GetPixel(500, 300).Red > 245);
    }

    [Fact]
    public void ArchivePagesAreOrderedByFileNameAndJunkIsSkipped()
    {
        var path = Path.Combine(_directory, "ordered.cbz");
        TestImages.Cbz(path,
            ("ComicInfo.xml", "<ComicInfo/>"u8.ToArray()),
            ("010.jpg", TestImages.Page(100, 300)),
            ("__MACOSX/._001.jpg", [1, 2, 3]),
            (".hidden.jpg", [1, 2, 3]),
            ("002.png", TestImages.Page(200, 300, SKEncodedImageFormat.Png)),
            ("sub/001.webp", TestImages.Page(300, 300, SKEncodedImageFormat.Webp)));
        using var archive = ChapterArchive.Open(path);
        Assert.Equal([(300, 300), (200, 300), (100, 300)], archive.PageSizes());
    }

    [Fact]
    public void AHeaderBeyondTheProbeIsStillRead()
    {
        // A 2.5 MB page: the size comes from a 256 KB prefix of a stored entry.
        var path = Path.Combine(_directory, "big.cbz");
        var page = TestImages.NoisyPage(720, 3000);
        Assert.True(page.Length > 256 * 1024);
        TestImages.Cbz(path, ("001.jpg", page));
        using var archive = ChapterArchive.Open(path);
        Assert.Equal([(720, 3000)], archive.PageSizes());
    }

    [Theory]
    [InlineData("not a zip")]
    [InlineData("")]
    public void ABrokenChapterIsUnreadable(string contents)
    {
        var path = Path.Combine(_directory, "broken.cbz");
        File.WriteAllText(path, contents);
        Assert.Throws<ChapterUnreadableException>(() => ChapterArchive.Open(path));
        var empty = Path.Combine(_directory, "empty.cbz");
        TestImages.Cbz(empty, ("ComicInfo.xml", "<ComicInfo/>"u8.ToArray()));
        Assert.Throws<ChapterUnreadableException>(() => ChapterArchive.Open(empty));
        Assert.Throws<ChapterUnreadableException>(() => ChapterArchive.Open(Path.Combine(_directory, "chapter.cbr")));
    }

    private TileCache NewCache(long maxBytes) => new(Path.Combine(_directory, "cache"), () => maxBytes, _clock, NullLogger.Instance);

    [Fact]
    public void TheCacheEvictsTheChaptersReadLeastRecently()
    {
        var cache = NewCache(1000);
        var (a, b, c) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        cache.WriteTile(a, "v1", 0, new byte[300]);
        _clock.Now += TimeSpan.FromMinutes(1);
        cache.WriteTile(b, "v1", 0, new byte[300]);
        _clock.Now += TimeSpan.FromMinutes(1);
        cache.WriteTile(c, "v1", 0, new byte[300]);
        _clock.Now += TimeSpan.FromMinutes(1);
        Assert.NotNull(cache.Tile(a, "v1", 0)); // a is read again, so b is now the oldest
        _clock.Now += TimeSpan.FromMinutes(1);
        cache.WriteTile(c, "v1", 1, new byte[300]);
        Assert.Null(cache.Tile(b, "v1", 0));
        Assert.NotNull(cache.Tile(a, "v1", 0));
        Assert.NotNull(cache.Tile(c, "v1", 1));
        Assert.True(cache.TotalBytes <= 1000);
    }

    [Fact]
    public void APinnedChapterIsNotEvictedAndTheCountSurvivesARestart()
    {
        var cache = NewCache(500);
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        using (cache.Pin(a, "v1"))
        {
            cache.WriteTile(a, "v1", 0, new byte[300]);
            _clock.Now += TimeSpan.FromMinutes(1);
            cache.WriteTile(a, "v1", 1, new byte[300]);
            Assert.NotNull(cache.Tile(a, "v1", 0));
        }
        _clock.Now += TimeSpan.FromMinutes(1);
        cache.WriteTile(b, "v1", 0, new byte[100]);
        Assert.Null(cache.Tile(a, "v1", 0));
        var restarted = NewCache(500);
        Assert.Equal(100, restarted.TotalBytes);
        Assert.NotNull(restarted.Tile(b, "v1", 0));
    }

    [Fact]
    public void InvalidationKeepsOnlyTheCurrentVersion()
    {
        var cache = NewCache(10_000);
        var item = Guid.NewGuid();
        cache.WriteTile(item, "old", 0, new byte[10]);
        cache.WriteTile(item, "new", 0, new byte[20]);
        cache.Invalidate(item, keep: "new");
        Assert.Equal(["new"], cache.Versions(item));
        Assert.Equal(20, cache.TotalBytes);
        cache.Invalidate(item);
        Assert.Empty(cache.Versions(item));
        Assert.Equal(0, cache.TotalBytes);
    }

    private string Chapter(string name, params (int Width, int Height)[] pages)
    {
        var path = Path.Combine(_directory, "library", name);
        TestImages.Cbz(path, pages.Select((page, i) => ($"{i:000}.jpg", TestImages.Page(page.Width, page.Height))).ToArray());
        return path;
    }

    [Fact]
    public async Task TilesAreRenderedOnAMissOnceAndServedFromDiskAfter()
    {
        var path = Chapter("one.cbz", (720, 10_000), (720, 900));
        using var service = new TileService(NewCache(100_000_000), 2, NullLogger.Instance);
        var item = Guid.NewGuid();
        var layout = await service.LayoutAsync(item, path, CancellationToken.None);
        Assert.Equal(8, layout.Tiles.Count);
        Assert.Equal(7, layout.FirstTile(1));
        // The reader asks for several tiles of one page at once: one render serves them all.
        var results = await Task.WhenAll(Enumerable.Range(0, 7).Select(i => service.TileAsync(item, path, layout.Version, i, CancellationToken.None)));
        Assert.All(results, result => Assert.True(result!.Value.File.Length > 0));
        Assert.Equal(7, service.Cache.TileCount(item, layout.Version));
        Assert.Null(await service.TileAsync(item, path, layout.Version, 8, CancellationToken.None));
        var written = results[0]!.Value.File.LastWriteTimeUtc;
        var again = await service.TileAsync(item, path, null, 0, CancellationToken.None);
        Assert.Equal(written, again!.Value.File.LastWriteTimeUtc);
    }

    [Fact]
    public async Task AReplacedChapterDropsItsOldTiles()
    {
        var path = Chapter("replaced.cbz", (720, 3000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var before = await service.LayoutAsync(item, path, CancellationToken.None);
        await service.TileAsync(item, path, before.Version, 0, CancellationToken.None);

        TestImages.Cbz(path, ("001.jpg", TestImages.Page(720, 1000)));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        // Tile requests trust the version they name; the next pages call (or library scan) notices the change.
        var after = await service.LayoutAsync(item, path, CancellationToken.None);
        await Assert.ThrowsAsync<StaleVersionException>(() => service.TileAsync(item, path, before.Version, 0, CancellationToken.None));
        Assert.NotEqual(before.Version, after.Version);
        Assert.Single(after.Tiles);
        Assert.Equal([after.Version], service.Cache.Versions(item));
    }

    [Fact]
    public async Task AMissForAVersionTheServerHasNotSeenChangeStatsTheFile()
    {
        var path = Chapter("missed.cbz", (720, 3000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var before = await service.LayoutAsync(item, path, CancellationToken.None);
        TestImages.Cbz(path, ("001.jpg", TestImages.Page(720, 1000)));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        // Not rendered yet: the render reads the file, finds it changed and refuses rather than mix versions.
        await Assert.ThrowsAsync<StaleVersionException>(() => service.TileAsync(item, path, before.Version, 0, CancellationToken.None));
    }

    [Fact]
    public void TheWatcherQueuesNewChaptersOnlyWhenRenderingAheadIsOn()
    {
        var path = Chapter("watched.cbz", (720, 1000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var preRender = false;
        var watcher = new ManhwaWatcher(null!, service, new ManhwaSwitch(() => true, () => preRender));
        var book = new MediaBrowser.Controller.Entities.Book { Id = Guid.NewGuid(), Path = path };
        var epub = new MediaBrowser.Controller.Entities.Book { Id = Guid.NewGuid(), Path = Path.ChangeExtension(path, ".epub") };
        watcher.OnAdded(null, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = book });
        Assert.Equal(0, service.QueueLength);
        preRender = true;
        watcher.OnAdded(null, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = epub });
        watcher.OnUpdated(null, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = book });
        Assert.Equal(0, service.QueueLength);
        watcher.OnAdded(null, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = book });
        watcher.OnAdded(null, new MediaBrowser.Controller.Library.ItemChangeEventArgs { Item = book });
        Assert.Equal(1, service.QueueLength);
    }

    [Fact]
    public async Task RenderingAheadFillsOnlyFreeRoom()
    {
        var path = Chapter("ahead.cbz", (720, 3200), (720, 1600));
        using (var roomy = new TileService(NewCache(100_000_000), 1, NullLogger.Instance))
        {
            var item = Guid.NewGuid();
            Assert.True(await roomy.PreRenderAsync(item, path, CancellationToken.None));
            Assert.Equal(3, roomy.Cache.TileCount(item, ChapterArchive.Version(path)));
        }
        using var full = new TileService(new TileCache(Path.Combine(_directory, "small"), () => 10_000, _clock, NullLogger.Instance), 1, NullLogger.Instance);
        var other = Guid.NewGuid();
        Assert.False(await full.PreRenderAsync(other, path, CancellationToken.None));
        Assert.Equal(0, full.Cache.TileCount(other, ChapterArchive.Version(path)));
    }
}
