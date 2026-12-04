using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using Jellyfin.Plugin.Adafin.Home;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>
/// The Home routes over real HTTP and MVC, with Jellyfin's library, TV and DTO services behind proxies that answer
/// only for the viewer: a movie and an episode in progress, a show's next up, a new episode, and a manhwa series.
/// </summary>
public sealed class HomeHttpTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-home-http-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new() { Now = new DateTimeOffset(Now) };
    private readonly User _viewer = new("viewer", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly User _outsider = new("outsider", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly Series _show = new() { Id = Guid.NewGuid(), Name = "A Show" };
    private readonly Series _other = new() { Id = Guid.NewGuid(), Name = "Another Show" };
    private readonly Movie _movie = new() { Id = Guid.NewGuid(), Name = "A Movie", DateCreated = Now.AddDays(-60) };
    private readonly Movie _fresh = new() { Id = Guid.NewGuid(), Name = "A Fresh Movie", DateCreated = Now.AddDays(-60) };
    private readonly Episode _watching;
    private readonly Episode _watched;
    private readonly Episode _next;
    private readonly Episode _arrived;
    private readonly Folder _library = new() { Id = Guid.NewGuid(), Name = "library", ParentId = Guid.NewGuid() };
    private readonly Folder _series = new() { Id = Guid.NewGuid(), Name = "A Manhwa", SortName = "a manhwa" };
    private readonly Book _chapter;
    private readonly Dictionary<Guid, UserItemData> _data = [];
    private readonly List<InternalItemsQuery> _queries = [];
    private readonly List<DtoOptions> _dtoOptions = [];
    private EventHandler<UserDataSaveEventArgs>? _saved;
    private bool _enabled = true;
    private bool _continueWatching;
    private PlaybackTracker _tracker = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public HomeHttpTests()
    {
        _watching = new Episode { Id = Guid.NewGuid(), Name = "Episode 2", SeriesId = _other.Id, DateCreated = Now.AddDays(-60) };
        _watched = new Episode { Id = Guid.NewGuid(), Name = "Episode 1", SeriesId = _show.Id, DateCreated = Now.AddDays(-60) };
        _next = new Episode { Id = Guid.NewGuid(), Name = "Episode 2", SeriesId = _show.Id, DateCreated = Now.AddDays(-60) };
        _arrived = new Episode { Id = Guid.NewGuid(), Name = "Episode 3", SeriesId = _show.Id, DateCreated = Now.AddHours(-2) };
        _series.ParentId = _library.Id;
        _chapter = new Book { Id = Guid.NewGuid(), Name = "Chapter 1", Path = Path.Combine(_directory, "library", "A Manhwa", "Chapter 1.cbz"), ParentId = _series.Id, DateCreated = Now.AddDays(-5) };
        _series.ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = Path.Combine(_directory, "folder.jpg"), DateModified = Now }];
        Played(_movie, hours: 5, position: 600);
        Played(_watching, hours: 1, position: 300);
        Played(_watched, hours: 3, played: true);
        Played(_chapter, hours: 4, position: 20_000);
        _data[_fresh.Id] = new UserItemData { Key = "fresh", PlaybackPositionTicks = 0 };
    }

    private void Played(BaseItem item, double hours, long position = 0, bool played = false) =>
        _data[item.Id] = new UserItemData
        {
            Key = item.Id.ToString("N"), PlaybackPositionTicks = position, Played = played, LastPlayedDate = Now.AddHours(-hours),
        };

    private bool Sees(User? user) => user?.Id == _viewer.Id;

    public async Task InitializeAsync()
    {
        TestImages.Cbz(_chapter.Path, ("001.jpg", TestImages.Page(720, 1000)), ("002.jpg", TestImages.Page(720, 1000)), ("003.jpg", TestImages.Page(720, 1000)));
        var library = Proxy<ILibraryManager>.Make((method, arguments) => method.Name switch
        {
            "GetItemList" => Query((InternalItemsQuery)arguments![0]!),
            "GetItemIds" => Sees(((InternalItemsQuery)arguments![0]!).User) ? new List<Guid> { _other.Id } : new List<Guid>(),
            "GetItemById" when arguments!.Length == 1 => new BaseItem[] { _library, _series, _chapter }.FirstOrDefault(item => item.Id == (Guid)arguments[0]!),
            "GetPeople" => new List<PersonInfo>(),
            _ => throw new InvalidOperationException("Unexpected library call: " + method.Name),
        });
        var tv = Proxy<ITVSeriesManager>.Make((method, arguments) =>
        {
            var query = (NextUpQuery)arguments![0]!;
            Assert.Equal(_clock.Now.UtcDateTime.AddDays(-90), query.NextUpDateCutoff);
            Assert.False(query.EnableResumable);
            return new QueryResult<BaseItem>(Sees(query.User) ? [_next] : []);
        });
        var userData = Proxy<IUserDataManager>.Make((method, arguments) => method.Name switch
        {
            "GetUserDataBatch" => ((IReadOnlyList<BaseItem>)arguments![0]!).ToDictionary(item => item.Id, item => _data[item.Id]),
            "GetUserData" => _data[((BaseItem)arguments![1]!).Id],
            "GetResumeUserData" => null,
            "add_UserDataSaved" => _saved += (EventHandler<UserDataSaveEventArgs>)arguments![0]!,
            _ => throw new InvalidOperationException("Unexpected user-data call: " + method.Name),
        });
        var dto = Proxy<IDtoService>.Make((method, arguments) =>
        {
            Assert.Equal("GetBaseItemDtos", method.Name);
            Assert.Equal(_viewer.Id, ((User)arguments![2]!).Id);
            _dtoOptions.Add((DtoOptions)arguments[1]!);
            return ((IReadOnlyList<BaseItem>)arguments[0]!).Select(item => new BaseItemDto
            {
                Id = item.Id, Name = item.Name, SeriesId = (item as Episode)?.SeriesId,
                UserData = new UserItemDataDto { PlaybackPositionTicks = _data.GetValueOrDefault(item.Id)?.PlaybackPositionTicks ?? 0, Key = "k", ItemId = item.Id },
            }).ToList();
        });
        var images = Proxy<IImageProcessor>.Make((method, _) => method.Name == "GetImageCacheTag" ? "cover-tag" : throw new InvalidOperationException(method.Name));
        var users = Proxy<IUserManager>.Make((method, arguments) => method.Name == "GetUserById"
            ? new[] { _viewer, _outsider }.FirstOrDefault(user => user.Id == (Guid)arguments![0]!)
            : throw new InvalidOperationException(method.Name));
        var paths = Proxy<IApplicationPaths>.Make((method, _) => method.Name == "get_DataPath" ? _directory : null);
        var continueWatching = new ContinueWatchingSwitch(() => _continueWatching);
        _tracker = new PlaybackTracker(paths, userData, _clock, NullLogger<PlaybackTracker>.Instance, continueWatching);
        var tiles = new TileService(new TileCache(Path.Combine(_directory, "tiles"), () => 1L << 30, TimeProvider.System, NullLogger.Instance), 1, NullLogger.Instance);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(new HomeSwitch(() => _enabled));
        builder.Services.AddSingleton(new HomeHides(Path.Combine(_directory, "home-hides.json"), _clock, NullLogger.Instance));
        builder.Services.AddSingleton(provider => new HomeFeedService(library, tv, userData, dto,
            new ManhwaCatalog(library, userData, images), new ManhwaSwitch(() => true, () => false), tiles,
            _tracker, continueWatching, provider.GetRequiredService<HomeHides>(), _clock));
        builder.Services.AddControllers().AddApplicationPart(typeof(HomeController).Assembly);
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _client = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_directory, recursive: true);
    }

    private List<BaseItem> Query(InternalItemsQuery query)
    {
        lock (_queries) _queries.Add(query); // the lookups run at once
        if (!Sees(query.User)) return [];
        if (query.IncludeItemTypes.SequenceEqual([BaseItemKind.Book])) return [_chapter];
        if (query.IsResumable == true)
        {
            var resume = new BaseItem[] { _watching, _movie, _fresh }.Where(item => _data[item.Id].PlaybackPositionTicks > 0 || item == _fresh);
            return resume.Take(query.Limit ?? int.MaxValue).ToList();
        }
        if (query.IsPlayed == true) return [_watched];
        if (query.IsPlayed == false) return [_arrived];
        throw new InvalidOperationException("Unexpected query.");
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, User? user, string? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (user is not null) request.Headers.Add(TestAuthentication.Header, user.Id.ToString());
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await _client.SendAsync(request);
    }

    private async Task<JsonArray> Entries(string feed, User? user = null)
    {
        using var response = await Send(HttpMethod.Get, "/adafin/v1/home/" + feed, user ?? _viewer);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.True(response.Headers.CacheControl.NoCache);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["entries"]!.AsArray();
    }

    private static string Id(Guid id) => id.ToString("N");

    private static string? Shown(JsonNode? entry) =>
        (string?)entry!["item"]?["Id"] ?? (string?)entry["series"]?["id"];

    [Fact]
    public async Task ContinueMergesVideoNextUpAndManhwaNewestFirst()
    {
        var entries = await Entries("continue");
        // Episode in progress (1 h), the show's next up (its last watch, 3 h), manhwa (4 h), movie (5 h), an unplayed resume.
        Assert.Equal([Id(_watching.Id), Id(_next.Id), Id(_series.Id), Id(_movie.Id), Id(_fresh.Id)], entries.Select(Shown));
        Assert.Equal(["jellyfin", "jellyfin", "manhwa", "jellyfin", "jellyfin"], entries.Select(entry => (string)entry!["kind"]!));

        var watching = entries[0]!.AsObject();
        Assert.Equal("2026-12-04T11:00:00.000Z", (string)watching["activityAt"]!);
        Assert.Equal(Id(_other.Id), (string)watching["item"]!["SeriesId"]!);
        Assert.Equal(300, (long)watching["item"]!["UserData"]!["PlaybackPositionTicks"]!);
        Assert.False(watching.ContainsKey("play")); // the app plays the item itself
        Assert.False(watching.ContainsKey("nextUp"));
        Assert.True((bool)entries[1]!["nextUp"]!);
        Assert.Equal("2026-12-04T09:00:00.000Z", (string)entries[1]!["activityAt"]!);

        var series = entries[2]!["series"]!;
        Assert.Equal("A Manhwa", (string)series["title"]!);
        Assert.Equal(Id(_chapter.Id), (string)series["resume"]!["chapterId"]!);
        Assert.Equal(2, (int)series["resume"]!["page"]!);
        Assert.Equal(3, (int)series["resume"]!["pages"]!);
        Assert.Equal("cover-tag", (string)series["cover"]!["tag"]!);
        Assert.False(entries[4]!.AsObject().ContainsKey("activityAt"));

        var options = Assert.Single(_dtoOptions); // one DTO pass for the whole feed
        Assert.Equal([ItemFields.DateCreated, ItemFields.PrimaryImageAspectRatio], options.Fields);
        Assert.True(options.EnableUserData);
        Assert.Equal(1, options.ImageTypeLimit);
    }

    [Fact]
    public async Task NewForYouCountsTheShowsArrivalAndPlaysItsNextUp()
    {
        var entry = Assert.Single(await Entries("new"))!;
        Assert.Equal("jellyfin", (string)entry["kind"]!);
        Assert.Equal(Id(_arrived.Id), (string)entry["item"]!["Id"]!);
        Assert.Equal(Id(_next.Id), (string)entry["play"]!["Id"]!);
        Assert.Equal(1, (int)entry["newCount"]!);
        Assert.Equal("2026-12-04T10:00:00.000Z", (string)entry["newAt"]!);
        Assert.Equal("2026-12-04T09:00:00.000Z", (string)entry["activityAt"]!);
        var latest = _queries.Single(query => query.IsPlayed == false);
        Assert.Equal(Now.AddDays(-30), latest.MinDateCreated);
        Assert.Equal(HomeFeedService.LatestLimit, latest.Limit);
    }

    [Fact]
    public async Task BothFeedsShareOneSetOfLookupsUntilTheUsersDataChanges()
    {
        await Entries("continue");
        await Entries("new");
        Assert.Single(_queries, query => query.IsResumable == true);
        // A watch elsewhere drops the shared lookups at once.
        _saved!.Invoke(null, new UserDataSaveEventArgs { UserId = _viewer.Id, Item = _movie, UserData = _data[_movie.Id], Keys = [] });
        await Entries("continue");
        Assert.Equal(2, _queries.Count(query => query.IsResumable == true));
        // And they last only a moment.
        _clock.Now = _clock.Now.AddSeconds(3);
        await Entries("continue");
        Assert.Equal(3, _queries.Count(query => query.IsResumable == true));
    }

    [Fact]
    public async Task AHiddenTitleLeavesContinueOnlyForItsUserUntilNewActivity()
    {
        var hide = $$"""{ "titleKey": "jellyfin:{{_other.Id}}", "key": "jellyfin:continue:{{Id(_watching.Id)}}", "activityAt": "2026-12-04T11:00:00.000Z" }""";
        using (var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/hide", _viewer, hide))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain(Id(_watching.Id), (await Entries("continue")).Select(Shown));
        // Another user's hides never touch the viewer's feed, and the outsider sees nothing of the viewer's library.
        using (var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/hide", _outsider,
                   $$"""{ "titleKey": "jellyfin:{{Id(_movie.Id)}}", "key": "k" }"""))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(Id(_movie.Id), (await Entries("continue")).Select(Shown));
        Assert.Empty(await Entries("continue", _outsider));
        Assert.Empty(await Entries("new", _outsider));

        // Watching further brings it back.
        Played(_watching, hours: 0.5, position: 900);
        _clock.Now = _clock.Now.AddSeconds(3);
        Assert.Contains(Id(_watching.Id), (await Entries("continue")).Select(Shown));

        // Hidden again, then put back by an undo.
        using (var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/hide", _viewer,
                   $$"""{ "titleKey": "jellyfin:{{_other.Id}}", "key": "jellyfin:continue:{{Id(_watching.Id)}}" }"""))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.DoesNotContain(Id(_watching.Id), (await Entries("continue")).Select(Shown));
        using (var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/unhide", _viewer, $$"""{ "titleKey": "jellyfin:{{Id(_other.Id)}}" }"""))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Contains(Id(_watching.Id), (await Entries("continue")).Select(Shown));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("""{ "titleKey": "jellyfin:nope", "key": "k" }""")]
    [InlineData("""{ "titleKey": "jellyfin:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c" }""")]
    [InlineData("""{ "titleKey": "jellyfin:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c", "key": "k", "activityAt": "yesterday" }""")]
    [InlineData("""{ "titleKey": "jellyfin:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c", "key": "k", "activityAt": 5 }""")]
    public async Task AMalformedHideIsABadRequest(string body)
    {
        using var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/hide", _viewer, body);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnOversizedHideIsABadRequest()
    {
        var key = new string('k', 5000);
        using var response = await Send(HttpMethod.Post, "/adafin/v1/home/continue/hide", _viewer,
            $$"""{ "titleKey": "jellyfin:4f0c2a9b1d3e4f5a8b7c6d5e4f3a2b1c", "key": "{{key}}" }""");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TheContinueWatchingRuleKeepsANewTryOutOfTheFeed()
    {
        _continueWatching = true;
        var session = new SessionInfo(null!, NullLogger.Instance) { Id = "device", UserId = _viewer.Id };
        await _tracker.OnEvent(new PlaybackStartEventArgs { Item = _fresh, Users = [_viewer], Session = session, PlaySessionId = "one" });
        Assert.DoesNotContain(Id(_fresh.Id), (await Entries("continue")).Select(Shown));
        Assert.Null(_queries.Single(query => query.IsResumable == true).Limit); // filtered before the limit

        _continueWatching = false;
        _clock.Now = _clock.Now.AddSeconds(3);
        Assert.Contains(Id(_fresh.Id), (await Entries("continue")).Select(Shown));
    }

    [Fact]
    public async Task SwitchedOffEveryRouteIsNotFoundAndAnonymousCallersAreRefused()
    {
        foreach (var (method, path) in new[]
                 {
                     (HttpMethod.Get, "continue"), (HttpMethod.Get, "new"), (HttpMethod.Post, "continue/hide"), (HttpMethod.Post, "continue/unhide"),
                 })
        {
            using var anonymous = await Send(method, "/adafin/v1/home/" + path, null, "{}");
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        }
        _enabled = false;
        foreach (var (method, path) in new[] { (HttpMethod.Get, "continue"), (HttpMethod.Get, "new"), (HttpMethod.Post, "continue/hide") })
        {
            using var off = await Send(method, "/adafin/v1/home/" + path, _viewer, "{}");
            Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
        }
    }

    [Fact]
    public void EveryHomeRouteNeedsJellyfinAuthentication()
    {
        Assert.NotNull(typeof(HomeController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.DoesNotContain(typeof(HomeController).GetMethods(), method => method.GetCustomAttribute<AllowAnonymousAttribute>() is not null);
        Assert.Equal("adafin/v1/home", typeof(HomeController).GetCustomAttribute<RouteAttribute>()!.Template);
    }
}
