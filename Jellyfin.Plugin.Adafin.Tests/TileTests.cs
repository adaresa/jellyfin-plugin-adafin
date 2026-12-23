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
        Assert.True(page.Length > 600_000);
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
        foreach (var result in results)
        {
            Assert.True(result!.Value.Stream.Length > 0);
            await result.Value.Stream.DisposeAsync();
        }
        Assert.Equal(7, service.Cache.TileCount(item, layout.Version));
        Assert.Null(await service.TileAsync(item, path, layout.Version, 8, CancellationToken.None));
        var written = service.Cache.Tile(item, layout.Version, 0)!.LastWriteTimeUtc;
        var again = await service.TileAsync(item, path, null, 0, CancellationToken.None);
        await again!.Value.Stream.DisposeAsync();
        Assert.Equal(written, service.Cache.Tile(item, layout.Version, 0)!.LastWriteTimeUtc);
    }

    [Fact]
    public async Task AReplacedChapterDropsItsOldTiles()
    {
        var path = Chapter("replaced.cbz", (720, 3000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var before = await service.LayoutAsync(item, path, CancellationToken.None);
        await (await service.TileAsync(item, path, before.Version, 0, CancellationToken.None))!.Value.Stream.DisposeAsync();

        TestImages.Cbz(path, ("001.jpg", TestImages.Page(720, 1000)));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        // A pages call notices the change at once; tile requests within seconds (see the next tests).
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
    public async Task AnOldVersionIsRefusedOnceTheServerLooksAgainEvenWhenItsTilesWereCached()
    {
        var path = Chapter("seen-again.cbz", (720, 3000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance, _clock);
        var item = Guid.NewGuid();
        var before = await service.LayoutAsync(item, path, CancellationToken.None);
        await (await service.TileAsync(item, path, before.Version, 0, CancellationToken.None))!.Value.Stream.DisposeAsync();
        TestImages.Cbz(path, ("001.jpg", TestImages.Page(720, 1000)));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        _clock.Now += TileService.FreshFor + TimeSpan.FromSeconds(1);
        await Assert.ThrowsAsync<StaleVersionException>(() => service.TileAsync(item, path, before.Version, 0, CancellationToken.None));
        Assert.DoesNotContain(before.Version, service.Cache.Versions(item));
    }

    [Fact]
    public async Task AnInvalidatedVersionIsNotWrittenBackByARenderStillRunning()
    {
        var cache = NewCache(100_000_000);
        var item = Guid.NewGuid();
        cache.Invalidate(item, keep: "new");
        cache.WriteTile(item, "old", 0, new byte[10]);
        cache.WriteTile(item, "new", 0, new byte[10]);
        Assert.Equal(["new"], cache.Versions(item));
        cache.Invalidate(item);
        cache.WriteTile(item, "new", 1, new byte[10]);
        Assert.Empty(cache.Versions(item));
        await Task.CompletedTask;
    }

    [Fact]
    public void JpegsOverTheDecodeCapAreScaledAndOtherFormatsRefused()
    {
        // A JPEG decoder offers eighths: 1080 × 30,000 (32.4 MP) decodes at 6/8.
        SKSizeI Eighths(float scale) { var n = (int)Math.Ceiling(scale * 8); return new SKSizeI(1080 * n / 8, 30_000 * n / 8); }
        Assert.Equal(new SKSizeI(810, 22_500), TileRenderer.DecodeSize(new SKSizeI(1080, 30_000), scalable: true, Eighths));
        Assert.Null(TileRenderer.DecodeSize(new SKSizeI(1080, 30_000), scalable: false, Eighths));
        Assert.Equal(new SKSizeI(720, 10_500), TileRenderer.DecodeSize(new SKSizeI(720, 10_500), scalable: false, Eighths));
        Assert.Null(TileRenderer.DecodeSize(new SKSizeI(100_000, 100_000), scalable: true, _ => new SKSizeI(12_500, 12_500)));
    }

    [Theory]
    [InlineData(1080, 900_000)] // decodes to ~3.9 GB: refused from the header alone
    [InlineData(1600, 60_000)]
    [InlineData(1, 1_000_000)] // tiny to decode, but 500,000 tiles
    public void APageTooLargeOrTooTallIsRefusedBeforeDecoding(int width, int height)
    {
        var page = TestImages.PngHeader(width, height);
        Assert.True(page.Length < 100);
        var path = Path.Combine(_directory, $"huge-{width}.cbz");
        TestImages.Cbz(path, ("001.png", page));
        using var archive = ChapterArchive.Open(path);
        Assert.Throws<ChapterUnreadableException>(() => archive.PageSizes());
        var before = GC.GetTotalAllocatedBytes(precise: true);
        Assert.Throws<ChapterUnreadableException>(() => TileRenderer.Render(page));
        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - before < 10_000_000);
    }

    [Fact]
    public void AChapterOfTooManyTilesIsRefused()
    {
        Assert.Throws<ChapterUnreadableException>(() => new ChapterLayout("v", Enumerable.Repeat((720, 102_401), 1).ToArray()));
        Assert.Equal(64, new ChapterLayout("v", [(720, 102_400)]).Tiles.Count);
        Assert.Throws<ChapterUnreadableException>(() => new ChapterLayout("v", Enumerable.Repeat((720, 100_000), 70).ToArray()));
        Assert.Throws<ChapterUnreadableException>(() => new ChapterLayout("v", Enumerable.Repeat((720, 100), TileLayout.MaxTilesPerChapter + 1).ToArray()));
    }

    [Fact]
    public async Task ADamagedEntryIsUnreadableAndRememberedForItsVersion()
    {
        // An entry that runs past the end of the file, as in a cut-off copy: refused when the layout is read.
        var path = Path.Combine(_directory, "truncated.cbz");
        TestImages.Cbz(path, ("001.jpg", TestImages.NoisyPage(720, 3000)), ("002.jpg", TestImages.Page(720, 1000)));
        TestImages.TruncateFirstEntry(path);
        using (var archive = ChapterArchive.Open(path))
            Assert.Throws<ChapterUnreadableException>(() => archive.ReadPage(0));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var once = await Assert.ThrowsAsync<ChapterUnreadableException>(() => service.LayoutAsync(item, path, CancellationToken.None));
        Assert.Same(once, await Assert.ThrowsAsync<ChapterUnreadableException>(() => service.LayoutAsync(item, path, CancellationToken.None)));

        // A deflated page damaged past the part the layout reads: it fails when rendered, and only once.
        var broken = Path.Combine(_directory, "broken-page.cbz");
        var page = TestImages.NoisyPage(720, 3000);
        Assert.True(page.Length > 600_000);
        TestImages.Cbz(broken, System.IO.Compression.CompressionLevel.Optimal, ("001.jpg", page), ("002.jpg", TestImages.Page(720, 1000)));
        TestImages.DamageFirstEntryTail(broken);
        var other = Guid.NewGuid();
        var layout = await service.LayoutAsync(other, broken, CancellationToken.None);
        var failed = await Assert.ThrowsAsync<ChapterUnreadableException>(() => service.TileAsync(other, broken, layout.Version, 0, CancellationToken.None));
        Assert.Same(failed, await Assert.ThrowsAsync<ChapterUnreadableException>(() => service.TileAsync(other, broken, layout.Version, 1, CancellationToken.None)));
        // The other page is fine.
        await (await service.TileAsync(other, broken, layout.Version, layout.FirstTile(1), CancellationToken.None))!.Value.Stream.DisposeAsync();
    }

    [Fact]
    public async Task FactsCountPagesFromTheDirectoryAndFollowTheFile()
    {
        var path = Chapter("facts.cbz", (720, 1000), (720, 1000), (720, 1000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var facts = service.Facts(item, path)!;
        Assert.Equal(new ChapterFacts(ChapterArchive.Version(path), 3), facts);
        // Nothing was rendered or written to count them.
        Assert.Empty(service.Cache.Versions(item));
        Assert.Equal(facts.Version, (await service.LayoutAsync(item, path, CancellationToken.None)).Version);

        TestImages.Cbz(path, ("001.jpg", TestImages.Page(720, 1000)));
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddMinutes(5));
        var replaced = service.Facts(item, path)!;
        Assert.NotEqual(facts.Version, replaced.Version);
        Assert.Equal(1, replaced.Pages);

        File.WriteAllText(path, "not a zip");
        Assert.Null(service.Facts(item, path)!.Pages);
        File.Delete(path);
        Assert.Null(service.Facts(item, path));
    }

    [Fact]
    public async Task PageCountsSurviveARestart()
    {
        var path = Chapter("counted.cbz", (720, 1000), (720, 1000));
        var opened = Chapter("opened.cbz", (720, 1000));
        var (item, other) = (Guid.NewGuid(), Guid.NewGuid());
        var cache = NewCache(100_000_000);
        using (var service = new TileService(cache, 1, NullLogger.Instance))
        {
            Assert.Equal(2, service.Facts(item, path)!.Pages);
            await service.LayoutAsync(other, opened, CancellationToken.None); // a new chapter rendered ahead is counted too
        }

        // The same size and time but no longer a chapter: only a count kept from before can answer.
        foreach (var file in new[] { path, opened })
        {
            var modified = File.GetLastWriteTimeUtc(file);
            File.WriteAllBytes(file, new byte[new FileInfo(file).Length]);
            File.SetLastWriteTimeUtc(file, modified);
        }
        File.AppendAllText(Path.Combine(cache.Root, "page-counts.txt"), $"{TileCache.Name(item, ChapterArchive.Version(path))} 9"); // cut short by a crash
        using var restarted = new TileService(cache, 1, NullLogger.Instance);
        Assert.Equal(2, restarted.Facts(item, path)!.Pages);
        Assert.Equal(1, restarted.Facts(other, opened)!.Pages);
    }

    [Fact]
    public async Task AnOpenTileSurvivesEviction()
    {
        var path = Chapter("evicted.cbz", (720, 1000));
        using var service = new TileService(NewCache(100_000_000), 1, NullLogger.Instance);
        var item = Guid.NewGuid();
        var tile = (await service.TileAsync(item, path, null, 0, CancellationToken.None))!.Value;
        service.Cache.Invalidate(item);
        Assert.Empty(service.Cache.Versions(item));
        var bytes = new byte[tile.Stream.Length];
        await tile.Stream.ReadExactlyAsync(bytes);
        await tile.Stream.DisposeAsync();
        using var bitmap = TestImages.Decode(bytes);
        Assert.Equal(720, bitmap.Width);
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
