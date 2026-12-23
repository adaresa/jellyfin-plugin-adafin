using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Session;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.ContinueWatching;

public sealed class PlaybackTracker : IEventConsumer<PlaybackStartEventArgs>,
    IEventConsumer<PlaybackProgressEventArgs>, IEventConsumer<PlaybackStopEventArgs>, IEventConsumer<SessionEndedEventArgs>
{
    private readonly object _gate = new();
    private readonly QualificationStore _store;
    private readonly IUserDataManager _userData;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlaybackTracker> _logger;
    private readonly ContinueWatchingSwitch _switch;
    private readonly Dictionary<string, Attempt> _attempts = new();
    private bool _reportedFailure;
    private bool _trackingFailed;
    private sealed record Attempt(string Session, Guid DisplayedItem, string[] ItemKeys, PlaybackWindow Window);

    public PlaybackTracker(IApplicationPaths paths, IUserDataManager userData,
        TimeProvider clock, ILogger<PlaybackTracker> logger, ContinueWatchingSwitch enabled)
    {
        _store = new QualificationStore(StatePath(paths));
        _userData = userData;
        _clock = clock;
        _logger = logger;
        _switch = enabled;
    }

    /// <summary>Qualification flags live in Jellyfin's data folder, outside the versioned plugin folder.</summary>
    public static string StatePath(IApplicationPaths paths) =>
        Path.Combine(paths.DataPath, "adafin", "continue-watching.json");

    private double Now => _clock.GetTimestamp() / (double)_clock.TimestampFrequency;
    public bool ShouldHide(Guid user, Guid item)
    {
        lock (_gate)
        {
            ReportFailure();
            return !_trackingFailed && _store.Healthy && _store.Get(QualificationStore.Key(user, item)) == false;
        }
    }

    /// <summary>The items that qualified for <paramref name="user"/>; none while the state can't be trusted.</summary>
    public IReadOnlyList<Guid> Qualified(Guid user)
    {
        lock (_gate)
        {
            return _trackingFailed || !_store.Healthy ? [] : _store.Qualified(user);
        }
    }

    /// <summary>The items <paramref name="user"/> tried that have not qualified yet; none while the rule stands aside.</summary>
    public IReadOnlyList<Guid> Pending(Guid user)
    {
        lock (_gate)
        {
            return _trackingFailed || !_store.Healthy ? [] : _store.Pending(user);
        }
    }

    public Task OnEvent(PlaybackStartEventArgs e) => Guard(() =>
    {
        if (_trackingFailed || e.Item is not Movie and not Episode || e.Session is null) return;
        lock (_gate)
        {
            foreach (var user in e.Users)
            {
                var progressItem = ProgressItem(e);
                var itemKeys = new[] { e.Item.Id, progressItem.Id }.Distinct()
                    .Select(item => QualificationStore.Key(user.Id, item)).ToArray();
                // OnPlaybackStart updates play count, but preserves the previous
                // position. Unknown existing resumes are grandfathered in.
                var existing = _userData.GetResumeUserData(user, e.Item)?.UserData
                    ?? _userData.GetUserData(user, progressItem);
                var known = itemKeys.Select(_store.Get).Where(value => value.HasValue).ToArray();
                var sessionKey = SessionKey(e, user.Id);
                var sameAttempt = !string.IsNullOrEmpty(e.PlaySessionId) && _attempts.ContainsKey(sessionKey);
                // A completed or manually reset item is a fresh attempt. A
                // duplicate start for the current stream preserves its timer.
                var eligible = !sameAttempt && existing is { PlaybackPositionTicks: <= 0 } ? false
                    : known.Length > 0 ? known.Any(value => value == true)
                    : existing is { PlaybackPositionTicks: > 0, Played: false };
                foreach (var key in itemKeys) _store.Set(key, eligible);
                // Repeated starts for a stream renegotiation must not reset time.
                if (!sameAttempt)
                    _attempts[sessionKey] = new(e.Session.Id, e.Item.Id, itemKeys, new PlaybackWindow(Now, e.PlaybackPositionTicks, e.IsPaused));
            }
        }
    });

    public Task OnEvent(PlaybackProgressEventArgs e) => Guard(() =>
    {
        if (e.IsAutomated) return; // Jellyfin extrapolates these even without client evidence.
        Observe(e, stopped: false);
    });

    public Task OnEvent(PlaybackStopEventArgs e) => Guard(() => Observe(e, stopped: true));

    public Task OnEvent(SessionEndedEventArgs e) => Guard(() =>
    {
        lock (_gate)
        {
            foreach (var key in _attempts.Where(pair => pair.Value.Session == e.Argument.Id).Select(pair => pair.Key).ToArray())
                _attempts.Remove(key);
        }
    });

    private void Observe(PlaybackProgressEventArgs e, bool stopped)
    {
        if (_trackingFailed || e.Item is not Movie and not Episode || e.Session is null) return;
        lock (_gate)
        {
            foreach (var user in e.Users)
            {
                var sessionKey = SessionKey(e, user.Id);
                // Recovery after a restart: start measuring at the first genuine
                // check-in. Unknown items stay visible; known pending items can
                // still qualify without having to stop and restart the player.
                if (!_attempts.TryGetValue(sessionKey, out var attempt) || attempt.DisplayedItem != e.Item.Id)
                {
                    if (!stopped)
                    {
                        var itemKeys = new[] { e.Item.Id, ProgressItem(e).Id }.Distinct()
                            .Select(item => QualificationStore.Key(user.Id, item)).ToArray();
                        _attempts[sessionKey] = new(e.Session.Id, e.Item.Id, itemKeys, new PlaybackWindow(Now, e.PlaybackPositionTicks, e.IsPaused));
                    }
                    continue;
                }
                if (attempt.Window.Observe(Now, e.PlaybackPositionTicks, stopped ? null : e.IsPaused))
                {
                    if (attempt.ItemKeys.Any(key => _store.Get(key) != true))
                        _logger.LogInformation("Continue Watching admitted an entry after {Seconds:F1} observed playback seconds.", attempt.Window.WatchedSeconds);
                    foreach (var key in attempt.ItemKeys) _store.Set(key, true);
                }
                if (stopped) _attempts.Remove(sessionKey);
            }
        }
    }

    // Browser tabs share a server session/device. Their paused heartbeats must
    // not reset a different tab's active timer. Legacy clients without a stream
    // ID fall back to one attempt per user/session/item and reset on each start.
    private static string SessionKey(PlaybackProgressEventArgs e, Guid user) =>
        $"{user:N}/{e.Session.Id}/{e.Item.Id:N}/{e.PlaySessionId ?? string.Empty}";

    private static BaseItem ProgressItem(PlaybackProgressEventArgs e)
    {
        // Mirror Jellyfin's progress-item resolution. Resume results may return
        // the selected alternate version rather than the displayed primary ID.
        if (e.Item is Video video && Guid.TryParse(e.MediaSourceId, out var id) && id != video.Id)
            return video.GetAlternateVersion(id) ?? video;
        return e.Item;
    }

    private Task Guard(Action action)
    {
        if (!_switch.Enabled) return Task.CompletedTask;
        try { action(); }
        catch (Exception ex)
        {
            lock (_gate) _trackingFailed = true;
            // Log the type only: never request bodies or client authentication.
            _logger.LogWarning("Continue Watching tracking failed ({ErrorType}); playback was left untouched.", ex.GetType().Name);
        }
        lock (_gate) ReportFailure();
        return Task.CompletedTask;
    }

    private void ReportFailure()
    {
        if (_store.Healthy || _reportedFailure) return;
        _reportedFailure = true;
        _logger.LogWarning("Continue Watching qualification storage is unavailable; resume entries will pass through until restart.");
    }
}
