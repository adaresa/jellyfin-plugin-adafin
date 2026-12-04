using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>
/// Reads manhwa from Jellyfin's Books libraries for one user. A series is the folder that holds a chapter's CBZ;
/// a CBZ directly in a library root (or alone in its folder, which Jellyfin resolves as the book itself) is a
/// series of one. Every query carries the user, so library access and parental rules are Jellyfin's own.
/// </summary>
public sealed class ManhwaCatalog(ILibraryManager libraryManager, IUserDataManager userData, IImageProcessor images)
{
    private const int MaxAuthors = 100_000;

    private readonly ConcurrentDictionary<Guid, (long Saved, string? Names)> _authors = new();

    public static bool IsChapter(BaseItem? item) =>
        item is Book book && !book.IsVirtualItem
        && string.Equals(Path.GetExtension(book.Path), ".cbz", StringComparison.OrdinalIgnoreCase);

    /// <summary>A chapter the user may read, or null (missing, hidden from the user, or not a CBZ book).</summary>
    public Book? Chapter(Guid id, User user) =>
        id != Guid.Empty && libraryManager.GetItemById<BaseItem>(id, user) is var item && IsChapter(item) ? (Book)item! : null;

    /// <summary>Every series the user can see, with their chapters and user data, from one library query.</summary>
    public IReadOnlyList<SeriesSource> Library(User user)
    {
        var books = libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Book],
            Recursive = true,
            IsVirtualItem = false,
        }).Where(IsChapter).ToArray();
        var data = userData.GetUserDataBatch(books, user);
        var series = new List<SeriesSource>();
        foreach (var group in books.GroupBy(SeriesKey))
        {
            var container = group.Key == group.First().Id ? null : libraryManager.GetItemById(group.Key) as Folder;
            series.Add(Source(container, group.ToArray(), data));
        }
        return series;
    }

    /// <summary>
    /// The series with id <paramref name="id"/> (a series folder, or a single-chapter book), or null when the
    /// user cannot see it or any chapter of it.
    /// </summary>
    public SeriesSource? Series(Guid id, User user)
    {
        if (id == Guid.Empty) return null;
        var item = libraryManager.GetItemById<BaseItem>(id, user);
        Book[] books;
        Folder? container = null;
        if (IsChapter(item) && SeriesKey((Book)item!) == item!.Id) books = [(Book)item];
        else if (item is Folder folder && IsSeriesFolder(folder))
        {
            container = folder;
            books = libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                ParentId = folder.Id,
                IncludeItemTypes = [BaseItemKind.Book],
                IsVirtualItem = false,
            }).Where(IsChapter).Cast<Book>().ToArray();
        }
        else return null;
        if (books.Length == 0) return null;
        return Source(container, books, userData.GetUserDataBatch(books, user));
    }

    /// <summary>
    /// The chapters of the series folders <paramref name="seriesIds"/> the user can see, with their user data, from
    /// one library query and one user-data batch. Series the user can't see, and series of one, are left out.
    /// </summary>
    public IReadOnlyDictionary<Guid, IReadOnlyList<ChapterSource>> Chapters(IReadOnlyCollection<Guid> seriesIds, User user)
    {
        var folders = seriesIds.Distinct()
            .Where(id => id != Guid.Empty && libraryManager.GetItemById<BaseItem>(id, user) is Folder folder && IsSeriesFolder(folder))
            .ToArray();
        if (folders.Length == 0) return new Dictionary<Guid, IReadOnlyList<ChapterSource>>();
        var books = libraryManager.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Book],
            AncestorIds = folders,
            Recursive = true,
            IsVirtualItem = false,
        }).Where(IsChapter).ToArray();
        var data = userData.GetUserDataBatch(books, user);
        var wanted = folders.ToHashSet();
        // A series' chapters are its folder's own books, as in Series.
        return books.GroupBy(book => book.ParentId)
            .Where(group => wanted.Contains(group.Key))
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ChapterSource>)ChapterSources(group.ToArray(), data));
    }

    /// <summary>The item a chapter's series is keyed by: its folder, or the chapter itself when it has none.</summary>
    public Guid SeriesKey(BaseItem book) =>
        Parent(book) is Folder parent && IsSeriesFolder(parent) ? parent.Id : book.Id;

    /// <summary>
    /// A plain folder inside a library. A library's own location is a plain folder too, directly under Jellyfin's
    /// root, so CBZs placed there are series of one. Typed folders (collections, views) are never series.
    /// </summary>
    private bool IsSeriesFolder(Folder folder) =>
        folder.GetType() == typeof(Folder) && Parent(folder) is { } parent && parent is not (AggregateFolder or CollectionFolder or UserRootFolder);

    private BaseItem? Parent(BaseItem item) => item.ParentId == Guid.Empty ? null : libraryManager.GetItemById(item.ParentId);

    private SeriesSource Source(Folder? container, IReadOnlyList<BaseItem> books, IReadOnlyDictionary<Guid, UserItemData> data)
    {
        var chapters = ChapterSources(books, data);
        var ordered = ManhwaDocuments.Ordered(chapters);
        var byId = books.ToDictionary(book => book.Id);
        var firstBook = byId[ordered[0].Chapter.Id];
        var title = container?.Name ?? firstBook.Name ?? string.Empty;
        var description = container?.Overview is { Length: > 0 } overview ? overview
            : ordered.Select(pair => byId[pair.Chapter.Id].Overview).FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? string.Empty;
        var genres = container?.Genres is { Length: > 0 } own ? own
            : books.SelectMany(book => book.Genres ?? []).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var cover = Cover(container) ?? ordered.Select(pair => Cover(byId[pair.Chapter.Id])).FirstOrDefault(found => found is not null);
        return new SeriesSource(
            container?.Id ?? firstBook.Id,
            title,
            container?.SortName ?? firstBook.SortName ?? title,
            cover,
            description,
            genres,
            chapters)
        {
            Author = Authors(container) ?? Authors(firstBook) ?? string.Empty,
        };
    }

    private static ChapterSource[] ChapterSources(IReadOnlyList<BaseItem> books, IReadOnlyDictionary<Guid, UserItemData> data) =>
        books.Select(book =>
        {
            data.TryGetValue(book.Id, out var state);
            return new ChapterSource(
                book.Id,
                book.Name ?? string.Empty,
                Path.GetFileName(book.Path),
                book.IndexNumber,
                Utc(book.DateCreated),
                state?.Played ?? false,
                state?.PlaybackPositionTicks ?? 0,
                state?.LastPlayedDate is { } played ? Utc(played) : null) { Path = book.Path };
        }).ToArray();

    private CoverDto? Cover(BaseItem? item)
    {
        if (item?.GetImageInfo(ImageType.Primary, 0) is not { } image) return null;
        return new CoverDto(ManhwaDocuments.Id(item.Id), images.GetImageCacheTag(item, image));
    }

    /// <summary>
    /// The item's authors and writers, comma-separated, or null. Remembered until the item is saved again, so the
    /// library does not ask the database once per series on every load.
    /// </summary>
    private string? Authors(BaseItem? item)
    {
        if (item is null) return null;
        var saved = item.DateLastSaved.Ticks;
        if (_authors.TryGetValue(item.Id, out var known) && known.Saved == saved) return known.Names;
        var names = libraryManager.GetPeople(item)
            .Where(person => person.Type is PersonKind.Author or PersonKind.Writer)
            .Select(person => person.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var joined = names.Length > 0 ? string.Join(", ", names) : null;
        if (_authors.Count >= MaxAuthors) _authors.Clear();
        _authors[item.Id] = (saved, joined);
        return joined;
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
