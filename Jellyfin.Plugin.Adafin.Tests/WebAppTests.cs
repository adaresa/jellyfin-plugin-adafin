using System.IO.Compression;
using System.Net;
using System.Text;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>The app's browser build over real HTTP, at a server's root and below a base URL.</summary>
public sealed class WebAppTests : IAsyncLifetime
{
    private const string Page = "<script src=\"/adafin/web/app/_expo/static/js/web/index-abc.js\"></script>";
    private const string Script = "const base=\"/adafin/web/app\",served=/\\/adafin\\/web\\/app$/;";
    private const string ScriptPath = "/_expo/static/js/web/index-abc.js";
    private static readonly byte[] Picture = [1, 2, 3, 4];

    private bool _on = true;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    /// <summary>A build as <c>scripts/web_app.py</c> packs it: text gzipped, every entry stored.</summary>
    private static byte[] Build()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, byte[] content)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(content);
            }

            byte[] Gzip(string text)
            {
                using var output = new MemoryStream();
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(Encoding.UTF8.GetBytes(text));
                return output.ToArray();
            }

            Add("index.html.gz", Gzip(Page));
            Add(ScriptPath[1..] + ".gz", Gzip(Script));
            Add("assets/picture.abc.png", Picture);
        }
        return buffer.ToArray();
    }

    public async Task InitializeAsync()
    {
        var build = Build();
        var library = Proxy<ILibraryManager>.Make((method, _) => throw new InvalidOperationException(method.Name));
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(library);
        builder.Services.AddSingleton(Proxy<IUserManager>.Make((method, _) => throw new InvalidOperationException(method.Name)));
        builder.Services.AddSingleton(new ManhwaCatalog(
            library,
            Proxy<IUserDataManager>.Make((method, _) => throw new InvalidOperationException(method.Name)),
            Proxy<IImageProcessor>.Make((method, _) => throw new InvalidOperationException(method.Name))));
        builder.Services.AddSingleton(new WebSwitch(() => false, () => false, () => "", () => _on));
        builder.Services.AddSingleton(new WebApp(() => new MemoryStream(build)));
        builder.Services.AddControllers().AddApplicationPart(typeof(WebController).Assembly);
        _app = builder.Build();
        _app.UsePathBase("/jellyfin");
        _app.UseRouting();
        _app.UseAuthorization();
        _app.MapControllers();
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None }) { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private Task<HttpResponseMessage> Get(string path, string? encoding = null, string? etag = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (encoding is not null) request.Headers.TryAddWithoutValidation("Accept-Encoding", encoding);
        if (etag is not null) request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        return _client.SendAsync(request);
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/series/0123")]
    [InlineData("/(auth)/(tabs)/(home)")]
    public async Task EveryAddressInTheAppAnswersItsPage(string path)
    {
        using var response = await Get("/adafin/web/app" + path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.Equal("frame-ancestors 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(Page, await response.Content.ReadAsStringAsync());
        using var unchanged = await Get("/adafin/web/app" + path, etag: response.Headers.ETag!.ToString());
        Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
    }

    [Fact]
    public async Task FilesNamedByTheirContentAreKeptAndTextTravelsGzipped()
    {
        using var script = await Get("/adafin/web/app" + ScriptPath, "gzip, br");
        Assert.Equal("gzip", script.Content.Headers.ContentEncoding.Single());
        Assert.Contains("immutable", script.Headers.CacheControl!.ToString(), StringComparison.Ordinal);
        Assert.Equal(Script, Encoding.UTF8.GetString(WebApp.Unzip(await script.Content.ReadAsByteArrayAsync())));

        using var plain = await Get("/adafin/web/app" + ScriptPath, "gzip;q=0");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(Script, await plain.Content.ReadAsStringAsync());

        using var picture = await Get("/adafin/web/app/assets/picture.abc.png", "gzip");
        Assert.Empty(picture.Content.Headers.ContentEncoding);
        Assert.Equal("image/png", picture.Content.Headers.ContentType!.ToString());
        Assert.Equal(Picture, await picture.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task AVideoOrPictureIsServedInParts()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/adafin/web/app/assets/picture.abc.png");
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1, 2);
        using var part = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(Picture[1..3], await part.Content.ReadAsByteArrayAsync());

        // Not text, which is stored gzipped: a part of that is no use to anyone.
        using var script = new HttpRequestMessage(HttpMethod.Get, "/adafin/web/app" + ScriptPath);
        script.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1, 2);
        using var whole = await _client.SendAsync(script);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
    }

    [Fact]
    public async Task BelowABaseUrlTheBuildNamesItsRealAddress()
    {
        for (var visit = 0; visit < 2; visit++)
        {
            using var page = await Get("/jellyfin/adafin/web/app/movie/1");
            Assert.Equal("<script src=\"/jellyfin/adafin/web/app/_expo/static/js/web/index-abc.js\"></script>", await page.Content.ReadAsStringAsync());
            using var script = await Get("/jellyfin/adafin/web/app" + ScriptPath);
            // The pattern the app finds the server's address with stays as built.
            Assert.Equal("const base=\"/jellyfin/adafin/web/app\",served=/\\/adafin\\/web\\/app$/;", await script.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task AMissingFileOrASwitchedOffAppIsNotFound()
    {
        using (var missing = await Get("/adafin/web/app/_expo/static/js/web/old.js")) Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        _on = false;
        using (var page = await Get("/adafin/web/app")) Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        using (var script = await Get("/adafin/web/app" + ScriptPath)) Assert.Equal(HttpStatusCode.NotFound, script.StatusCode);
    }

    [Fact]
    public void APluginBuiltWithoutTheAppHasNoPage() => Assert.Null(new WebApp(() => null).Find("", ""));
}
