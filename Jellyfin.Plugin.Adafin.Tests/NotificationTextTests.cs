using Jellyfin.Plugin.Adafin.Notifications;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class NotificationTextTests
{
    private static readonly Guid Show = Guid.NewGuid();

    private static News Episode(int? season, int? number, string? name = null, Guid? show = null, string showName = "A Show") =>
        new(NewsKind.Episode, Guid.NewGuid(), show ?? Show, showName) { Season = season, Number = number, Name = name };

    private static News Chapter(string? number) => new(NewsKind.Chapter, Guid.NewGuid(), Show, "A Manhwa") { Chapter = number };

    [Theory]
    [InlineData(2, 5, "Fishes", "New episode: S2 E5, Fishes")]
    [InlineData(2, 5, "Episode 5", "New episode: S2 E5")]
    [InlineData(2, 5, null, "New episode: S2 E5")]
    [InlineData(null, null, "Fishes", "New episode: Fishes")]
    [InlineData(null, null, null, "New episode")]
    public void OneEpisodeSaysWhichAndOpensIt(int? season, int? number, string? name, string expected)
    {
        var episode = Episode(season, number, name);
        var message = Assert.Single(NotificationText.For([episode]));
        Assert.Equal("A Show", message.Title);
        Assert.Equal(expected, message.Body);
        Assert.Equal("Episode", (string)message.Data["type"]!);
        Assert.Equal(episode.Item.ToString("N"), (string)message.Data["id"]!);
        Assert.Equal(Show.ToString("N"), (string)message.Data["seriesId"]!);
    }

    [Fact]
    public void EpisodesOfOneSeasonAreOneMessageThatOpensTheSeason()
    {
        var message = Assert.Single(NotificationText.For([Episode(2, 1), Episode(2, 2), Episode(2, 3)]));
        Assert.Equal("3 new episodes in season 2", message.Body);
        Assert.Equal(2, (int)message.Data["seasonIndex"]!);
        Assert.False(message.Data.ContainsKey("id"));
    }

    [Fact]
    public void EpisodesOfSeveralSeasonsOpenTheShow()
    {
        var message = Assert.Single(NotificationText.For([Episode(1, 1), Episode(2, 1)]));
        Assert.Equal("2 new episodes", message.Body);
        Assert.False(message.Data.ContainsKey("seasonIndex"));
    }

    [Theory]
    [InlineData("Chapter 42 is out", "42")]
    [InlineData("Chapters 41 and 42.5 are out", "42.5", "41")]
    [InlineData("Chapters 9–11 are out", "11", "9", "10")]
    [InlineData("3 new chapters", "9", "10", "12")]
    [InlineData("2 new chapters", "9", null)]
    public void ChaptersSayWhichWithoutClaimingOnesThatAreMissing(string expected, params string?[] numbers)
    {
        var message = Assert.Single(NotificationText.For(numbers.Select(Chapter)));
        Assert.Equal(expected, message.Body);
        Assert.Equal("Chapter", (string)message.Data["type"]!);
        Assert.Equal(Show.ToString("N"), (string)message.Data["seriesId"]!);
    }

    [Fact]
    public void AChapterWithoutANumberIsStillNews() =>
        Assert.Equal("A new chapter is out", Assert.Single(NotificationText.For([Chapter(null)])).Body);

    [Fact]
    public void ManySeriesAtOnceAreOneMessage()
    {
        var news = new[] { "Delta", "Alpha", "Charlie", "Bravo", "Echo" }.Select(name => Episode(1, 1, null, Guid.NewGuid(), name));
        var message = Assert.Single(NotificationText.For(news));
        Assert.Equal("New episodes in 5 shows", message.Title);
        Assert.Equal("Alpha, Bravo, Charlie and 2 more", message.Body);
        Assert.False(message.AboutSeries);
    }

    [Fact]
    public void ThreeSeriesAtOnceAreToldApart() =>
        Assert.Equal(3, NotificationText.For(new[] { "A", "B", "C" }.Select(name => Episode(1, 1, null, Guid.NewGuid(), name))).Count);

    [Fact]
    public void LongTextIsCutBetweenCharacters()
    {
        var message = NotificationText.Request("available", new string('a', 98) + "😀😀", "movie", null)!;
        Assert.Equal(new string('a', 98) + "…", message.Title);
    }

    [Theory]
    [InlineData("available", "movie", "Your request is ready to watch", "Movie", "id")]
    [InlineData("available", "tv", "Your request is ready to watch", "Episode", "seriesId")]
    [InlineData("available", "manhwa", "Your request is ready to read", "Chapter", "seriesId")]
    [InlineData("declined", "movie", "Your request was declined", "Movie", "id")]
    public void ARequestSaysWhatBecameOfItAndOpensTheTitle(string outcome, string mediaType, string body, string type, string key)
    {
        var item = Guid.NewGuid();
        var message = NotificationText.Request(outcome, "A Title", mediaType, item)!;
        Assert.Equal(body, message.Body);
        Assert.Equal(type, (string)message.Data["type"]!);
        Assert.Equal(item.ToString("N"), (string)message.Data[key]!);
        Assert.Empty(NotificationText.Request(outcome, "A Title", mediaType, null)!.Data);
    }
}
