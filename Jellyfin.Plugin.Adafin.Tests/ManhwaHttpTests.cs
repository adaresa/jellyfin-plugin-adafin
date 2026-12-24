using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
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
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>
/// The manhwa routes over real HTTP and MVC, with Jellyfin's library behind proxies: a reader with access, one
/// without, and no one signed in.
/// </summary>
public sealed class ManhwaHttpTests : IAsyncLifetime
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-manhwa-http-" + Guid.NewGuid().ToString("N"));
    private readonly User _reader = new("reader", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly User _outsider = new("outsider", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    // As Jellyfin builds a Books library: its location is a plain folder under the root, series folders below it.
    private static readonly AggregateFolder Root = new() { Id = Guid.NewGuid() };
    private readonly Folder _location = new() { Id = Guid.NewGuid(), Name = "library", ParentId = Root.Id };
    private readonly Folder _series = new() { Id = Guid.NewGuid(), Name = "Test Series", SortName = "test series", Overview = "A generated series." };
    private readonly List<Book> _books = [];
    private readonly Dictionary<Guid, UserItemData> _data = [];
    private bool _enabled = true;
    private bool _hook = true;
    private string _hookLibraries = "Manhwa";
    // Jellyfin web's item for the library itself (its books view), and a plain folder of series inside it.
    private readonly CollectionFolder _view = new() { Id = Guid.NewGuid(), Name = "Manhwa" };
    private readonly Folder _source = new() { Id = Guid.NewGuid(), Name = "Source (EN)" };
    // Items in a Books library named "Comics"; every other item is in "Manhwa".
    private readonly HashSet<Guid> _comics = [];
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private Book AddChapter(string file, params (int Width, int Height)[] pages) => AddChapter(file, _series, pages);

    private Book AddChapter(string file, Folder parent, params (int Width, int Height)[] pages)
    {
        var path = Path.Combine(_directory, "library", parent == _series ? "Test Series" : "", file);
        TestImages.Cbz(path, pages.Select((page, i) => ($"{i + 1:000}.jpg", TestImages.Page(page.Width, page.Height))).ToArray());
        var name = Path.GetFileNameWithoutExtension(file);
        var book = new Book { Id = Guid.NewGuid(), Name = name, SortName = name.ToLowerInvariant(), Path = path, ParentId = parent.Id, DateCreated = DateTime.UtcNow };
        _books.Add(book);
        _data[book.Id] = new UserItemData { Key = book.Id.ToString("N") };
        return book;
    }

    private bool CanSee(User? user) => user?.Id == _reader.Id;

    public async Task InitializeAsync()
    {
        var one = AddChapter("Chapter 1.cbz", (720, 1600));
        AddChapter("Chapter 2.cbz", (720, 10_000), (720, 900));
        _series.ParentId = _location.Id;
        _source.ParentId = _location.Id;
        _data[one.Id].Played = true;
        _data[one.Id].LastPlayedDate = new DateTime(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);
        _series.ImageInfos = [new ItemImageInfo { Type = ImageType.Primary, Path = Path.Combine(_directory, "folder.jpg"), DateModified = DateTime.UtcNow }];

        var library = Proxy<ILibraryManager>.Make((method, arguments) => (method.Name, arguments!.Length) switch
        {
            ("GetItemById", 2) => CanSee((User?)arguments[1]) ? Find((Guid)arguments[0]!) : null,
            ("GetItemById", 1) => Find((Guid)arguments[0]!),
            ("GetItemList", 1) => Query((InternalItemsQuery)arguments[0]!),
            ("GetCollectionFolders", 1) => new List<Folder> { new() { Name = _comics.Contains(((BaseItem)arguments[0]!).Id) ? "Comics" : "Manhwa" } },
            ("GetPeople", 1) when arguments[0] is BaseItem item && item.Id == _series.Id =>
                new List<PersonInfo> { new() { Name = "Test Writer", Type = PersonKind.Author } },
            ("GetPeople", 1) => new List<PersonInfo>(),
            _ => throw new InvalidOperationException("Unexpected library call: " + method.Name),
        });
        var userData = Proxy<IUserDataManager>.Make((method, arguments) => method.Name switch
        {
            "GetUserDataBatch" => ((IReadOnlyList<BaseItem>)arguments![0]!).ToDictionary(item => item.Id, item => _data[item.Id]),
            _ => throw new InvalidOperationException("Unexpected user-data call: " + method.Name),
        });
        var images = Proxy<IImageProcessor>.Make((method, _) => method.Name == "GetImageCacheTag" ? "cover-tag" : throw new InvalidOperationException(method.Name));
        var users = Proxy<IUserManager>.Make((method, arguments) => method.Name == "GetUserById"
            ? new[] { _reader, _outsider }.FirstOrDefault(user => user.Id == (Guid)arguments![0]!)
            : throw new InvalidOperationException(method.Name));

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, TestAuthentication>("Test", null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(users);
        builder.Services.AddSingleton(new ManhwaCatalog(library, userData, images));
        builder.Services.AddSingleton(new TileService(
            new TileCache(Path.Combine(_directory, "tiles"), () => 1L << 30, TimeProvider.System, NullLogger.Instance), 2, NullLogger.Instance));
        builder.Services.AddSingleton(new ManhwaSwitch(() => _enabled, () => false));
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(new WebSwitch(() => _enabled, () => _hook, () => _hookLibraries, () => false));
        builder.Services.AddSingleton(new WebApp(() => null));
        builder.Services.AddControllers().AddApplicationPart(typeof(ManhwaController).Assembly);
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

    private BaseItem? Find(Guid id) =>
        new BaseItem[] { Root, _location, _series, _view, _source }.Concat(_books).FirstOrDefault(item => item.Id == id);

    private List<BaseItem> Query(InternalItemsQuery query)
    {
        Assert.Equal([BaseItemKind.Book], query.IncludeItemTypes);
        if (!CanSee(query.User)) return [];
        return _books.Where(book => query.ParentId.Equals(Guid.Empty) || book.ParentId == query.ParentId).Cast<BaseItem>().ToList();
    }

    private async Task<HttpResponseMessage> Get(string path, User? user, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (user is not null) request.Headers.Add(TestAuthentication.Header, user.Id.ToString());
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        return await _client.SendAsync(request);
    }

    private async Task<JsonNode> Json(string path)
    {
        using var response = await Get(path, _reader);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
    }

    private static string Id(Guid id) => id.ToString("N");

    [Fact]
    public async Task AReaderGetsTheLibrarySeriesPagesAndTiles()
    {
        var library = await Json("/adafin/v1/manhwa/library");
        var series = Assert.Single(library["series"]!.AsArray())!;
        Assert.Equal(Id(_series.Id), (string)series["id"]!);
        Assert.Equal("Test Series", (string)series["title"]!);
        Assert.Equal("cover-tag", (string)series["cover"]!["tag"]!);
        Assert.Equal((2, 1), ((int)series["chapters"]!, (int)series["read"]!));
        Assert.Equal(Id(_books[1].Id), (string)series["resume"]!["chapterId"]!);
        Assert.Equal("2", (string)series["resume"]!["number"]!);
        Assert.Equal(2, (int)series["resume"]!["pages"]!);
        Assert.Equal("Test Writer", (string)series["author"]!);

        var detail = await Json($"/adafin/v1/manhwa/series/{Id(_series.Id)}");
        Assert.Equal("Test Writer", (string)detail["author"]!);
        Assert.Equal("A generated series.", (string)detail["description"]!);
        Assert.Equal([true, false], detail["chapters"]!.AsArray().Select(chapter => (bool)chapter!["read"]!));
        Assert.Equal([1, 2], detail["chapters"]!.AsArray().Select(chapter => (int)chapter!["pages"]!));
        Assert.Equal(2, (int)detail["resume"]!["pages"]!);

        var pages = await Json($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/pages");
        Assert.Equal(2, (int)pages["pages"]!);
        var tiles = pages["tiles"]!.AsArray();
        Assert.Equal(8, tiles.Count);
        var version = (string)pages["version"]!;
        Assert.Equal(version, (string)detail["chapters"]![1]!["version"]!);

        using var tile = await Get($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/tiles/6?v={version}", _reader);
        Assert.Equal(HttpStatusCode.OK, tile.StatusCode);
        Assert.Equal("image/jpeg", tile.Content.Headers.ContentType!.MediaType);
        var cache = tile.Headers.CacheControl!;
        Assert.True(cache.Private);
        Assert.Equal(TimeSpan.FromDays(365), cache.MaxAge);
        Assert.Contains(cache.Extensions, extension => extension.Name == "immutable");
        Assert.Null(tile.Headers.AcceptRanges.FirstOrDefault());
        using (var bitmap = TestImages.Decode(await tile.Content.ReadAsByteArrayAsync()))
        {
            Assert.Equal((int)tiles[6]!["width"]!, bitmap.Width);
            Assert.Equal((int)tiles[6]!["height"]!, bitmap.Height);
        }
        var etag = tile.Headers.ETag!.ToString();
        Assert.Equal($"\"{version}-6\"", etag);
        using var unchanged = await Get($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/tiles/6?v={version}", _reader, etag);
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);

        using var unversioned = await Get($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/tiles/7", _reader);
        Assert.Equal(HttpStatusCode.OK, unversioned.StatusCode);
        Assert.True(unversioned.Headers.CacheControl!.NoCache);
        using var stale = await Get($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/tiles/0?v=0000000000000000", _reader);
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        using var beyond = await Get($"/adafin/v1/manhwa/chapters/{Id(_books[1].Id)}/tiles/8?v={version}", _reader);
        Assert.Equal(HttpStatusCode.NotFound, beyond.StatusCode);
    }

    [Fact]
    public async Task ACbzInTheLibraryLocationIsASeriesOfOne()
    {
        var oneShot = AddChapter("One Shot.cbz", _location, (720, 1000));
        var library = await Json("/adafin/v1/manhwa/library");
        var titles = library["series"]!.AsArray().Select(series => ((string)series!["id"]!, (string)series["title"]!)).ToArray();
        Assert.Equal([(Id(oneShot.Id), "One Shot"), (Id(_series.Id), "Test Series")], titles);
        var detail = await Json($"/adafin/v1/manhwa/series/{Id(oneShot.Id)}");
        Assert.Equal(Id(oneShot.Id), (string)Assert.Single(detail["chapters"]!.AsArray())!["id"]!);
        // The library location itself is not a series.
        using var location = await Get($"/adafin/v1/manhwa/series/{Id(_location.Id)}", _reader);
        Assert.Equal(HttpStatusCode.NotFound, location.StatusCode);
    }

    [Fact]
    public async Task AUserWithoutTheLibrarySeesNothingAndAnonymousCallersAreRefused()
    {
        using (var library = await Get("/adafin/v1/manhwa/library", _outsider))
        {
            Assert.Equal(HttpStatusCode.OK, library.StatusCode);
            Assert.Empty(JsonNode.Parse(await library.Content.ReadAsStringAsync())!["series"]!.AsArray());
        }
        var chapter = Id(_books[1].Id);
        foreach (var path in new[]
                 {
                     $"/adafin/v1/manhwa/series/{Id(_series.Id)}", $"/adafin/v1/manhwa/chapters/{chapter}/pages",
                     $"/adafin/v1/manhwa/chapters/{chapter}/tiles/0", $"/adafin/v1/manhwa/series/{chapter}",
                 })
        {
            using var response = await Get(path, _outsider);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var anonymous = await Get("/adafin/v1/manhwa/library", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task SwitchedOffEveryRouteIsNotFoundAndABrokenChapterIsUnprocessable()
    {
        var broken = AddChapter("Chapter 3.cbz", (720, 100));
        await File.WriteAllTextAsync(broken.Path, "not a zip");
        using (var response = await Get($"/adafin/v1/manhwa/chapters/{Id(broken.Id)}/pages", _reader))
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var huge = AddChapter("Chapter 4.cbz", (720, 100));
        TestImages.Cbz(huge.Path, ("001.png", TestImages.PngHeader(1080, 900_000)));
        using (var response = await Get($"/adafin/v1/manhwa/chapters/{Id(huge.Id)}/pages", _reader))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("chapter_unreadable", (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!);
        }
        using (var response = await Get($"/adafin/v1/manhwa/chapters/{Id(huge.Id)}/tiles/0", _reader))
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal("chapter_unreadable", (string)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["error"]!);
        }
        // A series folder is not a chapter, and a chapter in a folder is not a series.
        using (var response = await Get($"/adafin/v1/manhwa/chapters/{Id(_series.Id)}/pages", _reader))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        using (var response = await Get($"/adafin/v1/manhwa/series/{Id(_books[0].Id)}", _reader))
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        foreach (var path in new[] { "series/00000000000000000000000000000000", "chapters/00000000000000000000000000000000/pages" })
        {
            using var response = await Get("/adafin/v1/manhwa/" + path, _reader);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        _enabled = false;
        using var off = await Get("/adafin/v1/manhwa/library", _reader);
        Assert.Equal(HttpStatusCode.NotFound, off.StatusCode);
    }

    [Fact]
    public async Task TheHookFindsManhwaInItsLibrariesOnly()
    {
        var chapter = await Json($"/adafin/v1/web/locate/{Id(_books[0].Id)}");
        Assert.Equal(("chapter", Id(_series.Id), Id(_books[0].Id)), ((string)chapter["view"]!, (string)chapter["seriesId"]!, (string)chapter["chapterId"]!));
        var series = await Json($"/adafin/v1/web/locate/{Id(_series.Id)}");
        Assert.Equal(("series", Id(_series.Id)), ((string)series["view"]!, (string)series["seriesId"]!));
        Assert.Null(series["chapterId"]);
        // The library's own item, its location and a folder of series all open the library.
        foreach (var folder in new BaseItem[] { _view, _location, _source })
            Assert.Equal("""{"view":"library"}""", (await Json($"/adafin/v1/web/locate/{Id(folder.Id)}")).ToJsonString());
        // A chapter alone in the library is a series of one.
        var oneShot = AddChapter("One Shot.cbz", _location, (720, 1000));
        Assert.Equal(Id(oneShot.Id), (string)(await Json($"/adafin/v1/web/locate/{Id(oneShot.Id)}"))["seriesId"]!);

        // Another library's book, someone without access, nothing at all: Jellyfin web keeps them.
        var comic = AddChapter("Comic.cbz", _location, (720, 1000));
        _comics.Add(comic.Id);
        foreach (var (id, user) in new[] { (comic.Id, _reader), (_books[0].Id, _outsider), (Guid.Empty, _reader), (Guid.NewGuid(), _reader) })
        {
            using var response = await Get($"/adafin/v1/web/locate/{Id(id)}", user);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using (var anonymous = await Get($"/adafin/v1/web/locate/{Id(_books[0].Id)}", null))
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // Named in any case, among others; the hook off, or manhwa off, and it finds nothing.
        _hookLibraries = " comics , MANHWA ";
        Assert.Equal(Id(comic.Id), (string)(await Json($"/adafin/v1/web/locate/{Id(comic.Id)}"))["chapterId"]!);
        foreach (var off in new Action[] { () => _hookLibraries = "", () => _hook = false, () => _enabled = false })
        {
            (_hookLibraries, _hook, _enabled) = ("Manhwa", true, true);
            off();
            using var response = await Get($"/adafin/v1/web/locate/{Id(_books[0].Id)}", _reader);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task ThePageAndTheHookAreAnonymousAndRevalidated()
    {
        foreach (var path in WebAssets.Paths)
        {
            var asset = WebAssets.Find(path)!;
            var url = "/adafin/web/" + (path == "manhwa/index.html" ? "manhwa/" : path);
            using var response = await Get(url, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(asset.ContentType, response.Content.Headers.ContentType!.ToString());
            Assert.True(response.Headers.CacheControl!.NoCache);
            Assert.Equal($"\"{asset.Version}\"", response.Headers.ETag!.ToString());
            Assert.Equal(asset.Content, await response.Content.ReadAsByteArrayAsync());
            using var unchanged = await Get(url, null, response.Headers.ETag.ToString());
            Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
        }

        // The page's address ends in a slash, so its files resolve beside it; the document has one address.
        using (var direct = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = _client.BaseAddress })
        using (var bare = await direct.GetAsync("/adafin/web/manhwa?x=1"))
        {
            Assert.Equal(HttpStatusCode.MovedPermanently, bare.StatusCode);
            Assert.Equal("manhwa/?x=1", bare.Headers.Location!.OriginalString);
        }
        using (var page = await Get("/adafin/web/manhwa/", null))
            Assert.Equal("frame-ancestors 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
        foreach (var missing in new[] { "manhwa/index.html", "manhwa/nothing.js", "nothing.js" })
        {
            using var response = await Get("/adafin/web/" + missing, null);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // The hook goes with its setting; the page stays while manhwa is on.
        _hook = false;
        using (var hook = await Get("/adafin/web/hook.js", null)) Assert.Equal(HttpStatusCode.NotFound, hook.StatusCode);
        using (var page = await Get("/adafin/web/manhwa/", null)) Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        _enabled = false;
        using (var page = await Get("/adafin/web/manhwa/app.js", null)) Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
    }

    [Fact]
    public void EveryManhwaRouteNeedsJellyfinAuthentication()
    {
        Assert.NotNull(typeof(ManhwaController).GetCustomAttribute<AuthorizeAttribute>());
        Assert.DoesNotContain(typeof(ManhwaController).GetMethods(), method => method.GetCustomAttribute<AllowAnonymousAttribute>() is not null);
        Assert.Equal("adafin/v1/manhwa", typeof(ManhwaController).GetCustomAttribute<RouteAttribute>()!.Template);
    }
}

/// <summary>Stands in for Jellyfin's token auth: a header names the user, as Jellyfin's claims do.</summary>
public sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Header = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var user)) return Task.FromResult(AuthenticateResult.NoResult());
        var identity = new ClaimsIdentity([new Claim("Jellyfin-UserId", user.ToString())], Scheme.Name);
        if (Request.Headers.TryGetValue("X-Test-Device", out var device)) identity.AddClaim(new Claim("Jellyfin-DeviceId", device.ToString()));
        if (Request.Headers.ContainsKey("X-Test-Admin")) identity.AddClaim(new Claim(ClaimTypes.Role, "Administrator"));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
