using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>
/// What the Continue Watching rule leaves out of one user's row, for Jellyfin's Resume routes and Home's Continue
/// alike. The three-minute guard is for cold starts only: an entry still pending (<see cref="PlaybackTracker"/>) is
/// left out, unless it is an episode of a show the user is already watching, which joins at once.
/// </summary>
public sealed class ContinueRule
{
    /// <summary>How long an answer is kept at most; a change to the user's data forgets it sooner.</summary>
    public static readonly TimeSpan Remembered = TimeSpan.FromMinutes(10);

    private readonly PlaybackTracker _tracker;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ILogger<ContinueRule> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(Guid User, Guid Item, Guid Show), (DateTimeOffset At, bool Watching)> _known = new();

    public ContinueRule(PlaybackTracker tracker, ILibraryManager library, IUserManager users, IUserDataManager userData,
        ILogger<ContinueRule> logger, TimeProvider? clock = null)
    {
        _tracker = tracker;
        _library = library;
        _users = users;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        // Played state and progress (which qualifies entries) pass through user data.
        userData.UserDataSaved += (_, saved) => Forget(saved.UserId);
    }

    /// <summary>
    /// The items of <paramref name="rows"/> (an item and, for an episode, its show) to leave out of
    /// <paramref name="userId"/>'s row. Only a pending episode can need a lookup: at most two id-only queries of one
    /// result for its show, remembered until the user's data changes. Any failure leaves nothing out.
    /// </summary>
    public IReadOnlySet<Guid> Hidden(Guid userId, IReadOnlyList<(Guid Item, Guid? Series)> rows)
    {
        try
        {
            User? user = null;
            IReadOnlyList<Guid>? qualified = null;
            return Hidden(rows, item => _tracker.ShouldHide(userId, item), (item, show) =>
            {
                var key = (userId, item, show);
                var now = _clock.GetUtcNow();
                if (_known.TryGetValue(key, out var known) && now - known.At < Remembered) return known.Watching;
                user ??= _users.GetUserById(userId);
                if (user is null) return false;
                qualified ??= _tracker.Qualified(userId);
                var ids = qualified.ToArray();
                var watching = Exists(user, show, item, query => query.IsPlayed = true)
                    || (ids.Length > 0 && Exists(user, show, item, query => query.ItemIds = ids));
                _known[key] = (now, watching);
                return watching;
            });
        }
        catch (Exception error)
        {
            _logger.LogWarning("Continue Watching could not look up the shows being watched ({ErrorType}); nothing is left out.", error.GetType().Name);
            return new HashSet<Guid>();
        }
    }

    /// <summary>
    /// The shows among <paramref name="shows"/> the user only tried: an episode is still pending, and none was played
    /// or qualified. Next Up offers such a show's first episode, whichever was tried, so it is left out as well.
    /// Any failure leaves nothing out.
    /// </summary>
    public IReadOnlySet<Guid> HeldShows(Guid userId, IEnumerable<Guid> shows)
    {
        try
        {
            var pending = _tracker.Pending(userId).ToArray();
            if (pending.Length == 0) return new HashSet<Guid>();
            var asked = shows.ToHashSet();
            if (asked.Count == 0 || _users.GetUserById(userId) is not { } user) return new HashSet<Guid>();
            var qualified = _tracker.Qualified(userId).ToArray();
            return _library.GetItemList(new InternalItemsQuery(user)
                {
                    IncludeItemTypes = [BaseItemKind.Episode],
                    ItemIds = pending,
                    Recursive = true,
                    DtoOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false },
                })
                .OfType<Episode>().Select(episode => episode.SeriesId).Distinct()
                .Where(show => asked.Contains(show)
                    && !Exists(user, show, null, query => query.IsPlayed = true)
                    && !(qualified.Length > 0 && Exists(user, show, null, query => query.ItemIds = qualified)))
                .ToHashSet();
        }
        catch (Exception error)
        {
            _logger.LogWarning("Continue Watching could not look up the shows only tried ({ErrorType}); nothing is left out.", error.GetType().Name);
            return new HashSet<Guid>();
        }
    }

    /// <summary>
    /// Whether the user is watching <paramref name="show"/>: an episode of it is played or qualified. Where the rule
    /// is off nothing qualifies, so an unfinished episode counts instead.
    /// </summary>
    public bool Watching(User user, Guid show, bool ruleEnabled)
    {
        if (Exists(user, show, null, query => query.IsPlayed = true)) return true;
        if (!ruleEnabled) return Exists(user, show, null, query => query.IsResumable = true);
        var qualified = _tracker.Qualified(user.Id).ToArray();
        return qualified.Length > 0 && Exists(user, show, null, query => query.ItemIds = qualified);
    }

    /// <summary>
    /// The rule itself. An item <paramref name="pending"/> is left out unless it is an episode of a show the user is
    /// already watching: one with another episode shown in the same row, or, by <paramref name="watching"/>, another
    /// episode played or qualified for the user.
    /// </summary>
    public static IReadOnlySet<Guid> Hidden(
        IReadOnlyList<(Guid Item, Guid? Series)> rows,
        Func<Guid, bool> pending,
        Func<Guid, Guid, bool> watching)
    {
        var waiting = rows.Where(row => pending(row.Item)).ToArray();
        if (waiting.Length == 0) return new HashSet<Guid>();
        var waitingIds = waiting.Select(row => row.Item).ToHashSet();
        var shown = rows.Where(row => !waitingIds.Contains(row.Item)).Select(row => row.Series).OfType<Guid>().ToHashSet();
        return waiting
            .Where(row => row.Series is not { } show || show == Guid.Empty || !(shown.Contains(show) || watching(row.Item, show)))
            .Select(row => row.Item)
            .ToHashSet();
    }

    private void Forget(Guid user)
    {
        foreach (var key in _known.Keys)
            if (key.User == user) _known.TryRemove(key, out _);
    }

    /// <summary>Whether the user has an episode of <paramref name="show"/> (other than <paramref name="item"/>, when given) that <paramref name="narrow"/> keeps.</summary>
    private bool Exists(User user, Guid show, Guid? item, Action<InternalItemsQuery> narrow)
    {
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = [show],
            ExcludeItemIds = item is { } other ? [other] : [],
            Recursive = true,
            IsVirtualItem = false,
            Limit = 1,
        };
        narrow(query);
        return _library.GetItemIds(query).Count > 0;
    }
}
