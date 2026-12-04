using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>
/// Rendered tiles on local disk: one folder per chapter version (<c>{itemId}-{version}</c>) holding
/// <c>layout.json</c> and <c>{n}.jpg</c>. The total is kept under a size bound by removing the chapters read
/// least recently, whole. Survives restarts: the folders are counted again at start, with their modification
/// time as the last access.
/// </summary>
public sealed class TileCache
{
    private const string LayoutFile = "layout.json";

    /// <summary>Eviction stops at this share of the bound, so it does not run on every write.</summary>
    private const double EvictTo = 0.9;

    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _pins = new(StringComparer.Ordinal);

    // The one version of each item that may be written, once an invalidation has named it ("" for none), so a
    // render still running for a replaced or removed chapter cannot bring its tiles back.
    private readonly ConcurrentDictionary<Guid, string> _live = new();
    private readonly Func<long> _maxBytes;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Lock _evictLock = new();
    private long _totalBytes;

    public TileCache(string root, Func<long> maxBytes, TimeProvider clock, ILogger logger)
    {
        Root = root;
        _maxBytes = maxBytes;
        _clock = clock;
        _logger = logger;
        Directory.CreateDirectory(root);
        foreach (var directory in new DirectoryInfo(root).EnumerateDirectories())
        {
            if (Parse(directory.Name) is null) continue;
            long bytes = 0;
            foreach (var file in directory.EnumerateFiles())
            {
                if (file.Extension == ".tmp") { TryDelete(file.FullName); continue; }
                bytes += file.Length;
            }
            _entries[directory.Name] = new Entry(bytes, directory.LastWriteTimeUtc.Ticks, directory.LastWriteTimeUtc.Ticks);
            _totalBytes += bytes;
        }
    }

    public string Root { get; }

    public long TotalBytes => Interlocked.Read(ref _totalBytes);

    public long MaxBytes => _maxBytes();

    /// <summary>Whether <paramref name="bytes"/> more fit without evicting anything.</summary>
    public bool HasRoomFor(long bytes) => TotalBytes + bytes <= MaxBytes;

    public static string Name(Guid item, string version) => item.ToString("N", CultureInfo.InvariantCulture) + "-" + version;

    /// <summary>The versions of an item's chapter held on disk.</summary>
    public IEnumerable<string> Versions(Guid item)
    {
        var prefix = item.ToString("N", CultureInfo.InvariantCulture) + "-";
        return _entries.Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).Select(name => name[prefix.Length..]);
    }

    public ChapterLayout? ReadLayout(Guid item, string version)
    {
        var path = Path.Combine(Root, Name(item, version), LayoutFile);
        try
        {
            using var stream = File.OpenRead(path);
            var stored = JsonSerializer.Deserialize<StoredLayout>(stream);
            if (stored?.Version != version || stored.Pages is not { Length: > 0 } pages
                || pages.Any(page => page is not { Length: 2 } || page[0] <= 0 || page[1] <= 0)) return null;
            Touch(Name(item, version));
            return new ChapterLayout(version, pages.Select(page => (page[0], page[1])).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ChapterUnreadableException)
        {
            return null;
        }
    }

    public void WriteLayout(Guid item, ChapterLayout layout)
    {
        var stored = new StoredLayout { Version = layout.Version, Pages = layout.Pages.Select(page => new[] { page.Width, page.Height }).ToArray() };
        Write(item, layout.Version, LayoutFile, JsonSerializer.SerializeToUtf8Bytes(stored));
    }

    /// <summary>The tile's file when it is on disk, counting as an access; otherwise null.</summary>
    public FileInfo? Tile(Guid item, string version, int index)
    {
        var name = Name(item, version);
        var file = new FileInfo(Path.Combine(Root, name, TileFile(index)));
        if (!file.Exists) return null;
        Touch(name);
        return file;
    }

    /// <summary>
    /// The tile opened for reading, counting as an access; null when it is not on disk. An open file is still
    /// readable after eviction removes it, so a response never loses its file halfway.
    /// </summary>
    public FileStream? OpenTile(Guid item, string version, int index)
    {
        var name = Name(item, version);
        try
        {
            var stream = new FileStream(Path.Combine(Root, name, TileFile(index)), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            Touch(name);
            return stream;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Whether the tile is on disk, without counting as an access.</summary>
    public bool HasTile(Guid item, string version, int index) => File.Exists(Path.Combine(Root, Name(item, version), TileFile(index)));

    public void WriteTile(Guid item, string version, int index, byte[] jpeg) => Write(item, version, TileFile(index), jpeg);

    /// <summary>Whether <paramref name="version"/> may still be written: no invalidation has named another.</summary>
    public bool IsLive(Guid item, string version) => !_live.TryGetValue(item, out var live) || live == version;

    /// <summary>How many of the version's tiles are on disk.</summary>
    public int TileCount(Guid item, string version)
    {
        var directory = Path.Combine(Root, Name(item, version));
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.jpg").Count() : 0;
    }

    /// <summary>Removes every version of the item except <paramref name="keep"/> (all when null).</summary>
    public void Invalidate(Guid item, string? keep = null)
    {
        _live[item] = keep ?? string.Empty;
        foreach (var version in Versions(item).ToArray())
            if (version != keep) Delete(Name(item, version));
    }

    /// <summary>Keeps a chapter version from eviction while it is being rendered.</summary>
    public IDisposable Pin(Guid item, string version)
    {
        var name = Name(item, version);
        _pins.AddOrUpdate(name, 1, (_, count) => count + 1);
        return new Unpin(() => _pins.AddOrUpdate(name, 0, (_, count) => count - 1));
    }

    /// <summary>Removes the chapters read least recently until the total is under the bound again.</summary>
    public void Evict()
    {
        var max = MaxBytes;
        if (TotalBytes <= max) return;
        lock (_evictLock)
        {
            var target = (long)(max * EvictTo);
            foreach (var (name, _) in _entries.OrderBy(pair => pair.Value.LastAccess).ToArray())
            {
                if (TotalBytes <= target) break;
                if (_pins.TryGetValue(name, out var pins) && pins > 0) continue;
                Delete(name);
            }
        }
    }

    private void Write(Guid item, string version, string file, byte[] bytes)
    {
        if (!IsLive(item, version)) return;
        var name = Name(item, version);
        var directory = Path.Combine(Root, name);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, file);
        var temporary = path + "." + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        var previous = new FileInfo(path) is { Exists: true } existing ? existing.Length : 0;
        File.Move(temporary, path, overwrite: true);
        var now = _clock.GetUtcNow().UtcTicks;
        _entries.AddOrUpdate(name, _ => new Entry(bytes.Length, now, now),
            (_, entry) => entry with { Bytes = entry.Bytes + bytes.Length - previous, LastAccess = now, Touched = now });
        Interlocked.Add(ref _totalBytes, bytes.Length - previous);
        // Invalidated while this was written: take it away again.
        if (!IsLive(item, version)) Delete(name);
        Evict();
    }

    private void Touch(string name)
    {
        var now = _clock.GetUtcNow().UtcTicks;
        if (!_entries.TryGetValue(name, out var entry)) return;
        var touch = now - entry.Touched >= TouchInterval.Ticks;
        _entries.TryUpdate(name, entry with { LastAccess = now, Touched = touch ? now : entry.Touched }, entry);
        if (!touch) return;
        // Kept on disk too, so the order survives a restart.
        try { Directory.SetLastWriteTimeUtc(Path.Combine(Root, name), new DateTime(now, DateTimeKind.Utc)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Delete(string name)
    {
        try
        {
            Directory.Delete(Path.Combine(Root, name), recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove cached tiles {Name}", name);
            return;
        }
        if (_entries.TryRemove(name, out var entry)) Interlocked.Add(ref _totalBytes, -entry.Bytes);
    }

    private static string TileFile(int index) => index.ToString(CultureInfo.InvariantCulture) + ".jpg";

    private static (Guid Item, string Version)? Parse(string name)
    {
        var dash = name.IndexOf('-', StringComparison.Ordinal);
        if (dash != 32 || !Guid.TryParseExact(name[..dash], "N", out var item) || name.Length == dash + 1) return null;
        return (item, name[(dash + 1)..]);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private sealed record Entry(long Bytes, long LastAccess, long Touched);

    private sealed class StoredLayout
    {
        public string? Version { get; set; }
        public int[][]? Pages { get; set; }
    }

    private sealed class Unpin(Action release) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) release();
        }
    }
}
