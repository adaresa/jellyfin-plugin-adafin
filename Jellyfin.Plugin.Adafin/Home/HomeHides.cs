using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Adafin.Manhwa;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Home;

/// <summary>A title taken out of Continue: the app's record of it, with when the server took it.</summary>
public sealed record ContinueHide(
    [property: JsonPropertyName("titleKey")] string TitleKey,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("activityAt")] DateTime? ActivityAt,
    [property: JsonPropertyName("hiddenAt")] DateTime HiddenAt)
{
    /// <summary>
    /// Whether this hide still covers <paramref name="entry"/>, by the app's rule: new activity on the title ends
    /// it. Without an activity time then, the moment of the hide stands in; an entry with no activity time stays
    /// hidden while it shows the same unit.
    /// </summary>
    public bool Covers(HomeEntry entry)
    {
        if (!string.Equals(TitleKey, entry.TitleKey, StringComparison.Ordinal)) return false;
        if (entry.ActivityAt is not { } at) return ActivityAt is not null || Unit(Key) == Unit(entry.Key);
        return at <= (ActivityAt ?? HiddenAt);
    }

    // The app's keys for one unit differ by row ("jellyfin:continue:<id>" from a server feed, "jellyfin:<id>" from
    // its own merge).
    private static string Unit(string key) => key.Replace(":continue:", ":", StringComparison.Ordinal);
}

/// <summary>
/// Hides per user, shared by every device. One small JSON file in Jellyfin's data folder
/// (<c>data/adafin/home-hides.json</c>), outside the versioned plugin folder; each user keeps the newest
/// <see cref="Limit"/>. Unreadable state fails open: nothing is hidden and the file is left for inspection.
/// </summary>
public sealed partial class HomeHides
{
    public const int Limit = 200;
    public const int MaxKeyLength = 200;

    private readonly object _gate = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private Dictionary<string, List<ContinueHide>> _hides = new();
    private bool _healthy = true;

    public HomeHides(string path, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _clock = clock;
        _logger = logger;
        try
        {
            if (File.Exists(path))
                _hides = JsonSerializer.Deserialize<Dictionary<string, List<ContinueHide>>>(File.ReadAllText(path))
                    ?? throw new InvalidDataException("Home hides are empty.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            _hides = new();
            _healthy = false;
            _logger.LogWarning("Home hides could not be read ({ErrorType}); nothing is hidden until restart.", ex.GetType().Name);
        }
    }

    /// <summary>A title key the app sends: <c>jellyfin:&lt;id&gt;</c> or <c>manhwa:&lt;id&gt;</c>, normalized; otherwise null.</summary>
    public static string? TitleKey(string? value)
    {
        if (value is null || TitleKeyPattern().Match(value.Trim()) is not { Success: true } match) return null;
        return Guid.TryParse(match.Groups[2].Value, out var id) ? match.Groups[1].Value + ":" + ManhwaDocuments.Id(id) : null;
    }

    [GeneratedRegex("^(jellyfin|manhwa):([0-9A-Fa-f-]{32,36})$")]
    private static partial Regex TitleKeyPattern();

    public IReadOnlyList<ContinueHide> List(Guid user)
    {
        lock (_gate) return _hides.TryGetValue(ManhwaDocuments.Id(user), out var list) ? list.ToArray() : [];
    }

    /// <summary>Hides a title; hiding it again replaces its record. False when the state could not be read at start.</summary>
    public bool Hide(Guid user, string titleKey, string key, DateTime? activityAt)
    {
        lock (_gate)
        {
            if (!_healthy) return false;
            var scope = ManhwaDocuments.Id(user);
            var list = _hides.TryGetValue(scope, out var known) ? known : [];
            list.RemoveAll(hide => hide.TitleKey == titleKey);
            list.Insert(0, new ContinueHide(titleKey, key, HomeMerge.Ms(activityAt), _clock.GetUtcNow().UtcDateTime));
            _hides[scope] = list.OrderByDescending(hide => hide.HiddenAt).Take(Limit).ToList();
            Save();
            return true;
        }
    }

    /// <summary>Puts a title back (an undo). False when it was not hidden.</summary>
    public bool Unhide(Guid user, string titleKey)
    {
        lock (_gate)
        {
            if (!_healthy || !_hides.TryGetValue(ManhwaDocuments.Id(user), out var list) || list.RemoveAll(hide => hide.TitleKey == titleKey) == 0)
                return false;
            if (list.Count == 0) _hides.Remove(ManhwaDocuments.Id(user));
            Save();
            return true;
        }
    }

    private void Save()
    {
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, _hides);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; a disk failure never breaks Home.
            _logger.LogWarning("Home hides could not be saved ({ErrorType}).", ex.GetType().Name);
        }
    }
}
