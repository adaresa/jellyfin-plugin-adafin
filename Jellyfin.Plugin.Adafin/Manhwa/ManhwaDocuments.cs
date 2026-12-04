using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>A chapter as the library knows it, with the caller's user data.</summary>
public sealed record ChapterSource(
    Guid Id,
    string Name,
    string FileName,
    int? IndexNumber,
    DateTime AddedAt,
    bool Played,
    long PositionTicks,
    DateTime? LastPlayedAt)
{
    /// <summary>The chapter's file, to look up its <see cref="ChapterFacts"/>.</summary>
    public string? Path { get; init; }
}

/// <summary>What the chapter's file says about itself: its tile version and how many pages it has (null when unreadable).</summary>
public sealed record ChapterFacts(string Version, int? Pages);

/// <summary>A series (a folder of chapters) as the library knows it.</summary>
public sealed record SeriesSource(
    Guid Id,
    string Title,
    string SortTitle,
    CoverDto? Cover,
    string Description,
    IReadOnlyList<string> Genres,
    IReadOnlyList<ChapterSource> Chapters)
{
    /// <summary>Authors and writers, comma-separated; empty when unknown.</summary>
    public string Author { get; init; } = string.Empty;
}

public sealed record CoverDto(string ItemId, string Tag);

public sealed record ResumeDto(string ChapterId, string? Number, int Page, int? Pages = null);

public sealed record LibrarySeriesDto(
    string Id,
    string Title,
    CoverDto? Cover,
    string Description,
    IReadOnlyList<string> Genres,
    string Author,
    int Chapters,
    int Read,
    DateTime? AddedAt,
    DateTime? LastReadAt,
    IReadOnlyList<string> New,
    DateTime? NewAt,
    ResumeDto? Resume);

public sealed record LibraryDto(IReadOnlyList<LibrarySeriesDto> Series);

public sealed record ChapterDto(
    string Id,
    string? Number,
    string Title,
    DateTime AddedAt,
    bool Read,
    int Page,
    int? Pages,
    DateTime? LastReadAt,
    string? Version);

public sealed record SeriesDto(
    string Id,
    string Title,
    CoverDto? Cover,
    string Description,
    IReadOnlyList<string> Genres,
    string Author,
    ResumeDto? Resume,
    IReadOnlyList<ChapterDto> Chapters);

public sealed record PageTileDto(int Page, int Width, int Height);

public sealed record PagesDto(string Id, string Version, int Pages, IReadOnlyList<PageTileDto> Tiles);

/// <summary>
/// Builds the manhwa documents (<c>docs/api.md</c>). Pure: library items and the caller's user data in, JSON out.
/// </summary>
public static partial class ManhwaDocuments
{
    /// <summary>Jellyfin's book position unit: a page is 10,000 ticks, as Jellyfin's web reader stores it.</summary>
    public const long TicksPerPage = 10_000;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Id(Guid id) => id.ToString("N", CultureInfo.InvariantCulture);

    /// <summary>The 0-based page a position points at.</summary>
    public static int Page(long positionTicks) => positionTicks <= 0 ? 0 : (int)Math.Min(int.MaxValue, positionTicks / TicksPerPage);

    public static long Ticks(int page) => page * TicksPerPage;

    /// <summary>
    /// The chapter number: from the file name ("Chapter 0053.5.cbz", "c12", "#7", "12.cbz"), else Jellyfin's
    /// index number (ComicInfo's whole-number <c>Number</c>), else from the title. Normalized: no leading zeros,
    /// no trailing fraction zeros. Null when there is none.
    /// </summary>
    public static string? Number(ChapterSource chapter)
    {
        var stem = Path.GetFileNameWithoutExtension(chapter.FileName);
        if ((Keyed(stem) ?? Bare(stem)) is { } fromFile) return fromFile;
        if (chapter.IndexNumber is { } index && index >= 0) return index.ToString(CultureInfo.InvariantCulture);
        return Keyed(chapter.Name);

        static string? Keyed(string text) => KeyedNumber().Match(text) is { Success: true } match ? Normalize(match.Groups[1].Value) : null;
        static string? Bare(string text) => BareNumber().Match(text) is { Success: true } match ? Normalize(match.Groups[1].Value) : null;
    }

    private static string? Normalize(string value) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)
            ? number.ToString("0.############################", CultureInfo.InvariantCulture)
            : null;

    [GeneratedRegex(@"(?i)(?:\b(?:chapter|chap|ch|c)|#)[\s._-]*(\d+(?:\.\d+)?)(?!\d)")]
    private static partial Regex KeyedNumber();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?)\s*$")]
    private static partial Regex BareNumber();

    /// <summary>Chapters in reading order: by number, then those without one by name.</summary>
    public static IReadOnlyList<(ChapterSource Chapter, string? Number)> Ordered(IEnumerable<ChapterSource> chapters) =>
        chapters
            .Select(chapter => (Chapter: chapter, Number: Number(chapter)))
            .OrderBy(pair => pair.Number is null ? 1 : 0)
            .ThenBy(pair => pair.Number is null ? 0m : decimal.Parse(pair.Number, CultureInfo.InvariantCulture))
            .ThenBy(pair => pair.Chapter.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Chapter.Id)
            .ToArray();

    private static bool Started(ChapterSource chapter) => chapter.LastPlayedAt is not null || chapter.Played || chapter.PositionTicks > 0;

    /// <summary>
    /// Where to continue a series: the chapter read last when it is unfinished; after a finished one, the next
    /// unread chapter after it (else the first unread); never started, the first unread. Null when all are read.
    /// </summary>
    /// <param name="ordered">The series' chapters in reading order.</param>
    /// <param name="facts">Looks up a chapter's page count; asked only for the chapter returned.</param>
    public static ResumeDto? Resume(IReadOnlyList<(ChapterSource Chapter, string? Number)> ordered, Func<ChapterSource, ChapterFacts?>? facts = null)
    {
        var recent = -1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var chapter = ordered[i].Chapter;
            if (!Started(chapter)) continue;
            if (recent < 0 || (chapter.LastPlayedAt ?? DateTime.MinValue) > (ordered[recent].Chapter.LastPlayedAt ?? DateTime.MinValue))
                recent = i;
        }
        int target;
        if (recent >= 0 && !ordered[recent].Chapter.Played) target = recent;
        else
        {
            target = -1;
            for (var i = recent + 1; i < ordered.Count && target < 0; i++) if (!ordered[i].Chapter.Played) target = i;
            for (var i = 0; i < ordered.Count && target < 0; i++) if (!ordered[i].Chapter.Played) target = i;
        }
        if (target < 0) return null;
        var (resume, number) = ordered[target];
        return new ResumeDto(Id(resume.Id), number, resume.Played ? 0 : Page(resume.PositionTicks), facts?.Invoke(resume)?.Pages);
    }

    public static LibrarySeriesDto LibraryEntry(SeriesSource series, Func<ChapterSource, ChapterFacts?>? facts = null)
    {
        var ordered = Ordered(series.Chapters);
        var lastReadAt = series.Chapters.Max(chapter => chapter.LastPlayedAt);
        // New: unread chapters added since this user last read the series.
        var fresh = lastReadAt is { } since
            ? ordered.Where(pair => !pair.Chapter.Played && pair.Chapter.AddedAt > since).ToArray()
            : [];
        return new LibrarySeriesDto(
            Id(series.Id),
            series.Title,
            series.Cover,
            series.Description,
            series.Genres,
            series.Author,
            series.Chapters.Count,
            series.Chapters.Count(chapter => chapter.Played),
            series.Chapters.Count > 0 ? series.Chapters.Max(chapter => chapter.AddedAt) : null,
            lastReadAt,
            fresh.Select(pair => pair.Number ?? pair.Chapter.Name).ToArray(),
            fresh.Length > 0 ? fresh.Max(pair => pair.Chapter.AddedAt) : null,
            Resume(ordered, facts));
    }

    public static LibraryDto Library(IEnumerable<SeriesSource> series, Func<ChapterSource, ChapterFacts?>? facts = null) =>
        new(series.Where(entry => entry.Chapters.Count > 0)
            .OrderBy(entry => entry.SortTitle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Id)
            .Select(entry => LibraryEntry(entry, facts))
            .ToArray());

    public static SeriesDto Series(SeriesSource series, Func<ChapterSource, ChapterFacts?>? facts = null)
    {
        var ordered = Ordered(series.Chapters);
        var known = ordered.ToDictionary(pair => pair.Chapter.Id, pair => facts?.Invoke(pair.Chapter));
        return new SeriesDto(
            Id(series.Id),
            series.Title,
            series.Cover,
            series.Description,
            series.Genres,
            series.Author,
            Resume(ordered, chapter => known[chapter.Id]),
            ordered.Select(pair => new ChapterDto(
                Id(pair.Chapter.Id),
                pair.Number,
                pair.Chapter.Name,
                pair.Chapter.AddedAt,
                pair.Chapter.Played,
                pair.Chapter.Played ? 0 : Page(pair.Chapter.PositionTicks),
                known[pair.Chapter.Id]?.Pages,
                pair.Chapter.LastPlayedAt,
                known[pair.Chapter.Id]?.Version)).ToArray());
    }

    public static PagesDto Pages(Guid chapter, ChapterLayout layout) =>
        new(Id(chapter), layout.Version, layout.Pages.Count,
            layout.Tiles.Select(tile => new PageTileDto(tile.Page, tile.Width, tile.Height)).ToArray());
}
