using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.Adafin.Manhwa;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Notifications;

/// <summary>A phone that takes notifications: the one person signed in on it, and what its app can show.</summary>
public sealed record PushDevice(
    [property: JsonPropertyName("deviceId")] string DeviceId,
    [property: JsonPropertyName("token")] string Token,
    [property: JsonPropertyName("userId")] Guid UserId,
    [property: JsonPropertyName("channels")] int Channels,
    [property: JsonPropertyName("categories")] int Categories,
    [property: JsonPropertyName("registeredAt")] DateTime RegisteredAt);

/// <summary>One person's choices. Events they never touched are absent and follow <see cref="NotificationEvents"/>.</summary>
public sealed record NotificationChoices
{
    [JsonPropertyName("events")] public Dictionary<string, bool> Events { get; init; } = [];
    [JsonPropertyName("mutedLibraries")] public IReadOnlyList<Guid> MutedLibraries { get; init; } = [];
    [JsonPropertyName("favorites")] public bool Favorites { get; init; } = true;
    [JsonPropertyName("started")] public bool Started { get; init; } = true;
    [JsonPropertyName("paused")] public bool Paused { get; init; }
    /// <summary>When a pause ends; null while <see cref="Paused"/> means until it is turned off.</summary>
    [JsonPropertyName("pausedUntil")] public DateTime? PausedUntil { get; init; }
    [JsonPropertyName("mutedSeries")] public IReadOnlyList<Guid> MutedSeries { get; init; } = [];

    public bool Wants(string key) => Events.TryGetValue(key, out var on) ? on : NotificationEvents.OnByDefault(key);

    public bool IsPaused(DateTime now) => Paused && (PausedUntil is not { } until || until > now);
}

/// <summary>The kinds of notification, by the keys and families the app knows.</summary>
public static class NotificationEvents
{
    /// <summary>Every new movie and episode. Followed shows arrive without it.</summary>
    public const string ItemAdded = "itemAdded";
    public const string ChapterAdded = "chapterAdded";
    public const string Requests = "seerrRequests";

    public const string NewContentFamily = "new-content";
    public const string RequestsFamily = "requests";

    public static readonly IReadOnlySet<string> Known = new HashSet<string> { ItemAdded, ChapterAdded, Requests };

    public static bool OnByDefault(string key) => key is ChapterAdded or Requests;
}

/// <summary>
/// Phones, people's choices and what waits to be told, in one JSON file in Jellyfin's data folder
/// (<c>data/adafin/notifications.json</c>). It holds push tokens, so only Jellyfin's account may read it. Unreadable
/// state leaves the file for inspection: nothing is stored and nobody is notified until a restart.
/// </summary>
public sealed class NotificationStore
{
    public const int DevicesPerUser = 20;
    public const int MutedLimit = 1000;

    private sealed record State
    {
        [JsonPropertyName("devices")] public List<PushDevice> Devices { get; init; } = [];
        [JsonPropertyName("users")] public Dictionary<string, NotificationChoices> Users { get; init; } = [];
        /// <summary>Items added but not told yet when Jellyfin stopped.</summary>
        [JsonPropertyName("waiting")] public List<Guid> Waiting { get; set; } = [];
        /// <summary>Request outcomes not told yet when Jellyfin stopped.</summary>
        [JsonPropertyName("reports")] public List<RequestReport> Reports { get; set; } = [];
        /// <summary>What had been told about or removed when Jellyfin stopped, and when.</summary>
        [JsonPropertyName("known")] public Dictionary<string, DateTimeOffset> Known { get; set; } = [];

        /// <summary>A null where the app never writes one: the file was damaged or edited.</summary>
        [JsonIgnore]
        public bool Broken => Devices is null || Users is null || Waiting is null || Known is null || Reports is null
            || Reports.Any(report => report is not { Outcome: not null, Title: not null })
            || Devices.Any(device => device is not { DeviceId: not null, Token: not null })
            || Users.Values.Any(choices => choices is not { Events: not null, MutedLibraries: not null, MutedSeries: not null });
    }

    private readonly object _gate = new();
    private readonly string _path;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly State _state = new();

    public NotificationStore(string path, TimeProvider clock, ILogger logger)
    {
        _path = path;
        _clock = clock;
        _logger = logger;
        try
        {
            if (File.Exists(path))
                _state = JsonSerializer.Deserialize<State>(File.ReadAllText(path)) is { Broken: false } state
                    ? state : throw new InvalidDataException("The notification state is damaged.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
        {
            Healthy = false;
            _logger.LogWarning("Notification settings could not be read ({ErrorType}); nobody is notified until restart.", ex.GetType().Name);
        }
    }

    public bool Healthy { get; } = true;

    /// <summary>The phones, by the person signed in on them.</summary>
    public ILookup<Guid, PushDevice> Devices()
    {
        lock (_gate) return _state.Devices.ToArray().ToLookup(device => device.UserId);
    }

    /// <summary>Takes a phone's registration, in place of any earlier one of that phone or token.</summary>
    public bool Register(string deviceId, string token, Guid userId, int channels, int categories)
    {
        lock (_gate)
        {
            if (!Healthy) return false;
            _state.Devices.RemoveAll(device => device.DeviceId == deviceId || device.Token == token);
            var own = _state.Devices.Where(device => device.UserId == userId).OrderByDescending(device => device.RegisteredAt).Skip(DevicesPerUser - 1).ToHashSet();
            _state.Devices.RemoveAll(own.Contains);
            _state.Devices.Add(new PushDevice(deviceId, token, userId, channels, categories, _clock.GetUtcNow().UtcDateTime));
            return Save();
        }
    }

    /// <summary>Forgets a phone of <paramref name="userId"/>. False when it was not theirs or not known.</summary>
    public bool Unregister(string deviceId, Guid userId)
    {
        lock (_gate) return _state.Devices.RemoveAll(device => device.DeviceId == deviceId && device.UserId == userId) > 0 && Save();
    }

    /// <summary>Forgets a token the push service no longer delivers to.</summary>
    public void Forget(string token)
    {
        lock (_gate)
            if (_state.Devices.RemoveAll(device => device.Token == token) > 0) Save();
    }

    /// <summary>Forgets a deleted person.</summary>
    public void Forget(Guid userId)
    {
        lock (_gate)
        {
            var known = _state.Devices.RemoveAll(device => device.UserId == userId) > 0;
            if (_state.Users.Remove(ManhwaDocuments.Id(userId)) || known) Save();
        }
    }

    public NotificationChoices Choices(Guid userId)
    {
        lock (_gate) return _state.Users.GetValueOrDefault(ManhwaDocuments.Id(userId)) ?? new NotificationChoices();
    }

    /// <summary>Changes one person's choices. False when they could not be kept.</summary>
    public bool Change(Guid userId, Func<NotificationChoices, NotificationChoices> change)
    {
        lock (_gate)
        {
            if (!Healthy) return false;
            var key = ManhwaDocuments.Id(userId);
            var before = _state.Users.GetValueOrDefault(key);
            _state.Users[key] = change(before ?? new NotificationChoices());
            if (Save()) return true;
            // The person is told it failed, so it must not have happened.
            if (before is null) _state.Users.Remove(key);
            else _state.Users[key] = before;
            return false;
        }
    }

    /// <summary>What <see cref="Keep"/> kept at the last stop, once.</summary>
    public (IReadOnlyList<Guid> Waiting, IReadOnlyList<RequestReport> Reports, IReadOnlyDictionary<string, DateTimeOffset> Known) Take()
    {
        lock (_gate)
        {
            var kept = (_state.Waiting, _state.Reports, _state.Known);
            if (kept.Waiting.Count == 0 && kept.Reports.Count == 0) return kept;
            _state.Waiting = [];
            _state.Reports = []; // Known stays: it is all there is after a crash.
            Save();
            return kept;
        }
    }

    /// <summary>Keeps, over a restart, the news not told yet and the titles that are no longer new.</summary>
    public void Keep(IEnumerable<Guid> waiting, IEnumerable<RequestReport> reports, IEnumerable<KeyValuePair<string, DateTimeOffset>> known)
    {
        lock (_gate)
        {
            if (!Healthy) return;
            _state.Waiting = waiting.ToList();
            _state.Reports = reports.ToList();
            _state.Known = new Dictionary<string, DateTimeOffset>(known);
            Save();
        }
    }

    private bool Save()
    {
        var temporary = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.Delete(temporary);
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(file, _state);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, _path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Notification settings could not be saved ({ErrorType}).", ex.GetType().Name);
            return false;
        }
    }
}
