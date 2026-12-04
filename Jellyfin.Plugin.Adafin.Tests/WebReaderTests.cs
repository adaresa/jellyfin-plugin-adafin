using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.WebReader;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>
/// The reader's script tag in Jellyfin web's page: the middleware over real HTTP, in front of a stand-in for
/// Jellyfin's static files, and the pure pieces it is made of.
/// </summary>
public sealed class WebReaderTests : IAsyncLifetime
{
    private const string Page = "<!doctype html><html><head><title>Jellyfin</title><script defer src=\"main.js\"></script></head><body></body></html>";
    private const string PageTag = "\"page-1\"";

    private bool _manhwa = true;
    private string _libraries = "Manhwa";
    private readonly List<string> _seenEncodings = [];
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(new WebReaderSwitch(() => _manhwa, () => _libraries));
        builder.Services.AddSingleton<ILogger<ReaderInjection>>(NullLogger<ReaderInjection>.Instance);
        builder.Services.AddSingleton<IStartupFilter, ReaderInjection>();
        _app = builder.Build();
        // As Jellyfin serves its web client: a static page with validators that honours If-None-Match.
        _app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (!path.EndsWith("/web", StringComparison.Ordinal) && !path.EndsWith("/web/", StringComparison.Ordinal)
                && !path.EndsWith("/web/index.html", StringComparison.Ordinal) && !path.EndsWith("/web/main.js", StringComparison.Ordinal))
            {
                await next(context);
                return;
            }
            _seenEncodings.Add(context.Request.Headers.AcceptEncoding.ToString());
            context.Response.Headers.ETag = PageTag;
            context.Response.Headers.CacheControl = "public, max-age=3600";
            if (context.Request.Headers.IfNoneMatch == PageTag)
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            var js = path.EndsWith(".js", StringComparison.Ordinal);
            context.Response.ContentType = js ? "text/javascript" : "text/html";
            await context.Response.WriteAsync(js ? "console.log('</head>');" : Page);
        });
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.None }) { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    private async Task<(HttpResponseMessage Response, string Body)> Get(string path, string? etag = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.AcceptEncoding.ParseAdd("gzip, br");
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        var response = await _client.SendAsync(request);
        return (response, await response.Content.ReadAsStringAsync());
    }

    private static string Tag(string source) => $"<script defer data-adafin-reader src=\"{source}?v={ReaderScript.Version}\"></script></head>";

    [Fact]
    public async Task ThePageGetsTheTagWhereverItIsServed()
    {
        foreach (var (path, source) in new[]
                 {
                     ("/web/", "../adafin/v1/web/reader.js"), ("/web/index.html", "../adafin/v1/web/reader.js"),
                     ("/jellyfin/web/", "../adafin/v1/web/reader.js"), ("/jellyfin/web", "adafin/v1/web/reader.js"),
                 })
        {
            var (response, body) = await Get(path);
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(Page.Replace("</head>", Tag(source), StringComparison.Ordinal), body);
                Assert.True(response.Headers.CacheControl!.NoCache);
                Assert.Null(response.Headers.ETag);
                Assert.Empty(response.Content.Headers.ContentEncoding);
                Assert.Equal(body.Length, response.Content.Headers.ContentLength);
            }
        }
        // Asked uncompressed, so the page can be read and rewritten.
        Assert.All(_seenEncodings, Assert.Empty);
    }

    [Fact]
    public async Task ACopyCachedWithoutTheTagIsNotRevalidated()
    {
        var (response, body) = await Get("/web/index.html", PageTag);
        using (response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains(ReaderScript.Marker, body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SwitchedOffOrElsewhereTheResponseIsJellyfinsOwn()
    {
        var (script, scriptBody) = await Get("/web/main.js");
        using (script)
        {
            Assert.Equal("console.log('</head>');", scriptBody);
            Assert.Equal(PageTag, script.Headers.ETag!.ToString());
        }
        _libraries = " ";
        var (page, body) = await Get("/web/");
        using (page)
        {
            Assert.Equal(Page, body);
            Assert.Equal(PageTag, page.Headers.ETag!.ToString());
        }
        _libraries = "Manhwa";
        _manhwa = false;
        var (off, offBody) = await Get("/web/", PageTag);
        using (off) Assert.Equal(HttpStatusCode.NotModified, off.StatusCode);
        Assert.Empty(offBody);
        // Untouched requests reach Jellyfin as the browser sent them.
        Assert.Equal(["gzip, br", "gzip, br", "gzip, br"], _seenEncodings);
    }

    [Fact]
    public void TheTagGoesInOnceBeforeTheHeadEnd()
    {
        var once = ReaderScript.Inject(Page, "x.js");
        Assert.Equal(Page.Replace("</head>", "<script defer data-adafin-reader src=\"x.js\"></script></head>", StringComparison.Ordinal), once);
        Assert.Null(ReaderScript.Inject(once!, "x.js"));
        Assert.Null(ReaderScript.Inject("<html><body></body></html>", "x.js"));
        Assert.True(ReaderInjection.IsIndex("/web"));
        Assert.True(ReaderInjection.IsIndex("/base/WEB/index.html"));
        Assert.False(ReaderInjection.IsIndex("/web/main.js"));
        Assert.False(ReaderInjection.IsIndex("/webhook"));
    }

    [Fact]
    public void TheScriptIsEmbeddedAndVersionedByItsContent()
    {
        Assert.Contains("playbackManager", System.Text.Encoding.UTF8.GetString(ReaderScript.Content), StringComparison.Ordinal);
        Assert.Matches("^[0-9a-f]{16}$", ReaderScript.Version);
    }

    [Fact]
    public void LibrariesAreNamedCommaSeparatedAndCaseIgnored()
    {
        Assert.Equal(["Manhwa", "Webtoons"], WebReaderSwitch.Libraries(" Manhwa, ,Webtoons ,manhwa").Order(StringComparer.Ordinal));
        Assert.Empty(WebReaderSwitch.Libraries(null));
        var on = new WebReaderSwitch(() => true, () => "Manhwa");
        Assert.True(on.Enabled);
        Assert.True(on.Covers([null, "manhwa "]));
        Assert.False(on.Covers(["Comics"]));
        Assert.False(new WebReaderSwitch(() => false, () => "Manhwa").Covers(["Manhwa"]));
        Assert.False(new WebReaderSwitch(() => false, () => "Manhwa").Enabled);
        Assert.False(new WebReaderSwitch(() => true, () => ", ").Enabled);
    }

    [Fact]
    public void OnlyTheScriptIsAnonymous()
    {
        var anonymous = typeof(WebReaderController).GetMethods()
            .Where(method => method.GetCustomAttribute<AllowAnonymousAttribute>() is not null).Select(method => method.Name);
        Assert.Equal([nameof(WebReaderController.GetScript)], anonymous);
        Assert.NotNull(typeof(WebReaderController).GetMethod(nameof(WebReaderController.Open))!.GetCustomAttribute<AuthorizeAttribute>());
    }
}
