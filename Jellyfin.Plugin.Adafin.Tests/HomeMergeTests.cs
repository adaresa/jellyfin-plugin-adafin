using Jellyfin.Plugin.Adafin.Home;
using Jellyfin.Plugin.Adafin.Manhwa;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>Continue and New for you merged as the app's device merge does, and the hide rule.</summary>
public sealed class HomeMergeTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-home-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private static DateTime Ago(double hours) => Now.AddHours(-hours);

    private static VideoItem Movie(DateTime? played = null) => new(Guid.NewGuid(), null, played, Ago(1000));

    private static VideoItem Episode(Guid show, DateTime? played = null, DateTime? added = null) => new(Guid.NewGuid(), show, played, added ?? Ago(1000));

    private static VideoSources Video(
        VideoItem[]? resume = null, VideoItem[]? nextUp = null, VideoItem[]? played = null, VideoItem[]? latest = null, Guid[]? favorites = null) =>
        new(resume ?? [], nextUp ?? [], played ?? [], latest ?? [], (favorites ?? []).ToHashSet());

    private static LibrarySeriesDto Series(DateTime? lastRead, int chapters = 10, int read = 3, string[]? fresh = null, bool resume = true, DateTime? newAt = null) =>
        new(ManhwaDocuments.Id(Guid.NewGuid()), "A series", null, "", [], "", chapters, read, Ago(500), lastRead, fresh ?? [], newAt,
            resume ? new ResumeDto(ManhwaDocuments.Id(Guid.NewGuid()), "4", 2) : null);

    private static Guid Id(HomeEntry entry) => entry switch
    {
        VideoEntry video => video.Item,
        ManhwaEntry manhwa => Guid.Parse(manhwa.Series.Id),
        _ => Guid.Empty,
    };

    [Fact]
    public void ContinueOrdersVideoNextUpAndManhwaByLastActivity()
    {
        var show = Guid.NewGuid();
        var movie = Movie(Ago(5));
        var next = Episode(show);
        var reading = Series(Ago(1));
        var stale = Series(Ago(10));
        var undated = Episode(Guid.NewGuid());
        var entries = HomeMerge.Continue(
            Video(resume: [movie], nextUp: [undated, next], played: [Episode(show, Ago(3))]),
            [stale, reading]);
        Assert.Equal(
            [Guid.Parse(reading.Id), next.Id, movie.Id, Guid.Parse(stale.Id), undated.Id],
            entries.Select(Id));
        var nextUp = Assert.IsType<VideoEntry>(entries[1]);
        Assert.True(nextUp.NextUp);
        Assert.Equal(Ago(3), nextUp.ActivityAt);
        Assert.Null(Assert.IsType<VideoEntry>(entries[4]).ActivityAt);
        Assert.Equal("jellyfin:" + ManhwaDocuments.Id(show), nextUp.TitleKey);
        Assert.Equal("jellyfin:continue:" + ManhwaDocuments.Id(next.Id), nextUp.Key);
        Assert.Equal("manhwa:" + reading.Id, entries[0].TitleKey);
    }

    [Fact]
    public void ContinueKeepsOneCardPerTitleTheResumeWinningATie()
    {
        var show = Guid.NewGuid();
        var inProgress = Episode(show, Ago(2));
        var next = Episode(show);
        var entries = HomeMerge.Continue(Video(resume: [inProgress], nextUp: [next], played: [Episode(show, Ago(2))]), []);
        Assert.Equal(inProgress.Id, Id(Assert.Single(entries)));
    }

    [Fact]
    public void ContinueLeavesOutManhwaWithNothingToResumeOrNeverRead()
    {
        var entries = HomeMerge.Continue(Video(), [
            Series(Ago(1), chapters: 5, read: 5, resume: false),
            Series(null),
            Series(Ago(2), resume: false),
        ]);
        Assert.Empty(entries);
    }

    [Fact]
    public void HiddenTitlesLeaveBeforeTheLimitSoTheRowStaysFull()
    {
        var movies = Enumerable.Range(1, 25).Select(hours => Movie(Ago(hours))).ToArray();
        var hidden = new HashSet<Guid> { movies[0].Id, movies[1].Id };
        var entries = HomeMerge.Continue(Video(resume: movies), [], entry => hidden.Contains(Id(entry)));
        Assert.Equal(HomeMerge.ContinueLimit, entries.Count);
        Assert.Equal(movies.Skip(2).Take(20).Select(movie => movie.Id), entries.Select(Id));
    }

    [Fact]
    public void NewForYouCountsEpisodesOfFollowedShowsSinceTheLastWatch()
    {
        var watched = Guid.NewGuid();
        var favourite = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var next = Episode(watched, added: Ago(20));
        var newer = Episode(watched, added: Ago(10));
        var older = Episode(watched, added: Ago(30)); // before the last watch: not new
        var favouriteEpisode = Episode(favourite, added: Ago(5));
        var tooOld = Episode(favourite, added: Now.AddDays(-31));
        var entries = HomeMerge.New(
            Video(nextUp: [next], played: [Episode(watched, Ago(25))],
                latest: [favouriteEpisode, newer, next, older, tooOld, Episode(stranger, added: Ago(1))],
                favorites: [favourite]),
            [], Now);
        Assert.Equal(2, entries.Count);
        var show = Assert.IsType<VideoEntry>(entries[0]);
        Assert.Equal("jellyfin:" + ManhwaDocuments.Id(watched), show.TitleKey);
        Assert.Equal(next.Id, show.Item); // the next up stays the card
        Assert.Equal(next.Id, show.Play);
        Assert.Equal(2, show.NewCount);
        Assert.Equal(Ago(10), show.NewAt);
        Assert.Equal(Ago(25), show.ActivityAt);
        // A favourite never watched goes after the watched shows; its card is the newest arrival.
        var followed = Assert.IsType<VideoEntry>(entries[1]);
        Assert.Equal(favouriteEpisode.Id, followed.Item);
        Assert.Null(followed.ActivityAt);
        Assert.Equal(1, followed.NewCount);
    }

    [Fact]
    public void NewForYouPlaysTheShowsEpisodeInProgress()
    {
        var show = Guid.NewGuid();
        var inProgress = Episode(show, Ago(48));
        var arrived = Episode(show, added: Ago(2));
        var entry = Assert.IsType<VideoEntry>(Assert.Single(HomeMerge.New(Video(resume: [inProgress], latest: [arrived]), [], Now)));
        Assert.Equal(arrived.Id, entry.Item);
        Assert.Equal(inProgress.Id, entry.Play);
    }

    [Fact]
    public void NewForYouMixesManhwaByActivity()
    {
        var show = Guid.NewGuid();
        var reading = Series(Ago(1), fresh: ["11", "12"], newAt: Ago(3));
        var entries = HomeMerge.New(
            Video(played: [Episode(show, Ago(4))], latest: [Episode(show, added: Ago(2))]),
            [reading, Series(Ago(1))], Now);
        Assert.Equal(2, entries.Count);
        var manhwa = Assert.IsType<ManhwaEntry>(entries[0]);
        Assert.Equal(2, manhwa.NewCount);
        Assert.Equal(Ago(3), manhwa.NewAt);
        Assert.IsType<VideoEntry>(entries[1]);
    }

    private static VideoEntry Card(DateTime? activity, string key = "jellyfin:continue:aa") =>
        new("jellyfin:aa", key, activity, null, null, Guid.NewGuid(), null, false);

    [Fact]
    public void AHideLastsUntilNewActivityOnTheTitle()
    {
        var hide = new ContinueHide("jellyfin:aa", "jellyfin:continue:aa", Ago(2), Ago(1));
        Assert.True(hide.Covers(Card(Ago(2))));
        Assert.True(hide.Covers(Card(Ago(3))));
        Assert.False(hide.Covers(Card(Ago(1.9))));
        Assert.False(hide.Covers(Card(Ago(2)) with { TitleKey = "jellyfin:bb" }));
        // Without an activity time, the moment of the hide stands in.
        var bare = new ContinueHide("jellyfin:aa", "jellyfin:continue:aa", null, Ago(1));
        Assert.True(bare.Covers(Card(Ago(1))));
        Assert.False(bare.Covers(Card(Ago(0.5))));
        // An entry with no time stays hidden while it shows the same unit, whichever row's key the app sent.
        Assert.True(bare.Covers(Card(null)));
        Assert.True(new ContinueHide("jellyfin:aa", "jellyfin:aa", null, Ago(1)).Covers(Card(null)));
        Assert.False(bare.Covers(Card(null, "jellyfin:continue:bb")));
        Assert.True(hide.Covers(Card(null, "jellyfin:continue:bb")));
    }

    [Fact]
    public void ActivityIsComparedAtTheMillisecondsTheAppSendsBack()
    {
        var precise = Ago(2).AddTicks(4321);
        var entry = HomeMerge.Continue(Video(resume: [Movie(precise)]), []).Single();
        Assert.Equal(Ago(2), entry.ActivityAt);
        Assert.True(new ContinueHide(entry.TitleKey, entry.Key, Ago(2), Ago(1)).Covers(entry));
    }

    [Theory]
    [InlineData("jellyfin:4F0C2A9B-1D3E-4F5A-8B7C-6D5E4F3A2B1C", "jellyfin:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c")]
    [InlineData(" manhwa:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c ", "manhwa:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c")]
    [InlineData("movie:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c", null)]
    [InlineData("jellyfin:not-an-id", null)]
    [InlineData("jellyfin:", null)]
    [InlineData(null, null)]
    public void OnlyTheAppsTitleKeysAreTaken(string? value, string? expected) => Assert.Equal(expected, HomeHides.TitleKey(value));

    [Fact]
    public void HidesArePerUserKeptAcrossRestartsAndBounded()
    {
        var path = Path.Combine(_directory, "home-hides.json");
        var clock = new ManualClock();
        var hides = new HomeHides(path, clock, NullLogger.Instance);
        var (one, two) = (Guid.NewGuid(), Guid.NewGuid());
        for (var i = 0; i < HomeHides.Limit + 5; i++)
        {
            clock.Now = clock.Now.AddSeconds(1);
            Assert.True(hides.Hide(one, $"jellyfin:{i:x32}", "k", null));
        }
        Assert.True(hides.Hide(two, "manhwa:" + new string('a', 32), "k", Ago(1)));
        Assert.True(hides.Unhide(one, $"jellyfin:{HomeHides.Limit + 4:x32}"));
        Assert.False(hides.Unhide(one, $"jellyfin:{HomeHides.Limit + 4:x32}"));

        var reopened = new HomeHides(path, clock, NullLogger.Instance);
        var list = reopened.List(one);
        Assert.Equal(HomeHides.Limit - 1, list.Count);
        Assert.DoesNotContain(list, hide => hide.TitleKey == $"jellyfin:{0:x32}"); // the oldest went first
        var other = Assert.Single(reopened.List(two));
        Assert.Equal(Ago(1), other.ActivityAt);
        Assert.Equal(DateTimeKind.Utc, other.HiddenAt.Kind);
    }

    [Fact]
    public void UnreadableHidesHideNothing()
    {
        var path = Path.Combine(_directory, "home-hides.json");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, "{ not json");
        var hides = new HomeHides(path, new ManualClock(), NullLogger.Instance);
        Assert.Empty(hides.List(Guid.NewGuid()));
        Assert.False(hides.Hide(Guid.NewGuid(), "jellyfin:" + new string('a', 32), "k", null));
        Assert.Equal("{ not json", File.ReadAllText(path)); // left for inspection
    }
}
