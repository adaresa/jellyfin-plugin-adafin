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
public sealed class ContinueRule(PlaybackTracker tracker, ILibraryManager library, IUserManager users, ILogger<ContinueRule> logger)
{
    /// <summary>
    /// The items of <paramref name="rows"/> (an item and, for an episode, its show) to leave out of
    /// <paramref name="userId"/>'s row. At most two library queries per call, and only when an episode is pending.
    /// Any failure leaves nothing out.
    /// </summary>
    public IReadOnlySet<Guid> Hidden(Guid userId, IReadOnlyList<(Guid Item, Guid? Series)> rows)
    {
        try
        {
            return Hidden(rows, item => tracker.ShouldHide(userId, item), series => users.GetUserById(userId) is { } user
                ? Watched(user, series)
                : []);
        }
        catch (Exception error)
        {
            logger.LogWarning("Continue Watching could not look up the shows being watched ({ErrorType}); nothing is left out.", error.GetType().Name);
            return new HashSet<Guid>();
        }
    }

    /// <summary>
    /// The rule itself. An item <paramref name="pending"/> is left out unless it is an episode of a show the user is
    /// already watching: one with another episode played or admitted, by <paramref name="watched"/> (the user's
    /// played or qualified episodes of the shows asked for) or by being shown in the same row.
    /// </summary>
    public static IReadOnlySet<Guid> Hidden(
        IReadOnlyList<(Guid Item, Guid? Series)> rows,
        Func<Guid, bool> pending,
        Func<IReadOnlyCollection<Guid>, IEnumerable<(Guid Episode, Guid Series)>> watched)
    {
        var waiting = rows.Where(row => pending(row.Item)).ToArray();
        if (waiting.Length == 0) return new HashSet<Guid>();
        var shows = waiting.Select(row => row.Series).OfType<Guid>().Where(series => series != Guid.Empty).ToHashSet();
        var episodes = new Dictionary<Guid, HashSet<Guid>>();
        void Add(Guid series, Guid episode)
        {
            if (!episodes.TryGetValue(series, out var known)) episodes[series] = known = new HashSet<Guid>();
            known.Add(episode);
        }
        if (shows.Count > 0)
        {
            var waitingIds = waiting.Select(row => row.Item).ToHashSet();
            foreach (var row in rows)
                if (row.Series is { } series && shows.Contains(series) && !waitingIds.Contains(row.Item)) Add(series, row.Item);
            foreach (var (episode, series) in watched(shows.Where(show => !episodes.ContainsKey(show)).ToArray()))
                if (shows.Contains(series)) Add(series, episode);
        }
        return waiting
            .Where(row => !(row.Series is { } series && episodes.TryGetValue(series, out var known) && known.Any(episode => episode != row.Item)))
            .Select(row => row.Item)
            .ToHashSet();
    }

    /// <summary>The user's played episodes of <paramref name="series"/>, then those that qualified: two queries.</summary>
    private IEnumerable<(Guid Episode, Guid Series)> Watched(User user, IReadOnlyCollection<Guid> series)
    {
        if (series.Count == 0) return [];
        var played = library.GetItemList(Episodes(user, series, query => query.IsPlayed = true));
        var qualified = tracker.Qualified(user.Id);
        var admitted = qualified.Count == 0
            ? []
            : library.GetItemList(Episodes(user, series, query => query.ItemIds = qualified.ToArray()));
        return played.Concat(admitted).OfType<Episode>().Select(episode => (episode.Id, episode.SeriesId));
    }

    private static InternalItemsQuery Episodes(User user, IReadOnlyCollection<Guid> series, Action<InternalItemsQuery> narrow)
    {
        var query = new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            AncestorIds = series.ToArray(),
            Recursive = true,
            IsVirtualItem = false,
            DtoOptions = new DtoOptions(false),
        };
        narrow(query);
        return query;
    }
}
