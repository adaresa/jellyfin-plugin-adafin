using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.Seerr;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>The browser app's way to Seerr over real HTTP, in front of a small stand-in for Seerr.</summary>
public sealed class SeerrRelayTests : IAsyncLifetime
{
    private sealed record Call(string Method, string Path, string Query, string? Cookie, string? Csrf, string? Authorization, string Body);

    private static readonly Guid Alex = Guid.NewGuid();
    private static readonly Guid Sam = Guid.NewGuid();

    private readonly List<Call> _calls = [];
    private Func<HttpContext, Task> _answer = context => Json(context, "{}");
    private string? _url;
    private WebApplication _seerr = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    /// <summary>Jellyfin's sign-in, as far as the route sees it: a token names a user, an API key nobody.</summary>
    private sealed class TokenAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var token = Request.Headers.Authorization.ToString();
            if (token.Length == 0) return Task.FromResult(AuthenticateResult.NoResult());
            var user = token == "key" ? Guid.Empty : Guid.Parse(token);
            var identity = new ClaimsIdentity([new Claim("Jellyfin-UserId", user.ToString("N"))], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private static Task Json(HttpContext context, string body, int status = 200)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        return context.Response.WriteAsync(body);
    }

    private static async Task<(WebApplication App, string Address)> Start(Action<IServiceCollection> services, Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        services(builder.Services);
        var app = builder.Build();
        configure(app);
        await app.StartAsync();
        return (app, app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    public async Task InitializeAsync()
    {
        (_seerr, _url) = await Start(_ => { }, app => app.Run(async context =>
        {
            var request = context.Request;
            using var reader = new StreamReader(request.Body);
            string? Header(string name) => request.Headers.TryGetValue(name, out var value) ? value.ToString() : null;
            _calls.Add(new Call(request.Method, request.Path, request.QueryString.Value!, Header("Cookie"), Header("XSRF-TOKEN"), Header("Authorization"), await reader.ReadToEndAsync()));
            await _answer(context);
        }));
        (_app, var address) = await Start(
            services =>
            {
                services.AddAuthentication("token").AddScheme<AuthenticationSchemeOptions, TokenAuth>("token", null);
                services.AddAuthorization();
                services.AddSingleton(new SeerrRelay(() => _url, SeerrRelay.CreateClient()));
                services.AddControllers().AddApplicationPart(typeof(SeerrController).Assembly);
            },
            app =>
            {
                app.UsePathBase("/jellyfin");
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.MapControllers();
            });
        _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await _seerr.DisposeAsync();
    }

    private Task<HttpResponseMessage> Ask(string path, string method = "GET", string? token = null, string? cookie = null, string? body = null,
        string basePath = "", bool https = false)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), $"{basePath}/adafin/v1/seerr/api/v1/{path}");
        request.Headers.TryAddWithoutValidation("Authorization", token ?? Alex.ToString("N"));
        if (cookie is not null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
        if (https) request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return _client.SendAsync(request);
    }

    private static string[] Cookies(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? [.. values] : [];

    [Fact]
    public async Task ACallReachesSeerrWithoutTheJellyfinToken()
    {
        _answer = context => Json(context, "{\"page\":1}");
        using var response = await Ask("search?query=low%20tide&page=1&api_key=secret");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{\"page\":1}", await response.Content.ReadAsStringAsync());
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoStore);
        var call = Assert.Single(_calls);
        Assert.Equal("/api/v1/search", call.Path);
        // Seerr refuses a space written as "+".
        Assert.Equal("?query=low%20tide&page=1", call.Query);
        Assert.Null(call.Authorization);
        Assert.Null(call.Cookie);
    }

    [Fact]
    public async Task ARequestAndSeerrsRefusalPassWhole()
    {
        _answer = context => Json(context, "{\"message\":\"Movie Quota exceeded.\"}", 403);
        using var response = await Ask("request", "POST", body: "{\"mediaId\":1}");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("Quota", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("{\"mediaId\":1}", Assert.Single(_calls).Body);
    }

    [Theory]
    [InlineData("GET", "settings/main")]
    [InlineData("GET", "settings/public/../main")]
    [InlineData("GET", "settings/public%2F..%2Fmain")]
    [InlineData("GET", "user/1")]
    [InlineData("GET", "user/1/settings/main")]
    [InlineData("POST", "settings/public")]
    [InlineData("POST", "user")]
    [InlineData("DELETE", "user/1")]
    [InlineData("DELETE", "request")]
    [InlineData("GET", "request/1\n")]
    public async Task WhatTheAppNeverAsksIsNotFound(string method, string path)
    {
        using var response = await Ask(path.Replace("\n", "%0A", StringComparison.Ordinal), method);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_calls);
    }

    [Theory]
    [InlineData("GET", "discover/genreslider/movie")]
    [InlineData("GET", "discover/trending")]
    [InlineData("GET", "tv/12/season/2")]
    [InlineData("GET", "person/5/combined_credits")]
    [InlineData("GET", "user/3/quota")]
    [InlineData("GET", "service/sonarr/0")]
    [InlineData("POST", "auth/jellyfin/quickconnect/initiate")]
    [InlineData("POST", "request/4/approve")]
    [InlineData("DELETE", "request/4")]
    public void WhatTheAppAsksIsAllowed(string method, string path) => Assert.True(SeerrRelay.Allows(method, path));

    [Fact]
    public async Task OnlyASignedInPersonGetsThrough()
    {
        using var anonymous = await Ask("status", token: "");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var key = await Ask("status", token: "key");
        Assert.Equal(HttpStatusCode.Unauthorized, key.StatusCode);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task WithNoSeerrThereIsNoRoute()
    {
        _url = null;
        using var response = await Ask("status");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TheSessionStaysInACookieOfThisRouteAndThisPerson()
    {
        _answer = context =>
        {
            context.Response.Headers.Append("Set-Cookie", "connect.sid=s%3Aabc.d%2Fe; Path=/; Expires=Fri, 01 Jan 2100 00:00:00 GMT; HttpOnly; SameSite=Lax");
            context.Response.Headers.Append("Set-Cookie", "XSRF-TOKEN=t%2B1; Path=/");
            return Json(context, "{\"id\":7}");
        };
        using var signedIn = await Ask("auth/jellyfin/quickconnect/authenticate", "POST", body: "{}", basePath: "/jellyfin", https: true);
        var cookies = Cookies(signedIn);
        Assert.Equal(2, cookies.Length);
        Assert.StartsWith($"adafin-seerr-{Alex:N}-connect.sid=s%3Aabc.d%2Fe;", cookies[0], StringComparison.Ordinal);
        Assert.Contains("expires=Fri, 01 Jan 2100", cookies[0], StringComparison.Ordinal);
        foreach (var cookie in cookies)
        {
            Assert.Contains("path=/jellyfin/adafin/v1/seerr;", cookie, StringComparison.Ordinal);
            Assert.Contains("httponly", cookie, StringComparison.Ordinal);
            Assert.Contains("secure", cookie, StringComparison.Ordinal);
            Assert.Contains("samesite=strict", cookie, StringComparison.Ordinal);
        }

        var kept = "other=1; " + string.Join("; ", cookies.Select(cookie => cookie.Split(';')[0]));
        using (await Ask("auth/me", cookie: kept)) { }
        Assert.Equal("connect.sid=s%3Aabc.d%2Fe; XSRF-TOKEN=t%2B1", _calls[1].Cookie);
        Assert.Equal("t+1", _calls[1].Csrf);

        // The next person in the same browser is nobody to Seerr yet.
        using (await Ask("auth/me", token: Sam.ToString("N"), cookie: kept)) { }
        Assert.Null(_calls[2].Cookie);
    }

    [Fact]
    public async Task SigningOutDropsEverySessionInThisBrowser()
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, "/adafin/v1/seerr/session");
        request.Headers.TryAddWithoutValidation("Cookie", $"adafin-seerr-{Alex:N}-connect.sid=abc; other=1; adafin-seerr-{Sam:N}-connect.sid=def");
        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookies = Cookies(response);
        Assert.Equal(2, cookies.Length);
        Assert.StartsWith($"adafin-seerr-{Alex:N}-connect.sid=;", cookies[0], StringComparison.Ordinal);
        Assert.StartsWith($"adafin-seerr-{Sam:N}-connect.sid=;", cookies[1], StringComparison.Ordinal);
        Assert.All(cookies, cookie => Assert.Contains("expires=Thu, 01 Jan 1970", cookie, StringComparison.Ordinal));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ASeerrThatIsAwayIsABadGateway()
    {
        await _seerr.StopAsync();
        using var response = await Ask("status");
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task ARedirectOrAPageIsNeverPassedOn()
    {
        _answer = context =>
        {
            context.Response.Redirect("https://elsewhere.example/");
            return Task.CompletedTask;
        };
        using (var redirect = await Ask("status")) Assert.Equal(HttpStatusCode.BadGateway, redirect.StatusCode);
        _answer = context =>
        {
            context.Response.ContentType = "text/html";
            return context.Response.WriteAsync("<script>1</script>");
        };
        using var page = await Ask("status");
        Assert.Equal(HttpStatusCode.BadGateway, page.StatusCode);
        Assert.DoesNotContain("script", await page.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ABodyTooLargeForARequestStopsHere()
    {
        using var response = await Ask("issue", "POST", body: new string('a', SeerrRelay.MostBody + 1));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task AnEmptyAnswerKeepsItsStatus()
    {
        _answer = context =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        };
        using var response = await Ask("request/4", "DELETE");
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }
}
