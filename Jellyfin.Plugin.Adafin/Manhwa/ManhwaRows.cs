using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>
/// Manhwa in Jellyfin's own home rows, as shows are: Continue Reading keeps the chapter read last of each series, and
/// Recently Added in a manhwa library lists series rather than chapters. For the libraries the manhwa page opens
/// (<see cref="WebSwitch"/>'s names) and only while the setting is on; everything else is Jellyfin's as it is.
/// </summary>
public interface IManhwaRows
{
    bool Enabled { get; }

    /// <summary>
    /// The series a Continue Reading item belongs to, when it is a chapter of a series in a manhwa library; null for
    /// anything else (a movie, a book of another library, a chapter that is a series of its own).
    /// </summary>
    Guid? SeriesOf(Guid itemId);

    /// <summary>
    /// Recently Added for <paramref name="parentId"/>: the newest series first, by their newest chapter, at most
    /// <paramref name="limit"/>. Null when the parent is not a manhwa library the user can see (Jellyfin answers).
    /// </summary>
    IReadOnlyList<BaseItemDto>? Latest(Guid userId, Guid parentId, int limit, bool? isPlayed, DtoOptions options);
}

/// <summary>The switch for <see cref="ManhwaRows"/>, read per call.</summary>
public sealed class ManhwaRowsSwitch(Func<bool> enabled, Func<string?> libraries)
{
    public bool Enabled => enabled();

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
    private const int Batch = 500;

    public bool Enabled => rows.Enabled;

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

        var keys = new List<Guid>();
        var seen = new HashSet<Guid>();
        for (var start = 0; keys.Count < limit; start += Batch)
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
            keys.AddRange(NewestSeries(chapters.Where(ManhwaCatalog.IsChapter).Select(catalog.SeriesKey), limit - keys.Count, seen));
            if (chapters.Count < Batch) break;
        }
        var items = keys.Select(key => libraryManager.GetItemById<BaseItem>(key, user)).OfType<BaseItem>().ToArray();
        return dtoService.GetBaseItemDtos(items, options, user);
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
    /// Continue Reading with one chapter per series: of the items <paramref name="seriesOf"/> places in a series, the one
    /// read last stays (in its place in the row); the others go. Everything else stays as it is.
    /// </summary>
    public static IReadOnlyList<BaseItemDto> LatestPerSeries(IReadOnlyList<BaseItemDto> items, Func<BaseItemDto, Guid?> seriesOf)
    {
        var series = items.Select(seriesOf).ToArray();
        var kept = new Dictionary<Guid, int>();
        for (var i = 0; i < items.Count; i++)
        {
            if (series[i] is not { } key) continue;
            if (!kept.TryGetValue(key, out var best) || ReadAt(items[i]) > ReadAt(items[best])) kept[key] = i;
        }
        return items.Where((item, i) => series[i] is not { } key || kept[key] == i).ToArray();

        static DateTime ReadAt(BaseItemDto item) => item.UserData?.LastPlayedDate ?? DateTime.MinValue;
    }
}
