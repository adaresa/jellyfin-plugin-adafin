using System.Globalization;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Notifications;

/// <summary>Reads the notification switches per call, so the dashboard takes effect without a restart.</summary>
public sealed class NotificationSwitch(Func<bool> enabled, Func<bool> requests)
{
    public bool Enabled => enabled();

    /// <summary>Whether the server has a request service, so requests are worth a choice.</summary>
    public bool Requests => enabled() && requests();
}

/// <summary>A request's outcome, as a request service reports it.</summary>
public sealed record RequestReport(string Outcome, Guid UserId, string Title, string? MediaType, Guid? Item);

/// <summary>
/// Gathers what is new and tells people. Library events only note an item's id, so scans never wait. A single worker
/// then lets the library settle (metadata arrives after an item does, and seasons arrive an episode at a time), and
/// tells each person once per series. A series just told about waits an hour before it is told about again.
/// </summary>
public sealed class NotificationService : IHostedService, IDisposable
{
    /// <summary>The library has settled when nothing was added for this long…</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(3);
    /// <summary>…but nothing waits longer than this for a library that keeps growing.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(15);
    /// <summary>Between two messages about one series, so a season that trickles in isn't one message an episode.</summary>
    public static readonly TimeSpan Between = TimeSpan.FromHours(1);
    /// <summary>
    /// An item that comes back after it was removed or told about is not new: a better file replaced it, or its drive
    /// was away.
    /// </summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromDays(7);
    /// <summary>A request that is ready and the same title's arrival are one piece of news.</summary>
    public static readonly TimeSpan SameNews = TimeSpan.FromHours(6);
    private static readonly TimeSpan Pace = TimeSpan.FromSeconds(15);
    private const int MostWaiting = 5000;
    private const int MostRemembered = 50_000;
    private const int MostReports = 200;

    private readonly ILibraryManager _library;
    private readonly NotificationStore _store;
    private readonly NotificationAudience _audience;
    private readonly ExpoPush _push;
    private readonly NotificationSwitch _switches;
    private readonly ManhwaCatalog _catalog;
    private readonly TimeProvider _clock;
    private readonly ILogger<NotificationService> _logger;

    private readonly object _gate = new();
    private readonly HashSet<Guid> _waiting = [];
    private readonly Queue<RequestReport> _reports = new();
    private readonly Dictionary<string, DateTimeOffset> _known = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _firstAt;
    private DateTimeOffset _lastAt;

    // The worker's own.
    private readonly Dictionary<Guid, DateTimeOffset> _toldSeries = [];
    private readonly Dictionary<(Guid User, Guid Title), DateTimeOffset> _toldNew = [];
    private readonly Dictionary<(Guid User, Guid Title), DateTimeOffset> _toldReady = [];

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly CancellationTokenSource _stopping = new();
    private Task _worker = Task.CompletedTask;

    public NotificationService(ILibraryManager library, NotificationStore store, NotificationAudience audience, ExpoPush push,
        NotificationSwitch switches, ManhwaCatalog catalog, TimeProvider clock, ILogger<NotificationService> logger)
    {
        _library = library;
        _store = store;
        _audience = audience;
        _push = push;
        _switches = switches;
        _catalog = catalog;
        _clock = clock;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var (waiting, reports, known) = _store.Take();
        foreach (var report in reports) _reports.Enqueue(report);
        foreach (var (key, at) in known) _known[key] = at;
        foreach (var id in waiting) Wait(id);
        _library.ItemAdded += OnAdded;
        _library.ItemRemoved += OnRemoved;
        _worker = Task.Run(WorkAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnAdded;
        _library.ItemRemoved -= OnRemoved;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await _worker.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        Guid[] waiting;
        KeyValuePair<string, DateTimeOffset>[] known;
        RequestReport[] reports;
        lock (_gate) (waiting, reports, known) = (_waiting.ToArray(), _reports.ToArray(), _known.ToArray());
        if (waiting.Length + reports.Length + known.Length > 0) _store.Keep(waiting, reports, known);
    }

    public void Dispose()
    {
        _stopping.Dispose();
        _wake.Dispose();
    }

    internal void OnAdded(object? sender, ItemChangeEventArgs e)
    {
        if (_switches.Enabled && IsNews(e.Item)) Wait(e.Item.Id);
    }

    internal void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (!_switches.Enabled || !IsNews(e.Item)) return;
        lock (_gate)
        {
            // One still waiting was never told about, so its replacement is news.
            if (!_waiting.Remove(e.Item.Id)) Remember(Key(e.Item));
        }
    }

    /// <summary>Takes a request's outcome; the worker tells the person. False when too many are waiting already.</summary>
    public bool Report(RequestReport report)
    {
        lock (_gate)
        {
            if (_reports.Count >= MostReports) return false;
            _reports.Enqueue(report);
        }
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* already awake */ }
        return true;
    }

    /// <summary>A second file of a title (another quality) is an item of its own, but not a new title.</summary>
    private static bool IsNews(BaseItem? item) => item is not Video { PrimaryVersionId: not null } && IsTitle(item);

    private static bool IsTitle(BaseItem? item) =>
        item is { IsVirtualItem: false } and (Movie or Episode) || ManhwaCatalog.IsChapter(item);

    private void Wait(Guid item)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_waiting.Count == 0) _firstAt = now;
            _lastAt = now;
            if (_waiting.Count < MostWaiting) _waiting.Add(item);
        }
    }

    /// <summary>What makes two files the same title: not the id, which follows the file's path.</summary>
    private static string Key(BaseItem item) => item switch
    {
        Episode { ParentIndexNumber: { } season, IndexNumber: { } number } episode =>
            string.Create(CultureInfo.InvariantCulture, $"e|{episode.SeriesId:N}|{season}|{number}"),
        Movie movie => string.Create(CultureInfo.InvariantCulture, $"m|{movie.Name}|{movie.ProductionYear}"),
        _ => "p|" + item.Path,
    };

    private void Remember(string key)
    {
        if (_known.Count >= MostRemembered) _known.Clear();
        _known[key] = _clock.GetUtcNow();
    }

    private async Task WorkAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                await _wake.WaitAsync(Pace, _stopping.Token).ConfigureAwait(false);
                await TickAsync(_stopping.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // One bad round must not end notifications until the next restart.
                _logger.LogWarning(ex, "A round of phone notifications failed.");
            }
        }
    }

    /// <summary>One round: requests at once, new items once the library has settled, then receipts.</summary>
    internal async Task TickAsync(CancellationToken cancellationToken)
    {
        if (!_switches.Enabled || !_store.Healthy)
        {
            lock (_gate)
            {
                _waiting.Clear();
                _reports.Clear();
            }
            return;
        }
        Prune();
        await TellRequestsAsync(cancellationToken).ConfigureAwait(false);
        await TellNewsAsync(cancellationToken).ConfigureAwait(false);
        await _push.CheckReceiptsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task TellRequestsAsync(CancellationToken cancellationToken)
    {
        RequestReport[] reports;
        lock (_gate)
        {
            reports = _reports.ToArray();
            _reports.Clear();
        }
        if (reports.Length == 0) return;
        var phones = _store.Devices();
        var now = _clock.GetUtcNow();
        var messages = new List<(PushDevice, PushMessage)>();
        foreach (var report in reports)
        {
            if (!phones.Contains(report.UserId) || _audience.Active(report.UserId) is not { } user) continue;
            var choices = _store.Choices(user.Id);
            if (choices.IsPaused(now.UtcDateTime) || !choices.Wants(NotificationEvents.Requests)) continue;
            // A title the person cannot open (yet) is still told about, but opens nothing.
            var item = report.Item is { } id && _audience.Visible(id, user) is { } seen ? _audience.Title(seen) : (Guid?)null;
            if (NotificationText.Request(report.Outcome, report.Title, report.MediaType, item) is not { } message) continue;
            if (report.Outcome == "available" && (item ?? report.Item) is { } title)
            {
                if (Lately(_toldNew, user.Id, title, now)) continue;
                _toldReady[(user.Id, title)] = now;
            }
            messages.AddRange(phones[user.Id].Where(_audience.SignedIn).Select(device => (device, message)));
        }
        try
        {
            await _push.SendAsync(messages, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Nobody reports it twice, so it is told after the restart.
            lock (_gate)
                foreach (var report in reports) _reports.Enqueue(report);
            throw;
        }
    }

    private async Task TellNewsAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        Guid[] waiting;
        lock (_gate)
        {
            if (_waiting.Count == 0 || (now - _lastAt < Settle && now - _firstAt < LongestWait)) return;
            waiting = _waiting.ToArray();
        }

        // Read again now: an item is announced before Jellyfin has its name, number or show. Outside the lock, which
        // library events wait on.
        var found = waiting.Select(id => (Id: id, Item: _library.GetItemById(id)))
            .Select(entry => (entry.Id, entry.Item, Series: entry.Item is null ? null : SeriesOf(entry.Item))).ToArray();
        var due = new List<BaseItem>();
        var series = new HashSet<Guid>();
        lock (_gate)
        {
            foreach (var (id, item, group) in found)
            {
                if (group is { } known && _toldSeries.TryGetValue(known, out var told) && now - told < Between) continue; // later
                // Gone from the list: removed from the library since.
                if (!_waiting.Remove(id) || item is null || !IsNews(item)) continue;
                var key = Key(item);
                if (_known.ContainsKey(key)) continue;
                Remember(key);
                due.Add(item);
                if (group is { } fresh) series.Add(fresh);
            }
            // What stays only waits for its series, so the next arrival settles on its own time.
            _firstAt = now;
        }
        if (due.Count == 0) return;

        var messages = new List<(PushDevice, PushMessage)>();
        foreach (var phones in _store.Devices())
        {
            try
            {
                messages.AddRange(News(phones, due, now));
            }
            catch (Exception ex)
            {
                // The others still hear of it.
                _logger.LogWarning(ex, "One person's new items could not be looked up.");
            }
        }
        foreach (var told in series) _toldSeries[told] = now;
        try
        {
            await _push.SendAsync(messages, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Jellyfin stops while the push service is slow: told after the restart instead. A phone
            // that already got it hears twice, rather than the others not at all.
            lock (_gate)
            {
                foreach (var item in due)
                {
                    _known.Remove(Key(item));
                    _waiting.Add(item.Id);
                }
            }
            throw;
        }
    }

    private IEnumerable<(PushDevice, PushMessage)> News(IGrouping<Guid, PushDevice> phones, IReadOnlyCollection<BaseItem> due, DateTimeOffset now)
    {
        if (_audience.Active(phones.Key) is not { } user)
        {
            if (!_audience.Exists(phones.Key)) _store.Forget(phones.Key);
            return [];
        }
        var choices = _store.Choices(user.Id);
        if (choices.IsPaused(now.UtcDateTime)) return [];
        var signedIn = phones.Where(_audience.SignedIn).ToArray();
        if (signedIn.Length == 0) return [];
        var news = _audience.News(user, choices, due).Where(item => !Lately(_toldReady, user.Id, item.Group, now)).ToArray();
        foreach (var title in NotificationText.OnTheirOwn(news)) _toldNew[(user.Id, title)] = now;
        return NotificationText.For(news).SelectMany(message => signedIn.Select(device => (device, message))).ToArray();
    }

    private Guid? SeriesOf(BaseItem item) => item switch
    {
        Episode episode => episode.SeriesId,
        Movie => null,
        _ => _catalog.SeriesKey(item),
    };

    private static bool Lately(Dictionary<(Guid User, Guid Title), DateTimeOffset> told, Guid user, Guid title, DateTimeOffset now) =>
        told.TryGetValue((user, title), out var at) && now - at < SameNews;

    private void Prune()
    {
        var now = _clock.GetUtcNow();
        lock (_gate) Drop(_known, Remembered);
        Drop(_toldSeries, Between);
        Drop(_toldNew, SameNews);
        Drop(_toldReady, SameNews);

        void Drop<TKey>(Dictionary<TKey, DateTimeOffset> times, TimeSpan after) where TKey : notnull
        {
            foreach (var (key, at) in times)
                if (now - at >= after) times.Remove(key);
        }
    }
}
