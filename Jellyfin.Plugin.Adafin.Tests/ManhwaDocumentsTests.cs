using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Adafin.Manhwa;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>Library and series documents, chapter numbers, and how reading positions map to Jellyfin user data.</summary>
public sealed class ManhwaDocumentsTests
{
    private static readonly DateTime Day = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static ChapterSource Chapter(string file, int addedDay = 0, bool played = false, long ticks = 0, int? readDay = null, int? index = null, string? name = null) =>
        new(Guid.NewGuid(), name ?? Path.GetFileNameWithoutExtension(file), file, index, Day.AddDays(addedDay), played, ticks,
            readDay is { } day ? Day.AddDays(day) : null);

    private static SeriesSource Series(params ChapterSource[] chapters) =>
        new(Guid.NewGuid(), "Series", "series", new CoverDto("abc", "tag"), "About", ["Action"], chapters) { Author = "Writer" };

    [Theory]
    [InlineData("Chapter 00000053.5.cbz", null, "Chapter 53.5", "53.5")]
    [InlineData("Chapter 0012.cbz", 12, "Chapter 12", "12")]
    [InlineData("Series v02 c013.cbz", null, "", "13")]
    [InlineData("Ch.7 The Return 2.cbz", null, "", "7")]
    [InlineData("#21.cbz", null, "", "21")]
    [InlineData("007.cbz", null, "", "7")]
    [InlineData("12.50.cbz", null, "", "12.5")]
    [InlineData("Prologue.cbz", 3, "Prologue", "3")]
    [InlineData("Prologue.cbz", null, "Chapter 0", "0")]
    [InlineData("Extra.cbz", null, "Extra", null)]
    public void ChapterNumbersComeFromTheFileThenJellyfinThenTheTitle(string file, int? index, string name, string? expected) =>
        Assert.Equal(expected, ManhwaDocuments.Number(Chapter(file, index: index, name: name)));

    [Fact]
    public void ChaptersAreOrderedByNumberWithUnnumberedLast()
    {
        var ordered = ManhwaDocuments.Ordered([Chapter("Extra.cbz"), Chapter("Chapter 10.cbz"), Chapter("Chapter 2.cbz"), Chapter("Chapter 2.5.cbz")]);
        Assert.Equal(["2", "2.5", "10", null], ordered.Select(pair => pair.Number));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(9_999, 0)]
    [InlineData(10_000, 1)]
    [InlineData(120_000, 12)]
    [InlineData(-5, 0)]
    public void APageIsTenThousandTicks(long ticks, int page)
    {
        Assert.Equal(page, ManhwaDocuments.Page(ticks));
        Assert.Equal(page * 10_000L, ManhwaDocuments.Ticks(page));
    }

    [Fact]
    public void ATileMapsToItsPageAndAPageToItsFirstTile()
    {
        var layout = new ChapterLayout("v", [(720, 10_500), (720, 900), (720, 3201)]);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 1, 2, 2, 2], layout.Tiles.Select(tile => tile.Page));
        Assert.Equal(0, layout.FirstTile(0));
        Assert.Equal(7, layout.FirstTile(1));
        Assert.Equal(8, layout.FirstTile(2));
        // A saved position of page 2 opens at tile 8; reading tile 9 saves page 2 again.
        Assert.Equal(8, layout.FirstTile(ManhwaDocuments.Page(ManhwaDocuments.Ticks(2))));
        Assert.Equal(20_000, ManhwaDocuments.Ticks(layout.Tiles[9].Page));
    }

    [Fact]
    public void AnUnfinishedChapterReadLastIsResumedAtItsPage()
    {
        var one = Chapter("Chapter 1.cbz", played: true, readDay: 1);
        var two = Chapter("Chapter 2.cbz", ticks: 30_000, readDay: 2);
        var resume = ManhwaDocuments.Resume(ManhwaDocuments.Ordered([two, one, Chapter("Chapter 3.cbz")]))!;
        Assert.Equal(ManhwaDocuments.Id(two.Id), resume.ChapterId);
        Assert.Equal("2", resume.Number);
        Assert.Equal(3, resume.Page);
    }

    [Fact]
    public void AfterAFinishedChapterTheNextUnreadOneIsResumed()
    {
        var one = Chapter("Chapter 1.cbz");
        var two = Chapter("Chapter 2.cbz", played: true, readDay: 5);
        var three = Chapter("Chapter 3.cbz", played: true, readDay: 1);
        var four = Chapter("Chapter 4.cbz");
        Assert.Equal(ManhwaDocuments.Id(four.Id), ManhwaDocuments.Resume(ManhwaDocuments.Ordered([one, two, three, four]))!.ChapterId);
        // Nothing unread after it: back to the first unread.
        var last = Chapter("Chapter 5.cbz", played: true, readDay: 9);
        Assert.Equal(ManhwaDocuments.Id(one.Id), ManhwaDocuments.Resume(ManhwaDocuments.Ordered([one, two, last]))!.ChapterId);
        // Never started: the first unread, at its start. All read: nowhere.
        Assert.Equal(0, ManhwaDocuments.Resume(ManhwaDocuments.Ordered([one, four]))!.Page);
        Assert.Null(ManhwaDocuments.Resume(ManhwaDocuments.Ordered([two, three])));
    }

    [Fact]
    public void NewChaptersAreUnreadOnesAddedSinceTheLastRead()
    {
        var entry = ManhwaDocuments.LibraryEntry(Series(
            Chapter("Chapter 1.cbz", addedDay: 0, played: true, readDay: 3),
            Chapter("Chapter 2.cbz", addedDay: 1),
            Chapter("Chapter 3.cbz", addedDay: 4),
            Chapter("Chapter 4.cbz", addedDay: 6)));
        Assert.Equal(["3", "4"], entry.New);
        Assert.Equal(Day.AddDays(6), entry.NewAt);
        Assert.Equal(Day.AddDays(3), entry.LastReadAt);
        Assert.Equal(Day.AddDays(6), entry.AddedAt);
        Assert.Equal((4, 1), (entry.Chapters, entry.Read));
        // Never read: nothing is "new" yet.
        Assert.Empty(ManhwaDocuments.LibraryEntry(Series(Chapter("Chapter 1.cbz", addedDay: 9))).New);
    }

    [Fact]
    public void TheLibraryDocumentIsCamelCaseWithoutNulls()
    {
        var series = Series(Chapter("Chapter 1.cbz"));
        var json = JsonNode.Parse(JsonSerializer.Serialize(ManhwaDocuments.Library([series, Series()]), ManhwaDocuments.Json))!;
        var entry = Assert.Single(json["series"]!.AsArray())!.AsObject();
        Assert.Equal(
            ["addedAt", "author", "chapters", "cover", "description", "genres", "id", "new", "read", "resume", "title"],
            entry.Select(pair => pair.Key).Order(StringComparer.Ordinal));
        Assert.Equal(32, ((string)entry["id"]!).Length);
        Assert.Equal("abc", (string)entry["cover"]!["itemId"]!);
        Assert.Equal(0, (int)entry["resume"]!["page"]!);
        Assert.Null(entry["resume"]!["pages"]);
        Assert.Equal("Writer", (string)entry["author"]!);
        Assert.EndsWith("Z", (string)entry["addedAt"]!, StringComparison.Ordinal);
    }

    [Fact]
    public void TheSeriesDocumentListsChaptersWithReadState()
    {
        var read = Chapter("Chapter 1.cbz", played: true, ticks: 0, readDay: 2);
        var reading = Chapter("Chapter 2.cbz", ticks: 50_000, readDay: 3);
        var asked = new List<Guid>();
        ChapterFacts? Facts(ChapterSource chapter)
        {
            asked.Add(chapter.Id);
            return chapter == read ? new ChapterFacts("v1", 30) : new ChapterFacts("v2", null);
        }
        var json = JsonNode.Parse(JsonSerializer.Serialize(ManhwaDocuments.Series(Series(reading, read), Facts), ManhwaDocuments.Json))!;
        Assert.Equal("Writer", (string)json["author"]!);
        Assert.Equal(2, asked.Count);
        var chapters = json["chapters"]!.AsArray();
        Assert.Equal((30, "v1"), ((int)chapters[0]!["pages"]!, (string)chapters[0]!["version"]!));
        // An unreadable chapter has a version but no page count.
        Assert.Equal("v2", (string)chapters[1]!["version"]!);
        Assert.Null(chapters[1]!["pages"]);
        Assert.Null(json["resume"]!["pages"]);
        Assert.Equal(["1", "2"], chapters.Select(chapter => (string)chapter!["number"]!));
        Assert.True((bool)chapters[0]!["read"]!);
        Assert.Equal(5, (int)chapters[1]!["page"]!);
        Assert.NotNull(chapters[1]!["lastReadAt"]);
        Assert.Equal(ManhwaDocuments.Id(reading.Id), (string)json["resume"]!["chapterId"]!);
    }

    [Fact]
    public void ThePagesDocumentListsTilesInOrder()
    {
        var chapter = Guid.NewGuid();
        var json = JsonNode.Parse(JsonSerializer.Serialize(
            ManhwaDocuments.Pages(chapter, new ChapterLayout("0123456789abcdef", [(720, 3000), (1440, 900)])), ManhwaDocuments.Json))!;
        Assert.Equal(ManhwaDocuments.Id(chapter), (string)json["id"]!);
        Assert.Equal("0123456789abcdef", (string)json["version"]!);
        Assert.Equal(2, (int)json["pages"]!);
        Assert.Equal(
            ["0:720x1500", "0:720x1500", "1:1080x675"],
            json["tiles"]!.AsArray().Select(tile => $"{(int)tile!["page"]!}:{(int)tile["width"]!}x{(int)tile["height"]!}"));
    }
}
