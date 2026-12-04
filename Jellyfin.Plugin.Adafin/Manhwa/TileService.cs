using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>A tile request for a version that is no longer the chapter's file.</summary>
public sealed class StaleVersionException() : Exception("The chapter changed; fetch its pages again.");

/// <summary>
/// Layouts and tiles for chapters: served from <see cref="TileCache"/>, rendered on a miss, and rendered ahead in
/// the background when chapters are added. Renders are limited to a few at a time and decode one page each, so
/// memory stays bounded. Concurrent requests for the same page share one render.
/// </summary>
public sealed class TileService : IDisposable
{
    /// <summary>Layouts kept in memory; past this the memo starts over (each is a few kilobytes).</summary>
    private const int MaxRememberedLayouts = 2048;

    /// <summary>Rough size of q80 tiles per source pixel, to judge whether a chapter fits before rendering it ahead.</summary>
    public const double EstimatedBytesPerPixel = 0.3;

    private readonly TileCache _cache;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _renders;
    private readonly ConcurrentDictionary<Guid, ChapterLayout> _current = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _pageRenders = new(StringComparer.Ordinal);
    private readonly Channel<(Guid Item, string Path)> _queue = Channel.CreateUnbounded<(Guid, string)>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _queued = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _worker;

    public TileService(TileCache cache, int renderThreads, ILogger logger)
    {
        _cache = cache;
        _logger = logger;
        _renders = new SemaphoreSlim(Math.Clamp(renderThreads, 1, 8));
    }

    public TileCache Cache => _cache;

    /// <summary>The chapter's layout for its file as it is now. Stats the file; reads it only on a miss.</summary>
    public async Task<ChapterLayout> LayoutAsync(Guid item, string path, CancellationToken cancellationToken)
    {
        var version = await Task.Run(() => ChapterArchive.Version(path), cancellationToken).ConfigureAwait(false);
        if (_current.TryGetValue(item, out var known) && known.Version == version) return known;
        var layout = _cache.ReadLayout(item, version);
        if (layout is null)
        {
            layout = await Task.Run(() =>
            {
                using var archive = ChapterArchive.Open(path);
                return new ChapterLayout(version, archive.PageSizes());
            }, cancellationToken).ConfigureAwait(false);
            _cache.WriteLayout(item, layout);
        }
        // A replaced chapter's old tiles are never served again.
        _cache.Invalidate(item, keep: version);
        if (_current.Count >= MaxRememberedLayouts) _current.Clear();
        _current[item] = layout;
        return layout;
    }

    /// <summary>
    /// The tile's file, rendering its page first when needed. With <paramref name="version"/>, the tile of that
    /// version, or <see cref="StaleVersionException"/> when the file has changed since.
    /// </summary>
    public async Task<(ChapterLayout Layout, FileInfo File)?> TileAsync(Guid item, string path, string? version, int index, CancellationToken cancellationToken)
    {
        ChapterLayout layout;
        if (version is null) layout = await LayoutAsync(item, path, cancellationToken).ConfigureAwait(false);
        else if (_current.TryGetValue(item, out var known) && known.Version == version) layout = known;
        else
        {
            layout = await LayoutAsync(item, path, cancellationToken).ConfigureAwait(false);
            if (layout.Version != version) throw new StaleVersionException();
        }
        if (index < 0 || index >= layout.Tiles.Count) return null;
        if (_cache.Tile(item, layout.Version, index) is { } hit) return (layout, hit);
        await RenderPageAsync(item, path, layout, layout.Tiles[index].Page).WaitAsync(cancellationToken).ConfigureAwait(false);
        var file = _cache.Tile(item, layout.Version, index) ?? throw new IOException("The rendered tile is missing.");
        return (layout, file);
    }

    /// <summary>Renders one page's tiles, once however many callers ask at the same time.</summary>
    public Task RenderPageAsync(Guid item, string path, ChapterLayout layout, int page)
    {
        var key = TileCache.Name(item, layout.Version) + ":" + page;
        var render = _pageRenders.GetOrAdd(key, _ => new Lazy<Task>(() => RenderAsync(item, path, layout, page, key)));
        return render.Value;
    }

    private async Task RenderAsync(Guid item, string path, ChapterLayout layout, int page, string key)
    {
        try
        {
            await _renders.WaitAsync().ConfigureAwait(false);
            try
            {
                using var pin = _cache.Pin(item, layout.Version);
                await Task.Run(() =>
                {
                    if (ChapterArchive.Version(path) != layout.Version) throw new StaleVersionException();
                    byte[] bytes;
                    using (var archive = ChapterArchive.Open(path))
                    {
                        if (page >= archive.PageCount) throw new StaleVersionException();
                        bytes = archive.ReadPage(page);
                    }
                    var tiles = TileRenderer.Render(bytes);
                    var first = layout.FirstTile(page);
                    var expected = layout.Tiles.Skip(first).TakeWhile(tile => tile.Page == page).Count();
                    if (tiles.Count != expected) throw new ChapterUnreadableException($"Page {page} decoded to a different size than its header.");
                    for (var i = 0; i < tiles.Count; i++) _cache.WriteTile(item, layout.Version, first + i, tiles[i]);
                }).ConfigureAwait(false);
            }
            finally
            {
                _renders.Release();
            }
        }
        finally
        {
            _pageRenders.TryRemove(key, out _);
        }
    }

    /// <summary>Queues a chapter to be rendered ahead. Never blocks: library scans call this.</summary>
    public void Enqueue(Guid item, string path)
    {
        if (_queued.TryAdd(item, 0)) _queue.Writer.TryWrite((item, path));
    }

    /// <summary>Forgets a chapter that left the library, with its tiles.</summary>
    public void Remove(Guid item)
    {
        _current.TryRemove(item, out _);
        _cache.Invalidate(item);
    }

    /// <summary>Whether any version of the chapter has tiles on disk.</summary>
    public bool IsCached(Guid item) => _cache.Versions(item).Any();

    public int QueueLength => _queued.Count;

    /// <summary>Starts the background worker that renders queued chapters, one page at a time.</summary>
    public void Start(Func<bool> enabled)
    {
        _worker ??= Task.Run(() => WorkAsync(enabled, _stopping.Token));
    }

    private async Task WorkAsync(Func<bool> enabled, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var (item, path) in _queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                _queued.TryRemove(item, out _);
                if (!enabled()) continue;
                try
                {
                    await PreRenderAsync(item, path, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not render chapter {Item} ahead", item);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Renders every missing tile of a chapter, if the chapter fits in the cache's free room. Rendering ahead never
    /// evicts what readers fetched: when the cache is full, chapters are rendered on first read instead.
    /// </summary>
    public async Task<bool> PreRenderAsync(Guid item, string path, CancellationToken cancellationToken)
    {
        var layout = await LayoutAsync(item, path, cancellationToken).ConfigureAwait(false);
        var have = _cache.TileCount(item, layout.Version);
        if (have >= layout.Tiles.Count) return true;
        var pixels = layout.Tiles.Sum(tile => (long)tile.Width * tile.Height);
        if (!_cache.HasRoomFor((long)(pixels * EstimatedBytesPerPixel))) return false;
        for (var page = 0; page < layout.Pages.Count; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = layout.FirstTile(page);
            if (_cache.Tile(item, layout.Version, first) is not null) continue;
            await RenderPageAsync(item, path, layout, page).ConfigureAwait(false);
        }
        return true;
    }

    public void Dispose()
    {
        _stopping.Cancel();
        _queue.Writer.TryComplete();
        try { _worker?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _stopping.Dispose();
        _renders.Dispose();
    }
}
