using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>
/// Manhwa in Jellyfin's own home rows, as shows are: Continue Reading shows each series once, at the chapter the manhwa
/// page continues it from (the one read last, or the next after a finished one), and Recently Added in a manhwa library lists series rather than chapters. For the libraries the manhwa page opens
/// (<see cref="WebSwitch"/>'s names) and only while the setting is on; everything else is Jellyfin's as it is.
/// </summary>
public interface IManhwaRows
{
    /// <summary>Manhwa by series (Resume and Latest).</summary>
    bool Enabled { get; }

    /// <summary>Shows by series in Resume: one episode in progress per show.</summary>
    bool ShowsBySeries { get; }

    /// <summary>
    /// The series a Continue Reading item belongs to, when it is a chapter of a series in a manhwa library; null for
    /// anything else (a movie, a book of another library, a chapter that is a series of its own).
    /// </summary>
    Guid? SeriesOf(Guid itemId);

    /// <summary>
    /// Where the user continues each of <paramref name="seriesIds"/>, by the rule of api 2's <c>resume</c> (the
    /// chapter read last, or after a finished one the next unread), and when they last read it. A series they can't
    /// see or have read all of is left out. One library query and one user-data batch for them all.
    /// </summary>
    IReadOnlyDictionary<Guid, ManhwaContinue> Continue(Guid userId, IReadOnlyCollection<Guid> seriesIds);

    /// <summary>Chapters as Jellyfin's DTOs for the user, those they can see, from one query.</summary>
    IReadOnlyList<BaseItemDto> Items(Guid userId, IReadOnlyCollection<Guid> chapterIds, DtoOptions options);

    /// <summary>
    /// Recently Added for <paramref name="parentId"/>: the newest series first, by their newest chapter, at most
    /// <paramref name="limit"/>. Null when the parent is not a manhwa library the user can see (Jellyfin answers).
    /// </summary>
    IReadOnlyList<BaseItemDto>? Latest(Guid userId, Guid parentId, int limit, bool? isPlayed, DtoOptions options);
}

/// <summary>Where a series continues: the chapter, and when the series was last read.</summary>
public sealed record ManhwaContinue(Guid ChapterId, DateTime? ReadAt);

/// <summary>The switches for <see cref="ManhwaRows"/>, read per call.</summary>
public sealed class ManhwaRowsSwitch(Func<bool> enabled, Func<string?> libraries, Func<bool>? shows = null)
{
    public bool Enabled => enabled();

    public bool ShowsBySeries => shows?.Invoke() ?? false;

    public bool Covers(string? libraryName) =>
        libraryName is not null && WebSwitch.Libraries(libraries()).Contains(libraryName.Trim());
}

public sealed class ManhwaRows(
    ILibraryManager libraryManager,
    IUserManager userManager,
    IDtoService dtoService,
    ManhwaCatalog catalog,
    ManhwaRowsSwitch rows) : IManhwaRows
{
    /// <summary>Chapters read at a time, newest first, while gathering series for Recently Added.</summary>
    public const int Batch = 500;

    /// <summary>
    /// The most chapters read for one Recently Added row. Jellyfin keeps no newest-chapter date on a plain folder,
    /// so series are found through their chapters; when fewer series than asked for qualify (the user's played
    /// chapters hidden, say), the walk stops here rather than reading the whole library on every home load.
    /// </summary>
    public const int MaxChapters = 2_000;

    public bool Enabled => rows.Enabled;

    public bool ShowsBySeries => rows.ShowsBySeries;

    public IReadOnlyDictionary<Guid, ManhwaContinue> Continue(Guid userId, IReadOnlyCollection<Guid> seriesIds)
    {
        var found = new Dictionary<Guid, ManhwaContinue>();
        if (seriesIds.Count == 0 || userManager.GetUserById(userId) is not { } user) return found;
        foreach (var (series, chapters) in catalog.Chapters(seriesIds, user))
        {
            if (chapters.Count == 0) continue;
            var resume = ManhwaDocuments.Resume(ManhwaDocuments.Ordered(chapters));
            if (resume is not null && Guid.TryParse(resume.ChapterId, out var chapter))
                found[series] = new ManhwaContinue(chapter, chapters.Max(entry => entry.LastPlayedAt));
        }
        return found;
    }

    public IReadOnlyList<BaseItemDto> Items(Guid userId, IReadOnlyCollection<Guid> chapterIds, DtoOptions options)
    {
        if (chapterIds.Count == 0 || userManager.GetUserById(userId) is not { } user) return [];
        var chapters = libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            ItemIds = chapterIds.ToArray(),
            IsVirtualItem = false,
        }).Where(ManhwaCatalog.IsChapter).ToArray();
        return chapters.Length == 0 ? [] : dtoService.GetBaseItemDtos(chapters, options, user);
    }

    public Guid? SeriesOf(Guid itemId)
    {
        if (itemId == Guid.Empty || libraryManager.GetItemById(itemId) is not { } item || !ManhwaCatalog.IsChapter(item)) return null;
        var series = catalog.SeriesKey(item);
        if (series == item.Id) return null;
        return libraryManager.GetCollectionFolders(item).Any(folder => rows.Covers(folder.Name)) ? series : null;
    }

    public IReadOnlyList<BaseItemDto>? Latest(Guid userId, Guid parentId, int limit, bool? isPlayed, DtoOptions options)
    {
        if (userManager.GetUserById(userId) is not { } user
            || libraryManager.GetItemById<BaseItem>(parentId, user) is not CollectionFolder library
            || !rows.Covers(library.Name)) return null;
        if (!isPlayed.HasValue && user.HidePlayedInLatest) isPlayed = false;

        var keys = GatherSeries(start =>
        {
            var chapters = library.GetItemList(new InternalItemsQuery(user)
            {
                Recursive = true,
                IncludeItemTypes = [BaseItemKind.Book],
                IsVirtualItem = false,
                IsPlayed = isPlayed,
                OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
                StartIndex = start,
                Limit = Batch,
            });
            return (chapters.Where(ManhwaCatalog.IsChapter).Select(catalog.SeriesKey).ToArray(), chapters.Count);
        }, limit);
        var items = keys.Select(key => libraryManager.GetItemById<BaseItem>(key, user)).OfType<BaseItem>().ToArray();
        return dtoService.GetBaseItemDtos(items, options, user);
    }

    /// <summary>
    /// Up to <paramref name="limit"/> series, newest first, from chapters read newest first in batches of
    /// <see cref="Batch"/>: <paramref name="batch"/> gives, for a start index, its chapters' series and how many
    /// chapters it read. Stops at the limit, at the library's end or after <see cref="MaxChapters"/> chapters.
    /// </summary>
    public static IReadOnlyList<Guid> GatherSeries(Func<int, (IReadOnlyList<Guid> Series, int Read)> batch, int limit)
    {
        var keys = new List<Guid>();
        var seen = new HashSet<Guid>();
        for (var start = 0; keys.Count < limit && start < MaxChapters; start += Batch)
        {
            var (series, read) = batch(start);
            keys.AddRange(NewestSeries(series, limit - keys.Count, seen));
            if (read < Batch) break;
        }
        return keys;
    }

    /// <summary>
    /// The series of chapters given newest first, in that order, each once, at most <paramref name="limit"/>; series
    /// in <paramref name="seen"/> are skipped, and those returned are added to it.
    /// </summary>
    public static IReadOnlyList<Guid> NewestSeries(IEnumerable<Guid> seriesNewestFirst, int limit, ISet<Guid>? seen = null)
    {
        seen ??= new HashSet<Guid>();
        var found = new List<Guid>();
        foreach (var series in seriesNewestFirst)
        {
            if (found.Count >= limit) break;
            if (seen.Add(series)) found.Add(series);
        }
        return found;
    }

    /// <summary>
    /// Resume with one card per title. Of a show's episodes (<paramref name="showOf"/>), the one played last stays.
    /// A manhwa series (<paramref name="manhwaOf"/>) shows where it continues (<paramref name="manhwaContinue"/>,
    /// asked once for every series, with their chapters in the row): the chapter in progress read last, or, when a chapter read
    /// after it was finished, the next one; failing that, the chapter in the row read last. A card takes the place
    /// of its title's first; when every card has a time, the row is then ordered by it, newest first, as Jellyfin
    /// orders Resume, with a manhwa series at the time it was last read. Movies and the rest stay as they are.
    /// </summary>
    public static IReadOnlyList<BaseItemDto> OnePerTitle(
        IReadOnlyList<BaseItemDto> items,
        Func<BaseItemDto, Guid?> showOf,
        Func<BaseItemDto, Guid?> manhwaOf,
        Func<IReadOnlyDictionary<Guid, IReadOnlyList<BaseItemDto>>, IReadOnlyDictionary<Guid, (BaseItemDto Card, DateTime? ReadAt)>> manhwaContinue)
    {
        var cards = new List<(BaseItemDto Card, DateTime? At)>();
        var shows = new Dictionary<Guid, int>();
        var manhwa = new Dictionary<Guid, (int Slot, List<BaseItemDto> Entries)>();
        foreach (var item in items)
        {
            if (showOf(item) is { } show)
            {
                if (!shows.TryGetValue(show, out var slot)) shows[show] = Add(item);
                else if ((ReadAt(item) ?? DateTime.MinValue) > (cards[slot].At ?? DateTime.MinValue)) cards[slot] = (item, ReadAt(item));
            }
            else if (manhwaOf(item) is { } series)
            {
                if (manhwa.TryGetValue(series, out var known)) known.Entries.Add(item);
                else manhwa[series] = (Add(item), [item]);
            }
            else Add(item);
        }
        var continues = manhwa.Count == 0
            ? new Dictionary<Guid, (BaseItemDto Card, DateTime? ReadAt)>()
            : manhwaContinue(manhwa.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<BaseItemDto>)pair.Value.Entries));
        foreach (var (series, (slot, entries)) in manhwa)
        {
            var latest = entries.MaxBy(entry => ReadAt(entry) ?? DateTime.MinValue)!;
            cards[slot] = continues.TryGetValue(series, out var next) ? (next.Card, next.ReadAt ?? ReadAt(latest)) : (latest, ReadAt(latest));
        }
        var ordered = cards.All(card => card.At.HasValue) ? cards.OrderByDescending(card => card.At!.Value) : cards.AsEnumerable();
        return ordered.Select(card => card.Card).ToArray();

        int Add(BaseItemDto item)
        {
            cards.Add((item, ReadAt(item)));
            return cards.Count - 1;
        }

        static DateTime? ReadAt(BaseItemDto item) => item.UserData?.LastPlayedDate;
    }
}
