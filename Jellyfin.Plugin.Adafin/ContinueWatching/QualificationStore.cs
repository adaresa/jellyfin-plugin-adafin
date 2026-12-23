using System.Text.Json;

namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>Only qualification flags, never Jellyfin resume positions or watch state.</summary>
public sealed class QualificationStore
{
    private readonly string _path;
    private Dictionary<string, bool> _entries = new();
    public bool Healthy { get; private set; } = true;

    public QualificationStore(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
                _entries = JsonSerializer.Deserialize<Dictionary<string, bool>>(File.ReadAllText(path))
                    ?? throw new InvalidDataException("Qualification state is empty.");
            if (_entries.Keys.Any(key => !IsValidKey(key)))
                throw new InvalidDataException("Qualification state has invalid item identifiers.");
        }
        catch (Exception)
        {
            // Any unreadable state fails open: nothing is hidden and the file is left for inspection. The store is
            // built inside a global MVC filter's dependencies, so a throw here would fail every API request.
            _entries = new();
            Healthy = false;
        }
    }

    public static string Key(Guid user, Guid item) => $"{user:N}/{item:N}";
    private static bool IsValidKey(string key) => key.Split('/') is var parts && parts.Length == 2
        && Guid.TryParseExact(parts[0], "N", out _) && Guid.TryParseExact(parts[1], "N", out _);

    public bool? Get(string key) => _entries.TryGetValue(key, out var value) ? value : null;

    /// <summary>The items that qualified for <paramref name="user"/>.</summary>
    public IReadOnlyList<Guid> Qualified(Guid user) => Items(user, qualified: true);

    /// <summary>The items <paramref name="user"/> tried that have not qualified yet.</summary>
    public IReadOnlyList<Guid> Pending(Guid user) => Items(user, qualified: false);

    private Guid[] Items(Guid user, bool qualified)
    {
        var prefix = $"{user:N}/";
        return _entries.Where(entry => entry.Value == qualified && entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(entry => Guid.ParseExact(entry.Key[prefix.Length..], "N"))
            .ToArray();
    }

    public void Set(string key, bool value)
    {
        if (!Healthy || Get(key) == value) return;
        _entries[key] = value;
        Save();
    }

    public void Remove(string key)
    {
        if (Healthy && _entries.Remove(key)) Save();
    }

    private void Save()
    {
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, _entries);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A disk failure must never break playback or strand a resume point.
            Healthy = false;
        }
    }
}
