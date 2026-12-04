using Jellyfin.Plugin.Adafin.Manhwa;

namespace Jellyfin.Plugin.Adafin.Home;

/// <summary>A movie or episode as the merge needs it: the caller's last play and when it was added.</summary>
public sealed record VideoItem(Guid Id, Guid? SeriesId, DateTime? LastPlayedAt, DateTime? AddedAt);

/// <summary>What the merge reads from Jellyfin, for one user.</summary>
public sealed record VideoSources(
    IReadOnlyList<VideoItem> Resume,
    IReadOnlyList<VideoItem> NextUp,
    IReadOnlyList<VideoItem> RecentlyPlayed,
    IReadOnlyList<VideoItem> LatestEpisodes,
    IReadOnlySet<Guid> FavoriteSeries);

/// <summary>One card on a row. <see cref="TitleKey"/> and <see cref="Key"/> are the app's own keys for it.</summary>
public abstract record HomeEntry(string TitleKey, string Key, DateTime? ActivityAt, int? NewCount, DateTime? NewAt);

public sealed record VideoEntry(
    string TitleKey, string Key, DateTime? ActivityAt, int? NewCount, DateTime? NewAt,
    Guid Item, Guid? Play, bool NextUp) : HomeEntry(TitleKey, Key, ActivityAt, NewCount, NewAt);

public sealed record ManhwaEntry(
    string TitleKey, string Key, DateTime? ActivityAt, int? NewCount, DateTime? NewAt,
    LibrarySeriesDto Series) : HomeEntry(TitleKey, Key, ActivityAt, NewCount, NewAt);

/// <summary>
/// Home's Continue and New for you, merged as the app merges them on the device (its <c>features/home/feed.ts</c>),
/// so a server feed never reorders the screen. Pure: sources in, ordered entries out. Times are cut to whole
/// milliseconds, the precision the app keeps and sends back with a hide.
/// </summary>
public static class HomeMerge
{
    public const int ContinueLimit = 20;
    public const int NewLimit = 20;
    public static readonly TimeSpan NewMaxAge = TimeSpan.FromDays(30);

    public static string JellyfinTitle(Guid id) => "jellyfin:" + ManhwaDocuments.Id(id);

    public static string ManhwaTitle(string seriesId) => "manhwa:" + seriesId;

    public static DateTime? Ms(DateTime? value) => value is { } time
        ? new DateTime(time.Ticks - time.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc)
        : null;

    private static DateTime? Later(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>Each show's newest play of any of its episodes, in progress or watched.</summary>
    public static Dictionary<Guid, DateTime> SeriesActivity(IEnumerable<VideoItem> resume, IEnumerable<VideoItem> recentlyPlayed)
    {
        var activity = new Dictionary<Guid, DateTime>();
        foreach (var item in resume.Concat(recentlyPlayed))
        {
            if (item.SeriesId is not { } series || Ms(item.LastPlayedAt) is not { } at) continue;
            activity[series] = activity.TryGetValue(series, out var known) && known > at ? known : at;
        }
        return activity;
    }

    /// <summary>Newest activity first; undated entries keep their source's order, after the dated ones.</summary>
    public static List<T> ByActivity<T>(IEnumerable<T> entries) where T : HomeEntry =>
        entries.Select((entry, index) => (entry, index))
            .OrderBy(pair => pair.entry.ActivityAt is null ? 1 : 0)
            .ThenByDescending(pair => pair.entry.ActivityAt ?? DateTime.MinValue)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.entry)
            .ToList();

    private static List<T> UniqueByTitle<T>(IEnumerable<T> entries) where T : HomeEntry
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return entries.Where(entry => seen.Add(entry.TitleKey)).ToList();
    }

    private static string VideoTitle(VideoItem item) => JellyfinTitle(item.SeriesId ?? item.Id);

    /// <summary>
    /// Continue: movies and episodes in progress, Next Up, and manhwa series with a place to resume, newest activity
    /// first, one card per title (a show's episode in progress wins over its next up). Hidden titles leave before
    /// the limit, so they free their places.
    /// </summary>
    public static List<HomeEntry> Continue(VideoSources video, IReadOnlyList<LibrarySeriesDto> manhwa, Func<HomeEntry, bool>? hidden = null, int limit = ContinueLimit)
    {
        var activity = SeriesActivity(video.Resume, video.RecentlyPlayed);
        var entries = new List<HomeEntry>();
        foreach (var item in video.Resume)
            entries.Add(new VideoEntry(VideoTitle(item), "jellyfin:continue:" + ManhwaDocuments.Id(item.Id), Ms(item.LastPlayedAt), null, null, item.Id, null, false));
        foreach (var item in video.NextUp)
        {
            DateTime? at = item.SeriesId is { } series && activity.TryGetValue(series, out var known) ? known : null;
            entries.Add(new VideoEntry(VideoTitle(item), "jellyfin:continue:" + ManhwaDocuments.Id(item.Id), at, null, null, item.Id, null, true));
        }
        foreach (var series in manhwa)
        {
            if (series.Resume is null || Ms(series.LastReadAt) is not { } at || CaughtUp(series)) continue;
            entries.Add(new ManhwaEntry(ManhwaTitle(series.Id), "manhwa:continue:" + series.Id, at, null, null, series));
        }
        var ordered = UniqueByTitle(ByActivity(entries));
        if (hidden is not null) ordered = ordered.Where(entry => !hidden(entry)).ToList();
        return ordered.Take(limit).ToList();
    }

    private static bool CaughtUp(LibrarySeriesDto series) =>
        series.Chapters > 0 && series.Read >= series.Chapters && series.New.Count == 0;

    /// <summary>
    /// New for you. A show counts as followed when it has a last activity, a next up, or is a favourite; an episode
    /// is new when it arrived after the show was last watched and within <see cref="NewMaxAge"/>. Manhwa series bring
    /// their own new chapters. One card per title, the titles most recently into first.
    /// </summary>
    public static List<HomeEntry> New(VideoSources video, IReadOnlyList<LibrarySeriesDto> manhwa, DateTime now, int limit = NewLimit)
    {
        var activity = SeriesActivity(video.Resume, video.RecentlyPlayed);
        var oldest = now - NewMaxAge;
        var resumeBySeries = FirstBySeries(video.Resume);
        var nextUpBySeries = FirstBySeries(video.NextUp);
        bool Followed(Guid series) => activity.ContainsKey(series) || nextUpBySeries.ContainsKey(series) || video.FavoriteSeries.Contains(series);
        bool IsNew(Guid series, DateTime added) =>
            added >= oldest && (!activity.TryGetValue(series, out var watched) || added > watched);

        var bySeries = new Dictionary<Guid, VideoEntry>();
        var order = new List<Guid>();
        void Offer(Guid series, VideoItem item, int count, DateTime added)
        {
            if (bySeries.TryGetValue(series, out var before))
            {
                bySeries[series] = before with { NewCount = Math.Max(before.NewCount ?? 0, count), NewAt = Later(before.NewAt, added) };
                return;
            }
            var play = resumeBySeries.GetValueOrDefault(series) ?? nextUpBySeries.GetValueOrDefault(series) ?? item;
            DateTime? at = activity.TryGetValue(series, out var known) ? known : null;
            bySeries[series] = new VideoEntry(JellyfinTitle(series), "jellyfin:new:" + ManhwaDocuments.Id(series), at, count, added, item.Id, play.Id, false);
            order.Add(series);
        }

        // The next episode of a show being watched, when it arrived after the last watch.
        foreach (var item in video.NextUp)
        {
            if (item.SeriesId is not { } series || Ms(item.AddedAt) is not { } added || !IsNew(series, added)) continue;
            Offer(series, item, 1, added);
        }
        // Unwatched episodes of followed shows that arrived since: each counts one; the card is the newest arrival.
        var counted = new Dictionary<Guid, (VideoItem Item, int Count, DateTime Added)>();
        var countedOrder = new List<Guid>();
        foreach (var item in video.LatestEpisodes)
        {
            if (item.SeriesId is not { } series || Ms(item.AddedAt) is not { } added) continue;
            if (!Followed(series) || !IsNew(series, added)) continue;
            if (counted.TryGetValue(series, out var before))
                counted[series] = (before.Added >= added ? before.Item : item, before.Count + 1, before.Added > added ? before.Added : added);
            else
            {
                counted[series] = (item, 1, added);
                countedOrder.Add(series);
            }
        }
        foreach (var series in countedOrder)
        {
            var (item, count, added) = counted[series];
            Offer(series, item, count, added);
        }

        var entries = new List<HomeEntry>(order.Select(series => bySeries[series]));
        foreach (var series in manhwa)
        {
            if (series.New.Count == 0) continue;
            entries.Add(new ManhwaEntry(ManhwaTitle(series.Id), "manhwa:new:" + series.Id, Ms(series.LastReadAt), series.New.Count, Ms(series.NewAt), series));
        }
        // Newest arrival first, then by activity: a followed title never watched goes after the watched ones.
        var byArrival = entries.Select((entry, index) => (entry, index))
            .OrderByDescending(pair => pair.entry.NewAt ?? DateTime.MinValue)
            .ThenBy(pair => pair.index)
            .Select(pair => pair.entry);
        return ByActivity(byArrival).Take(limit).ToList();
    }

    private static Dictionary<Guid, VideoItem> FirstBySeries(IEnumerable<VideoItem> items)
    {
        var first = new Dictionary<Guid, VideoItem>();
        foreach (var item in items)
            if (item.SeriesId is { } series) first.TryAdd(series, item);
        return first;
    }
}
