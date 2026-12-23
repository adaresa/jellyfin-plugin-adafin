using Jellyfin.Data;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Adafin.Notifications;

/// <summary>
/// Who hears of what. Every item is looked up as the person, so library access and parental rules are Jellyfin's own,
/// and nobody learns of a title they cannot open.
/// </summary>
public sealed class NotificationAudience(ILibraryManager library, IUserManager users, IUserDataManager userData,
    IDeviceManager devices, ManhwaCatalog catalog, ManhwaSwitch manhwa, ContinueRule rule, ContinueWatchingSwitch continueWatching)
{
    /// <summary>The person, unless deleted or disabled.</summary>
    public User? Active(Guid id) =>
        users.GetUserById(id) is { } user && !user.HasPermission(PermissionKind.IsDisabled) ? user : null;

    public bool Exists(Guid id) => users.GetUserById(id) is not null;

    /// <summary>Whether the person is still signed in on the phone: signing it out in the dashboard ends its notifications too.</summary>
    public bool SignedIn(PushDevice device) => SignedIn(device.UserId, device.DeviceId);

    public bool SignedIn(Guid user, string deviceId) =>
        devices.GetDevices(new DeviceQuery { UserId = user, DeviceId = deviceId, Limit = 1 }).Items.Count > 0;

    public BaseItem? Visible(Guid id, User user) => id == Guid.Empty ? null : library.GetItemById<BaseItem>(id, user);

    /// <summary>A manhwa chapter's series, since a tap opens that; any other title is itself.</summary>
    public Guid Title(BaseItem item) => ManhwaCatalog.IsChapter(item) ? catalog.SeriesKey(item) : item.Id;

    /// <summary>The movie and show libraries the person can open, by name.</summary>
    public IReadOnlyList<(Guid Id, string Name)> Libraries(User user) =>
        library.GetUserRootFolder().GetChildren(user, true)
            .Where(item => item is not ICollectionFolder folder
                || folder.CollectionType is null or Jellyfin.Data.Enums.CollectionType.movies or Jellyfin.Data.Enums.CollectionType.tvshows)
            .Select(item => (item.Id, item.Name ?? string.Empty))
            .ToArray();

    /// <summary>What of <paramref name="added"/> is news to the person, by their choices.</summary>
    public IReadOnlyList<News> News(User user, NotificationChoices choices, IReadOnlyCollection<BaseItem> added)
    {
        var news = new List<News>();
        var follows = new Dictionary<Guid, bool>();
        var read = new Dictionary<Guid, SeriesSource?>();
        foreach (var item in added)
        {
            if (Visible(item.Id, user) is not { } seen) continue;
            switch (seen)
            {
                case Movie when choices.Wants(NotificationEvents.ItemAdded) && InWantedLibrary(seen, choices) && !Played(user, seen):
                    news.Add(new News(NewsKind.Movie, seen.Id, seen.Id, seen.Name ?? "Movie"));
                    break;
                case Episode episode when episode.SeriesId != Guid.Empty && !choices.MutedSeries.Contains(episode.SeriesId) && !Played(user, seen):
                    if (!(choices.Wants(NotificationEvents.ItemAdded) && InWantedLibrary(seen, choices)) && !Follows(episode.SeriesId)) break;
                    news.Add(new News(NewsKind.Episode, episode.Id, episode.SeriesId, episode.SeriesName ?? "New episode")
                    {
                        // Without metadata, Jellyfin names an episode after its file.
                        Name = episode.Name == Path.GetFileNameWithoutExtension(episode.Path) ? null : episode.Name,
                        Season = episode.ParentIndexNumber,
                        Number = episode.IndexNumber,
                        NumberEnd = episode.IndexNumberEnd,
                    });
                    break;
                case Book when manhwa.Enabled && choices.Wants(NotificationEvents.ChapterAdded) && ManhwaCatalog.IsChapter(seen):
                    if (Chapter(user, choices, seen, read) is { } chapter) news.Add(chapter);
                    break;
            }
        }
        return news;

        bool Follows(Guid series)
        {
            if (follows.TryGetValue(series, out var known)) return known;
            return follows[series] =
                (choices.Favorites && Visible(series, user) is { } show && userData.GetUserData(user, show)?.IsFavorite == true)
                || (choices.Started && rule.Watching(user, series, continueWatching.Enabled));
        }
    }

    /// <summary>
    /// A chapter is news to someone who has finished another one of its series, unless they are past it: a gap filled
    /// in behind them is not a new chapter.
    /// </summary>
    private News? Chapter(User user, NotificationChoices choices, BaseItem book, Dictionary<Guid, SeriesSource?> read)
    {
        var key = catalog.SeriesKey(book);
        if (key == book.Id || choices.MutedSeries.Contains(key)) return null;
        if (!read.TryGetValue(key, out var series)) read[key] = series = catalog.Series(key, user);
        if (series is null) return null;
        var ordered = ManhwaDocuments.Ordered(series.Chapters);
        var at = -1;
        var last = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            if (ordered[i].Chapter.Id == book.Id) at = i;
            if (ordered[i].Chapter.Played) last = i;
        }
        if (last < 0 || at <= last) return null;
        return new News(NewsKind.Chapter, book.Id, key, series.Title) { Chapter = ordered[at].Number };
    }

    private bool Played(User user, BaseItem item) => userData.GetUserData(user, item)?.Played == true;

    private bool InWantedLibrary(BaseItem item, NotificationChoices choices) =>
        choices.MutedLibraries.Count == 0
        || library.GetCollectionFolders(item).Any(folder => !choices.MutedLibraries.Contains(folder.Id));
}
