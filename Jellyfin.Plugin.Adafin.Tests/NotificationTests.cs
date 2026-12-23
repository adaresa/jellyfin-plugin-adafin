using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Data.Queries;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Entities.Security;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Data;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Notifications;
using MediaBrowser.Common.Api;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Devices;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>
/// Notifications end to end: the routes over real HTTP and MVC, library events in, and what reaches the push service
/// out, with Jellyfin's services behind proxies and the push service played by <see cref="PushService"/>.
/// </summary>
public sealed class NotificationTests : IAsyncLifetime
{
    /// <summary>Expo's push service: takes messages, and answers as told.</summary>
    private sealed class PushService : HttpMessageHandler
    {
        public List<JsonObject> Sent { get; } = [];
        public int Requests { get; private set; }
        public Queue<HttpStatusCode> Trouble { get; } = new();
        public HashSet<string> Gone { get; } = [];
        public HashSet<string> Foreign { get; } = [];
        public Dictionary<string, string> Receipts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Trouble.TryDequeue(out var trouble)) return new HttpResponseMessage(trouble);
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            if (request.RequestUri == ExpoPush.ReceiptsUrl)
            {
                var receipts = new JsonObject();
                foreach (var id in body["ids"]!.AsArray().Select(id => (string)id!))
                {
                    if (Receipts.TryGetValue(id, out var error))
                        receipts[id] = error == "ok" ? new JsonObject { ["status"] = "ok" } : Error(error);
                }
                return Answer(new JsonObject { ["data"] = receipts });
            }
            Assert.Equal(ExpoPush.SendUrl, request.RequestUri);
            var messages = body.AsArray().Select(message => message!.AsObject()).ToArray();
            if (messages.Any(message => Foreign.Contains((string)message["to"]!)))
                return Answer(new JsonObject { ["errors"] = new JsonArray(new JsonObject { ["code"] = "PUSH_TOO_MANY_EXPERIENCE_IDS" }) }, HttpStatusCode.BadRequest);
            var tickets = new JsonArray();
            foreach (var message in messages)
            {
                if (Gone.Contains((string)message["to"]!))
                {
                    tickets.Add(Error("DeviceNotRegistered"));
                    continue;
                }
                Sent.Add(message);
                tickets.Add(new JsonObject { ["status"] = "ok", ["id"] = "ticket-" + Sent.Count });
            }
            return Answer(new JsonObject { ["data"] = tickets });
        }

        private static JsonObject Error(string error) =>
            new() { ["status"] = "error", ["message"] = "no", ["details"] = new JsonObject { ["error"] = error } };

        private static HttpResponseMessage Answer(JsonObject body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private const string Token = "ExponentPushToken[viewer-phone]";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-notifications-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new();
    private readonly User _viewer = new("viewer", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly User _other = new("other", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly Folder _shows = new() { Id = Guid.NewGuid(), Name = "Shows" };
    private readonly Folder _movies = new() { Id = Guid.NewGuid(), Name = "Movies" };
    private readonly Series _watched = new() { Id = Guid.NewGuid(), Name = "A Watched Show" };
    private readonly Series _favorite = new() { Id = Guid.NewGuid(), Name = "A Favorite Show" };
    private readonly Series _stranger = new() { Id = Guid.NewGuid(), Name = "A Stranger" };
    private readonly Folder _books = new() { Id = Guid.NewGuid(), Name = "Manhwa", ParentId = Guid.NewGuid() };
    private readonly Folder _manhwa;
    private readonly Dictionary<Guid, BaseItem> _items = [];
    private readonly HashSet<Guid> _hidden = [];
    private readonly Dictionary<Guid, UserItemData> _data = [];
    private readonly HashSet<Guid> _signedOut = [];
    private readonly PushService _push = new();
    private bool _enabled = true;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private NotificationService _service = null!;
    private NotificationStore _store = null!;
    private ExpoPush _expo = null!;
    private ILibraryManager _library = null!;

    public NotificationTests()
    {
        _manhwa = new Folder { Id = Guid.NewGuid(), Name = "A Manhwa", SortName = "a manhwa", ParentId = _books.Id };
        foreach (var item in new BaseItem[] { _watched, _favorite, _stranger, _books, _manhwa }) _items[item.Id] = item;
        _data[_favorite.Id] = new UserItemData { Key = "f", IsFavorite = true };
    }

    private string StatePath => Path.Combine(_directory, "notifications.json");

    private BaseItem? Seen(Guid id, User? user) =>
        user?.Id == _viewer.Id && !_hidden.Contains(id) || user is null ? _items.GetValueOrDefault(id) : null;

    public async Task InitializeAsync()
    {
        _library = Proxy<ILibraryManager>.Make((method, arguments) => method.Name switch
        {
            "GetItemById" => Seen((Guid)arguments![0]!, arguments.Length > 1 ? (User?)arguments[1] : null),
            "GetItemIds" => Ids((InternalItemsQuery)arguments![0]!),
            "GetItemList" => _items.Values.Where(item => item is Book && item.ParentId == ((InternalItemsQuery)arguments![0]!).ParentId).ToList(),
            "GetPeople" => new List<PersonInfo>(),
            "GetUserRootFolder" => new TestRoot([_shows, _movies]),
            "GetCollectionFolders" => new List<Folder> { arguments![0] is Movie ? _movies : _shows },
            "add_ItemAdded" or "remove_ItemAdded" or "add_ItemRemoved" or "remove_ItemRemoved" => null,
            _ => throw new InvalidOperationException("Unexpected library call: " + method.Name),
        });
        UserItemData Data(BaseItem item) => _data.GetValueOrDefault(item.Id) ?? new UserItemData { Key = "none" };
        var userData = Proxy<IUserDataManager>.Make((method, arguments) => method.Name switch
        {
            "GetUserData" => Data((BaseItem)arguments![1]!),
            "GetUserDataBatch" => ((IReadOnlyList<BaseItem>)arguments![0]!).ToDictionary(item => item.Id, Data),
            "add_UserDataSaved" => null,
            _ => throw new InvalidOperationException("Unexpected user-data call: " + method.Name),
        });
        var users = Proxy<IUserManager>.Make((method, arguments) => method.Name == "GetUserById"
            ? new[] { _viewer, _other }.FirstOrDefault(user => user.Id == (Guid)arguments![0]!)
            : throw new InvalidOperationException(method.Name));
        var devices = Proxy<IDeviceManager>.Make((method, arguments) =>
        {
            Assert.Equal("GetDevices", method.Name);
            var query = (DeviceQuery)arguments![0]!;
            Device[] found = _signedOut.Contains(query.UserId!.Value) ? [] : [new Device(query.UserId.Value, "Adafin", "1", "Phone", query.DeviceId!)];
            return new QueryResult<Device>(found);
        });
        var images = Proxy<IImageProcessor>.Make((method, _) => throw new InvalidOperationException(method.Name));
        var paths = Proxy<IApplicationPaths>.Make((method, _) => method.Name == "get_DataPath" ? _directory : null);
        var continueWatching = new ContinueWatchingSwitch(() => false);
        var tracker = new PlaybackTracker(paths, userData, _clock, NullLogger<PlaybackTracker>.Instance, continueWatching);
        var rule = new ContinueRule(tracker, _library, users, userData, NullLogger<ContinueRule>.Instance);
        var catalog = new ManhwaCatalog(_library, userData, images);
        var manhwa = new ManhwaSwitch(() => true, () => false);
        var switches = new NotificationSwitch(() => _enabled, () => true);
        _store = new NotificationStore(StatePath, _clock, NullLogger.Instance);
        _expo = new ExpoPush(() => new HttpClient(_push, disposeHandler: false), _store, _clock, NullLogger.Instance) { Waits = [TimeSpan.Zero, TimeSpan.Zero] };
        var audience = new NotificationAudience(_library, users, userData, devices, catalog, manhwa, rule, continueWatching);
        _service = new NotificationService(_library, _store, audience, _expo, switches, catalog, _clock, NullLogger<NotificationService>.Instance);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policies.RequiresElevation, policy => policy.RequireRole("Administrator")));
        builder.Services.AddSingleton(users).AddSingleton(_store).AddSingleton(audience).AddSingleton(_service).AddSingleton(_expo)
            .AddSingleton(switches).AddSingleton(manhwa).AddSingleton<TimeProvider>(_clock);
        builder.Services.AddControllers().AddApplicationPart(typeof(NotificationsController).Assembly);
        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        _client = new HttpClient { BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    /// <summary>The rule's look-ups: whether the viewer played an episode of a show.</summary>
    private List<Guid> Ids(InternalItemsQuery query)
    {
        Assert.Equal([BaseItemKind.Episode], query.IncludeItemTypes);
        return query.IsPlayed == true && query.AncestorIds.Contains(_watched.Id) ? [Guid.NewGuid()] : [];
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, User? user, string? body = null, bool admin = false, string? device = null)
    {
        using var request = new HttpRequestMessage(method, "/adafin/v1/notifications/" + path);
        if (user is not null) request.Headers.Add(TestAuthentication.Header, user.Id.ToString());
        if (admin) request.Headers.Add("X-Test-Admin", "1");
        if (device is not null) request.Headers.Add("X-Test-Device", device);
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return await _client.SendAsync(request);
    }

    private async Task<HttpStatusCode> Status(HttpMethod method, string path, User? user, string? body = null, bool admin = false, string? device = null)
    {
        using var response = await Send(method, path, user, body, admin, device);
        return response.StatusCode;
    }

    private async Task<JsonNode> Mine(HttpMethod? method = null, string path = "mine", string? body = null)
    {
        using var response = await Send(method ?? HttpMethod.Get, path, _viewer, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private async Task Register(User? user = null, string token = Token, string device = "phone")
    {
        var body = $$"""{ "token": "{{token}}", "deviceId": "{{device}}", "userId": "someone-else", "language": "en", "capabilities": { "channels": 1, "categories": 1 } }""";
        Assert.Equal(HttpStatusCode.NoContent, await Status(HttpMethod.Post, "device", user ?? _viewer, body, device: device));
    }

    private Episode Episode(Series show, int number, int season = 1)
    {
        var episode = new Episode
        {
            Id = Guid.NewGuid(), Name = "Name " + number, SeriesId = show.Id, SeriesName = show.Name, ParentIndexNumber = season, IndexNumber = number,
            Path = $"/shows/{show.Name}/{season}x{number}.mkv",
        };
        _items[episode.Id] = episode;
        return episode;
    }

    private Movie Movie(string name)
    {
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, ProductionYear = 2026, Path = "/movies/" + name + ".mkv" };
        _items[movie.Id] = movie;
        return movie;
    }

    private Book Chapter(int number, bool read = false)
    {
        var chapter = new Book { Id = Guid.NewGuid(), Name = "Chapter " + number, Path = $"/books/A Manhwa/Chapter {number:0000}.cbz", ParentId = _manhwa.Id };
        _items[chapter.Id] = chapter;
        if (read) _data[chapter.Id] = new UserItemData { Key = "c" + number, Played = true };
        return chapter;
    }

    private void Added(params BaseItem[] items)
    {
        foreach (var item in items) _service.OnAdded(null, new ItemChangeEventArgs { Item = item });
    }

    private async Task Later(TimeSpan time)
    {
        _clock.Now += time;
        await _service.TickAsync(default);
    }

    private Task Settle() => Later(NotificationService.Settle);

    private string[] Told() => _push.Sent.Select(message => (string)message["title"]! + ": " + (string)message["body"]!).ToArray();

    // Who and what

    [Fact]
    public async Task ByDefaultAPersonHearsOfShowsTheyWatchOrFavorAndOfManhwaTheyRead()
    {
        await Register();
        Chapter(41, read: true);
        Added(Episode(_watched, 5), Episode(_favorite, 1), Episode(_stranger, 1), Movie("A Movie"), Chapter(42));
        await Settle();
        Assert.Equal(["A Favorite Show: New episode: S1 E1, Name 1", "A Manhwa: Chapter 42 is out", "A Watched Show: New episode: S1 E5, Name 5"], Told().Order());
        var message = _push.Sent[0];
        Assert.Equal(Token, (string)message["to"]!);
        Assert.Equal("new-content", (string)message["channelId"]!);
        Assert.Equal("episode", (string)message["categoryId"]!);
    }

    [Fact]
    public async Task EverythingNewIsToldOnceAskedForExceptFromLibrariesTurnedOff()
    {
        await Register();
        await Mine(HttpMethod.Put, body: $$"""{ "events": { "itemAdded": true, "unknown": true }, "mutedLibraries": ["{{_movies.Id}}"], "follow": { "favorites": true, "started": true } }""");
        Added(Episode(_stranger, 1), Movie("A Movie"));
        await Settle();
        Assert.Equal(["A Stranger: New episode: S1 E1, Name 1"], Told());
    }

    [Fact]
    public async Task NobodyHearsOfWhatTheyCannotOpenHaveSeenOrTurnedOff()
    {
        await Register();
        await Register(_other, "ExponentPushToken[other-phone]", "other-phone"); // sees nothing here
        var (hidden, seen) = (Episode(_watched, 1), Episode(_watched, 2));
        _hidden.Add(hidden.Id);
        _data[seen.Id] = new UserItemData { Key = "s", Played = true };
        await Mine(HttpMethod.Post, $"mine/shows/{_favorite.Id:N}/mute");
        Added(hidden, seen, Episode(_favorite, 1));
        await Settle();
        Assert.Empty(_push.Sent);
    }

    [Fact]
    public async Task AChapterBehindTheReaderOrOfAnUnreadSeriesIsNotNews()
    {
        await Register();
        var first = Chapter(1);
        Added(first);
        await Settle();
        Chapter(10, read: true);
        Added(Chapter(5));
        await Later(NotificationService.Between);
        Assert.Empty(_push.Sent);
    }

    [Fact]
    public async Task PausedDisabledAndSignedOutPeopleAreLeftAlone()
    {
        await Register();
        await Mine(HttpMethod.Post, "mine/pause", """{ "hours": 1 }""");
        Added(Episode(_watched, 1));
        await Settle();
        Assert.Empty(_push.Sent);

        _clock.Now += TimeSpan.FromHours(1); // the pause ends by itself
        Assert.Null((await Mine())["pause"]);
        _signedOut.Add(_viewer.Id);
        Added(Episode(_watched, 2));
        await Settle();
        _signedOut.Clear();
        _viewer.SetPermission(PermissionKind.IsDisabled, true);
        Added(Episode(_watched, 3));
        await Later(NotificationService.Between);
        Assert.Empty(_push.Sent);
    }

    // When

    [Fact]
    public async Task ASeasonThatArrivesInPiecesIsOneMessageThenOneAnHourLater()
    {
        await Register();
        Added(Episode(_watched, 1));
        await Later(TimeSpan.FromMinutes(2));
        Added(Episode(_watched, 2));
        await Later(TimeSpan.FromMinutes(2));
        Assert.Empty(_push.Sent); // still arriving
        await Later(TimeSpan.FromMinutes(1));
        Assert.Equal(["A Watched Show: 2 new episodes in season 1"], Told());

        Added(Episode(_watched, 3));
        await Later(TimeSpan.FromMinutes(5));
        Added(Episode(_watched, 4), Episode(_favorite, 1)); // another show doesn't wait for this one
        await Later(TimeSpan.FromMinutes(5));
        Assert.Equal(2, _push.Sent.Count);
        await Later(TimeSpan.FromMinutes(50));
        Assert.Equal("A Watched Show: 2 new episodes in season 1", Told()[2]);
        await Later(NotificationService.Between);
        Assert.Equal(3, _push.Sent.Count);
    }

    [Fact]
    public async Task ALibraryThatKeepsGrowingIsToldOfAfterAQuarterOfAnHour()
    {
        await Register();
        for (var i = 1; i <= 15; i++)
        {
            Added(Episode(_watched, i));
            await Later(TimeSpan.FromMinutes(1));
        }
        Assert.Single(_push.Sent);
    }

    [Fact]
    public async Task AReplacedFileOrAReturningDriveIsNotNews()
    {
        await Register();
        var old = Episode(_watched, 1);
        _items.Remove(old.Id);
        _service.OnRemoved(null, new ItemChangeEventArgs { Item = old });
        Added(Episode(_watched, 1), Episode(_watched, 2));
        await Settle();
        Assert.Equal(["A Watched Show: New episode: S1 E2, Name 2"], Told());
    }

    [Fact]
    public async Task AnItemReplacedBeforeItWasToldIsStillNews()
    {
        await Register();
        var first = Episode(_watched, 1);
        Added(first);
        _items.Remove(first.Id);
        _service.OnRemoved(null, new ItemChangeEventArgs { Item = first });
        Added(Episode(_watched, 1));
        await Settle();
        Assert.Single(_push.Sent);
    }

    [Fact]
    public async Task WhatWaitedWhenJellyfinStoppedIsToldAfterTheRestart()
    {
        await Register();
        Added(Episode(_watched, 1));
        await _service.StopAsync(default);
        Assert.Single(new NotificationStore(StatePath, _clock, NullLogger.Instance).Take().Waiting);
        Assert.Empty(new NotificationStore(StatePath, _clock, NullLogger.Instance).Take().Waiting);
    }

    [Fact]
    public async Task WhatWasToldIsStillKnownAfterTheRestart()
    {
        await Register();
        Added(Episode(_watched, 1));
        await Settle();
        await _service.StopAsync(default);
        Assert.Equal([$"e|{_watched.Id:N}|1|1"], new NotificationStore(StatePath, _clock, NullLogger.Instance).Take().Known.Keys);
    }

    [Fact]
    public async Task WhatCouldNotBeSentBeforeAStopWaitsForTheRestart()
    {
        await Register();
        Added(Episode(_watched, 1));
        _clock.Now += NotificationService.Settle;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.TickAsync(new CancellationToken(true)));
        await Report(Available(Movie("A Movie")));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.TickAsync(new CancellationToken(true)));
        await _service.StopAsync(default);
        var (waiting, reports, known) = new NotificationStore(StatePath, _clock, NullLogger.Instance).Take();
        Assert.Single(waiting);
        Assert.Equal("A Movie (2026)", Assert.Single(reports).Title);
        Assert.Empty(known);
    }

    [Theory]
    [InlineData("""{ "waiting": null }""")]
    [InlineData("""{ "devices": null }""")]
    [InlineData("""{ "devices": [null] }""")]
    [InlineData("""{ "users": { "a": { "events": null } } }""")]
    [InlineData("null")]
    [InlineData("{")]
    public void ADamagedFileTurnsNotificationsOffAndIsLeftAlone(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(StatePath, content);
        var store = new NotificationStore(StatePath, _clock, NullLogger.Instance);
        Assert.False(store.Healthy);
        Assert.Empty(store.Take().Waiting);
        Assert.False(store.Register("phone", Token, _viewer.Id, 1, 1));
        Assert.Equal(content, File.ReadAllText(StatePath));
    }

    [Fact]
    public async Task AnotherQualityOfATitleIsNotNews()
    {
        await Register();
        var copy = Episode(_watched, 1);
        copy.PrimaryVersionId = Guid.NewGuid();
        var late = Episode(_watched, 2);
        Added(copy, late);
        late.PrimaryVersionId = Guid.NewGuid(); // known only once its metadata is in
        await Settle();
        Assert.Empty(_push.Sent);
    }

    [Fact]
    public async Task ARequestThatASummaryLeftUnnamedIsStillTold()
    {
        await Register();
        await Mine(HttpMethod.Put, body: """{ "events": { "itemAdded": true } }""");
        var movies = new[] { Movie("A"), Movie("B"), Movie("C"), Movie("D") };
        Added(movies);
        await Settle();
        await Report(Available(movies[3]));
        await Later(TimeSpan.Zero);
        Assert.Equal(["4 new movies: A, B, C and 1 more", "D (2026): Your request is ready to watch"], Told());
    }

    [Fact]
    public async Task APhoneWithoutASessionIsNotRegistered()
    {
        _signedOut.Add(_viewer.Id);
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Post, "device", _viewer,
            $$"""{ "token": "{{Token}}", "deviceId": "phone" }""", device: "phone"));
        Assert.Empty(_store.Devices());
    }

    // Requests

    private Task<HttpStatusCode> Report(string body, bool admin = true) => Status(HttpMethod.Post, "requests", _other, body, admin);

    private string Available(BaseItem item, string mediaType = "movie") =>
        $$"""{ "event": "MEDIA_AVAILABLE", "userId": "{{_viewer.Id:N}}", "title": "{{item.Name}} (2026)", "mediaType": "{{mediaType}}", "itemId": "{{item.Id:N}}" }""";

    [Fact]
    public async Task ARequestThatIsReadyTellsWhoAskedForItAtOnce()
    {
        await Register();
        await Register(_other, "ExponentPushToken[other-phone]", "other-phone");
        var movie = Movie("A Movie");
        Assert.Equal(HttpStatusCode.NoContent, await Report(Available(movie)));
        await Later(TimeSpan.Zero);
        Assert.Equal(["A Movie (2026): Your request is ready to watch"], Told());
        var message = _push.Sent[0];
        Assert.Equal(Token, (string)message["to"]!);
        Assert.Equal("requests", (string)message["channelId"]!);
        Assert.Equal("general", (string)message["categoryId"]!);
        Assert.Equal(movie.Id.ToString("N"), (string)message["data"]!["id"]!);
    }

    [Fact]
    public async Task ARequestAndItsArrivalAreToldOnceWhicheverComesFirst()
    {
        await Register();
        await Mine(HttpMethod.Put, body: """{ "events": { "itemAdded": true } }""");
        var (first, second) = (Movie("First"), Movie("Second"));
        Added(first);
        await Settle();
        await Report(Available(first));
        await Report(Available(second));
        await Later(TimeSpan.Zero);
        Added(second);
        await Settle();
        Assert.Equal(["First: New movie", "Second (2026): Your request is ready to watch"], Told());
    }

    [Fact]
    public async Task OnlyAnAdminReportsRequestsAndOtherEventsAreIgnored()
    {
        await Register();
        Assert.Equal(HttpStatusCode.Forbidden, await Report(Available(Movie("A Movie")), admin: false));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(HttpMethod.Post, "requests", null, "{}"));
        Assert.Equal(HttpStatusCode.NoContent, await Report("""{ "event": "TEST_NOTIFICATION", "userId": "", "title": "Test" }"""));
        Assert.Equal(HttpStatusCode.NoContent, await Report("""{ "event": "MEDIA_AVAILABLE", "userId": "", "title": "A local Seerr user's" }"""));
        Assert.Equal(HttpStatusCode.BadRequest, await Report("""{ "title": "No event" }"""));
        Assert.Equal(HttpStatusCode.BadRequest, await Report($$"""{ "event": "MEDIA_AVAILABLE", "userId": "{{_viewer.Id}}", "title": " " }"""));
        await Later(TimeSpan.Zero);
        Assert.Empty(_push.Sent);
    }

    [Fact]
    public async Task AManhwaRequestOpensItsSeriesFromAnyChapter()
    {
        await Register();
        await Report(Available(Chapter(1), "manhwa"));
        await Later(TimeSpan.Zero);
        var message = Assert.Single(_push.Sent);
        Assert.Equal("Your request is ready to read", (string)message["body"]!);
        Assert.Equal(_manhwa.Id.ToString("N"), (string)message["data"]!["seriesId"]!);
    }

    [Fact]
    public async Task AnEpisodeNamedAfterItsFileIsToldByNumber()
    {
        await Register();
        var episode = Episode(_watched, 1);
        episode.Name = "1x1";
        Added(episode);
        await Settle();
        Assert.Equal(["A Watched Show: New episode: S1 E1"], Told());
    }

    [Fact]
    public async Task ATitleThePersonCannotOpenIsToldWithoutALink()
    {
        await Register();
        var movie = Movie("A Movie");
        _hidden.Add(movie.Id);
        await Report(Available(movie));
        await Later(TimeSpan.Zero);
        Assert.Empty(Assert.Single(_push.Sent)["data"]!.AsObject());
    }

    // Choices

    [Fact]
    public async Task TheDefaultsDescribeOnlyWhatCanReachThePerson()
    {
        var mine = await Mine();
        Assert.Null(mine["pause"]);
        Assert.Equal(["itemAdded:new-content:false", "chapterAdded:new-content:true", "seerrRequests:requests:true"],
            mine["events"]!.AsArray().Select(item => $"{item!["key"]}:{item["family"]}:{item["enabled"]!.ToJsonString()}"));
        Assert.Equal(["Shows", "Movies"], mine["libraries"]!.AsArray().Select(library => (string)library!["name"]!));
        Assert.True((bool)mine["follow"]!["favorites"]!);
        Assert.True((bool)mine["follow"]!["started"]!);
        Assert.Empty(mine["mutedShows"]!.AsArray());
    }

    [Fact]
    public async Task ChoicesAreKeptAcrossARestartAndPerPerson()
    {
        await Mine(HttpMethod.Put, body: $$"""{ "events": { "chapterAdded": false }, "mutedLibraries": ["{{_shows.Id}}"], "follow": { "favorites": false, "started": true } }""");
        await Mine(HttpMethod.Post, $"mine/shows/{_watched.Id}/mute");
        var paused = await Mine(HttpMethod.Post, "mine/pause", """{ "hours": null }""");
        Assert.NotNull(paused["pause"]);
        Assert.Null(paused["pause"]!["until"]);
        Assert.Equal("A Watched Show", (string)paused["mutedShows"]![0]!["name"]!);

        var kept = new NotificationStore(StatePath, _clock, NullLogger.Instance);
        var choices = kept.Choices(_viewer.Id);
        Assert.False(choices.Wants(NotificationEvents.ChapterAdded));
        Assert.True(choices.Wants(NotificationEvents.Requests));
        Assert.Equal([_shows.Id], choices.MutedLibraries);
        Assert.False(choices.Favorites);
        Assert.Equal([_watched.Id], choices.MutedSeries);
        Assert.True(choices.IsPaused(DateTime.MaxValue.AddDays(-1)));
        Assert.True(kept.Choices(_other.Id).Favorites);

        Assert.Null((await Mine(HttpMethod.Delete, "mine/pause"))["pause"]);
        Assert.Empty((await Mine(HttpMethod.Delete, $"mine/shows/{_watched.Id}/mute"))["mutedShows"]!.AsArray());
    }

    [Theory]
    [InlineData("PUT", "mine", "[]")]
    [InlineData("PUT", "mine", """{ "events": { "itemAdded": "yes" } }""")]
    [InlineData("PUT", "mine", """{ "mutedLibraries": ["x"] }""")]
    [InlineData("POST", "mine/pause", "{}")]
    [InlineData("POST", "mine/pause", """{ "hours": 0 }""")]
    [InlineData("POST", "mine/pause", """{ "hours": 1e300 }""")]
    [InlineData("POST", "device", """{ "token": "https://example.com", "deviceId": "phone" }""")]
    [InlineData("POST", "device", """{ "token": "ExponentPushToken[a]" }""")]
    public async Task WhatIsNotAChoiceOrAPhoneIsRefused(string method, string path, string body) =>
        Assert.Equal(HttpStatusCode.BadRequest, await Status(new HttpMethod(method), path, _viewer, body));

    [Fact]
    public async Task SwitchedOffEveryRouteIsMissingAndNothingIsSentButSigningOutStillForgetsThePhone()
    {
        await Register();
        Added(Episode(_watched, 1));
        _enabled = false;
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Get, "mine", _viewer));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, "device", _viewer, "{}"));
        Assert.Equal(HttpStatusCode.NotFound, await Report(Available(Movie("A Movie"))));
        await Settle();
        Assert.Empty(_push.Sent);
        Assert.Equal(HttpStatusCode.NoContent, await Status(HttpMethod.Delete, "device/phone", _viewer));
        Assert.Empty(_store.Devices());
    }

    // Phones and the push service

    [Fact]
    public async Task APhoneBelongsToWhoeverSignedInOnItLast()
    {
        await Register();
        await Register(_other);
        Assert.Equal([_other.Id], _store.Devices().Select(person => person.Key));
        await Status(HttpMethod.Delete, "device/phone", _viewer); // no longer theirs to forget
        Assert.Single(_store.Devices());
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Post, "device", _viewer,
            $$"""{ "token": "{{Token}}", "deviceId": "phone" }""", device: "another-phone"));
    }

    [Fact]
    public async Task APhoneThatIsGoneIsForgottenAtOnceOrWhenItsReceiptSaysSo()
    {
        await Register(token: "ExponentPushToken[one]", device: "one");
        await Register(token: "ExponentPushToken[two]", device: "two");
        await Register(token: "ExponentPushToken[three]", device: "three");
        _push.Gone.Add("ExponentPushToken[one]");
        Added(Episode(_watched, 1));
        await Settle();
        Assert.Equal(["two", "three"], _store.Devices()[_viewer.Id].Select(device => device.DeviceId));

        _push.Receipts["ticket-1"] = "DeviceNotRegistered";
        _push.Receipts["ticket-2"] = "ok";
        await Later(ExpoPush.ReceiptAfter);
        Assert.Equal(["three"], _store.Devices()[_viewer.Id].Select(device => device.DeviceId));
        using var response = await Send(HttpMethod.Get, "status", _viewer, admin: true);
        var status = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal((1, 2, 1, 2), ((int)status["devices"]!, (int)status["accepted"]!, (int)status["delivered"]!, (int)status["failed"]!));
        Assert.DoesNotContain("ExponentPushToken", status.ToJsonString());
        Assert.Equal(HttpStatusCode.Forbidden, await Status(HttpMethod.Get, "status", _viewer));
    }

    [Fact]
    public async Task ABusyPushServiceIsTriedAgainAndAForeignTokenOnlyCostsItself()
    {
        await Register(token: "ExponentPushToken[foreign]", device: "foreign");
        await Register();
        _push.Trouble.Enqueue(HttpStatusCode.TooManyRequests);
        _push.Trouble.Enqueue(HttpStatusCode.BadGateway);
        _push.Foreign.Add("ExponentPushToken[foreign]");
        Added(Episode(_watched, 1));
        await Settle();
        Assert.Equal(Token, (string)Assert.Single(_push.Sent)["to"]!);
        Assert.Equal("PUSH_TOO_MANY_EXPERIENCE_IDS", _expo.Status.LastError);
    }

    [Fact]
    public async Task APushServiceThatStaysAwayIsGivenUpOn()
    {
        await Register();
        for (var i = 0; i < 3; i++) _push.Trouble.Enqueue(HttpStatusCode.ServiceUnavailable);
        Added(Episode(_watched, 1));
        await Settle();
        Assert.Equal(3, _push.Requests);
        Assert.Equal((0, 1, "Unreachable"), (_expo.Status.Accepted, _expo.Status.Failed, _expo.Status.LastError));
    }

    [Fact]
    public async Task TheStateIsPrivateAndUnreadableStateIsLeftAlone()
    {
        await Register();
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StatePath));
        await File.WriteAllTextAsync(StatePath, "not json");
        var store = new NotificationStore(StatePath, _clock, NullLogger.Instance);
        Assert.False(store.Healthy);
        Assert.False(store.Register("phone", Token, _viewer.Id, 0, 0));
        Assert.False(store.Change(_viewer.Id, choices => choices));
        store.Keep([Guid.NewGuid()], [], []);
        Assert.Equal("not json", await File.ReadAllTextAsync(StatePath));
    }

    [Fact]
    public void AnAppThatMadeNoChannelsOrButtonsIsSentNone()
    {
        var message = NotificationText.Request("available", "A Movie", "movie", null)!;
        var payload = ExpoPush.Payload(new PushDevice("phone", Token, _viewer.Id, 0, 0, default), message);
        Assert.False(payload.ContainsKey("channelId"));
        Assert.False(payload.ContainsKey("categoryId"));
    }
}
