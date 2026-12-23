using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>A tile request for a version that is no longer the chapter's file.</summary>
public sealed class StaleVersionException() : Exception("The chapter changed; fetch its pages again.");

/// <summary>
/// Layouts and tiles for chapters: served from <see cref="TileCache"/>, rendered on a miss, and rendered ahead in
/// the background when chapters are added. Renders are limited to a few at a time and decode one page each, within
/// <see cref="TileRenderer.MaxDecodePixels"/>, so memory stays bounded. Concurrent requests for the same page share
/// one render, and a chapter or page found unreadable is remembered for its file version, not tried again.
/// </summary>
public sealed class TileService : IDisposable
{
    /// <summary>Pages rendered at once, at most: each can hold up to ~270 MB while it works.</summary>
    public const int MaxRenderThreads = 4;

    /// <summary>How long a chapter's file is trusted to be unchanged before a tile request looks at it again.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(10);

    /// <summary>Layouts (and failures) kept in memory; past this the memo starts over (each is a few kilobytes).</summary>
    private const int MaxRemembered = 2048;

    private const int MaxPageCounts = 100_000;

    /// <summary>Rough size of q80 tiles per source pixel, to judge whether a chapter fits before rendering it ahead.</summary>
    public const double EstimatedBytesPerPixel = 0.3;

    private readonly TileCache _cache;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _renders;
    private readonly ConcurrentDictionary<Guid, Known> _current = new();
    private readonly ConcurrentDictionary<string, ChapterUnreadableException> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _pageCounts = new(StringComparer.Ordinal);
    private readonly string _pageCountsFile;
    private readonly Lock _pageCountsLock = new();
    private readonly ConcurrentDictionary<string, Lazy<Task>> _pageRenders = new(StringComparer.Ordinal);
    private readonly Channel<(Guid Item, string Path)> _queue = Channel.CreateUnbounded<(Guid, string)>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<Guid, byte> _queued = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _worker;

    public TileService(TileCache cache, int renderThreads, ILogger logger, TimeProvider? clock = null)
    {
        _cache = cache;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _renders = new SemaphoreSlim(Math.Clamp(renderThreads, 1, MaxRenderThreads));
        _pageCountsFile = Path.Combine(cache.Root, "page-counts.txt");
        LoadPageCounts();
    }

    public TileCache Cache => _cache;

    /// <summary>The chapter's layout for its file as it is now. Stats the file; reads it only on a miss.</summary>
    /// <exception cref="ChapterUnreadableException">The file is not a readable chapter (remembered for this version).</exception>
    public async Task<ChapterLayout> LayoutAsync(Guid item, string path, CancellationToken cancellationToken)
    {
        var version = await Task.Run(() => ChapterArchive.Version(path), cancellationToken).ConfigureAwait(false);
        var now = _clock.GetTimestamp();
        if (_current.TryGetValue(item, out var known) && known.Layout.Version == version)
        {
            _current[item] = known with { CheckedAt = now };
            return known.Layout;
        }
        var failureKey = TileCache.Name(item, version) + ":layout";
        if (_failures.TryGetValue(failureKey, out var failed)) throw failed;
        // A replaced chapter's old tiles are never served again, and renders still running for them write nothing.
        _cache.Invalidate(item, keep: version);
        var layout = _cache.ReadLayout(item, version);
        if (layout is null)
        {
            try
            {
                layout = await Task.Run(() =>
                {
                    using var archive = ChapterArchive.Open(path);
                    return new ChapterLayout(version, archive.PageSizes());
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (ChapterUnreadableException ex)
            {
                Remember(failureKey, ex);
                throw;
            }
            _cache.WriteLayout(item, layout);
        }
        if (_current.Count >= MaxRemembered) _current.Clear();
        _current[item] = new Known(layout, now);
        CountPages(TileCache.Name(item, version), layout.Pages.Count);
        return layout;
    }

    /// <summary>
    /// The chapter file's version and page count: a stat, plus the archive's directory the first time a version is
    /// seen (no page is read or decoded), which is remembered on disk: opening every chapter of a long series takes
    /// seconds. Null when the file is missing; <c>Pages</c> is null when it is unreadable.
    /// </summary>
    public ChapterFacts? Facts(Guid item, string path)
    {
        string version;
        try
        {
            version = ChapterArchive.Version(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        if (_current.TryGetValue(item, out var known) && known.Layout.Version == version) return new(version, known.Layout.Pages.Count);
        var key = TileCache.Name(item, version);
        if (!_pageCounts.TryGetValue(key, out var count))
        {
            try
            {
                using var archive = ChapterArchive.Open(path);
                count = archive.PageCount;
            }
            catch (ChapterUnreadableException)
            {
                count = -1;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(version, null);
            }
            CountPages(key, count);
        }
        return new(version, count >= 0 ? count : null);
    }

    /// <summary>Remembers a chapter version's page count, on disk too unless it is unreadable (negative).</summary>
    private void CountPages(string key, int count)
    {
        if (_pageCounts.TryGetValue(key, out var known) && known == count) return;
        lock (_pageCountsLock)
        {
            try
            {
                // Each entry is a few dozen bytes; past the bound the memo starts over.
                if (_pageCounts.Count >= MaxPageCounts)
                {
                    _pageCounts.Clear();
                    File.Delete(_pageCountsFile);
                }
                _pageCounts[key] = count;
                if (count >= 0) File.AppendAllText(_pageCountsFile, string.Create(CultureInfo.InvariantCulture, $"{key} {count}\n"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save a chapter's page count");
            }
        }
    }

    /// <summary>Reads the saved page counts. A line cut short by a crash is skipped, and its chapter counted again.</summary>
    private void LoadPageCounts()
    {
        try
        {
            if (!File.Exists(_pageCountsFile)) return;
            var text = File.ReadAllText(_pageCountsFile);
            var lines = text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries);
            // Lines of replaced chapters stay behind, so a file past the bound starts over.
            if (lines.Length >= MaxPageCounts)
            {
                File.Delete(_pageCountsFile);
                return;
            }
            foreach (var line in lines)
                if (line.Split(' ') is [var key, var pages] && int.TryParse(pages, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                    _pageCounts[key] = count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the saved page counts");
        }
    }

    /// <summary>
    /// The tile, open for reading, rendering its page first when needed; null when <paramref name="index"/> is out
    /// of range. With <paramref name="version"/>, the tile of that version, or <see cref="StaleVersionException"/>
    /// when the chapter's file is no longer that version. The file is looked at again when it was last seen more
    /// than <see cref="FreshFor"/> ago, so a replaced chapter stops serving its old version within seconds.
    /// </summary>
    public async Task<(ChapterLayout Layout, FileStream Stream)?> TileAsync(Guid item, string path, string? version, int index, CancellationToken cancellationToken)
    {
        ChapterLayout layout;
        if (version is not null && _current.TryGetValue(item, out var known) && known.Layout.Version == version
            && _clock.GetElapsedTime(known.CheckedAt) < FreshFor)
        {
            layout = known.Layout;
        }
        else
        {
            layout = await LayoutAsync(item, path, cancellationToken).ConfigureAwait(false);
            if (version is not null && layout.Version != version) throw new StaleVersionException();
        }
        if (index < 0 || index >= layout.Tiles.Count) return null;
        // Pinned, eviction cannot take the tile between rendering and opening it; only a replacement can.
        using (_cache.Pin(item, layout.Version))
        {
            if (_cache.OpenTile(item, layout.Version, index) is { } hit) return (layout, hit);
            await RenderPageAsync(item, path, layout, layout.Tiles[index].Page).WaitAsync(cancellationToken).ConfigureAwait(false);
            var stream = _cache.OpenTile(item, layout.Version, index) ?? throw new StaleVersionException();
            return (layout, stream);
        }
    }

    /// <summary>Renders one page's tiles, once however many callers ask at the same time.</summary>
    public Task RenderPageAsync(Guid item, string path, ChapterLayout layout, int page)
    {
        var key = TileCache.Name(item, layout.Version) + ":" + page;
        if (_failures.TryGetValue(key, out var failed)) return Task.FromException(failed);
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
        catch (StaleVersionException)
        {
            // The file changed under this layout: the next request looks at it again.
            if (_current.TryGetValue(item, out var known) && known.Layout.Version == layout.Version) _current.TryRemove(item, out _);
            throw;
        }
        catch (ChapterUnreadableException ex)
        {
            Remember(key, ex);
            _logger.LogWarning(ex, "Page {Page} of chapter {Item} is unreadable", page, item);
            throw;
        }
        catch (FileNotFoundException)
        {
            _current.TryRemove(item, out _);
            throw;
        }
        finally
        {
            _pageRenders.TryRemove(key, out _);
        }
    }

    private void Remember(string key, ChapterUnreadableException failure)
    {
        if (_failures.Count >= MaxRemembered) _failures.Clear();
        _failures[key] = failure;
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
            if (_cache.HasTile(item, layout.Version, first)) continue;
            await RenderPageAsync(item, path, layout, page).ConfigureAwait(false);
        }
        return true;
    }

    private sealed record Known(ChapterLayout Layout, long CheckedAt);

    public void Dispose()
    {
        _stopping.Cancel();
        _queue.Writer.TryComplete();
        try { _worker?.Wait(TimeSpan.FromSeconds(5)); } catch (AggregateException) { }
        _stopping.Dispose();
        _renders.Dispose();
    }
}
