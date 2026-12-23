using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class CapabilitiesTests
{
    private static JsonObject Features(PluginConfiguration config) =>
        CapabilitiesDocument.Build(config, "1.2.3.4")!["features"]!.AsObject();

    [Fact]
    public void TheDefaultDocumentIsSchemaOneWithThePluginVersionAndNoFeatures()
    {
        var document = CapabilitiesDocument.Build(new PluginConfiguration(), "1.2.3.4")!;
        Assert.Equal(1, (int)document["schema"]!);
        Assert.Equal("Adafin", (string)document["plugin"]!["name"]!);
        Assert.Equal("1.2.3.4", (string)document["plugin"]!["version"]!);
        Assert.Empty(document["features"]!.AsObject());
    }

    [Fact]
    public void SwitchedOffThereIsNoDocument() =>
        Assert.Null(CapabilitiesDocument.Build(new PluginConfiguration { CapabilitiesEnabled = false }, "1.0.0.0"));

    [Theory]
    [InlineData("https://seerr.example.com/", "https://seerr.example.com")]
    [InlineData(" http://192.168.1.5:5055 ", "http://192.168.1.5:5055")]
    [InlineData("https://example.com/seerr/", "https://example.com/seerr")]
    [InlineData("/seerr", null)]
    [InlineData("ftp://seerr.example.com", null)]
    [InlineData("https://user:pass@seerr.example.com", null)]
    [InlineData("https://seerr.example.com/?a=1", null)]
    [InlineData("", null)]
    public void OnlyAPlainHttpSeerrUrlIsAdvertised(string value, string? expected)
    {
        var features = Features(new PluginConfiguration { SeerrUrl = value });
        Assert.Equal(expected, (string?)features["seerr"]?["url"]);
    }

    [Fact]
    public void ExternalFeaturesAreCopiedAndThePluginsOwnWin()
    {
        var features = Features(new PluginConfiguration
        {
            SeerrUrl = "https://seerr.example.com",
            ExternalFeatures = """
                { "manhwa": { "api": 1, "library": "/lib", "offline": true },
                  "seerr": { "url": "https://other.example.com" },
                  "notAnObject": 3 }
                """,
        });
        Assert.Equal(["manhwa", "seerr"], features.Select(pair => pair.Key).Order());
        Assert.Equal("/lib", (string)features["manhwa"]!["library"]!);
        Assert.True((bool)features["manhwa"]!["offline"]!);
        Assert.Equal("https://seerr.example.com", (string)features["seerr"]!["url"]!);
    }

    [Fact]
    public void AnExternalSeerrIsDroppedEvenWithoutThePluginsOwn()
    {
        var features = Features(new PluginConfiguration
        {
            SeerrUrl = "",
            ExternalFeatures = """{ "seerr": { "url": "https://user:pass@seerr.example.com/?apikey=x" }, "other": {} }""",
        });
        Assert.Equal(["other"], features.Select(pair => pair.Key));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("\"text\"")]
    [InlineData("""{ "a": {}, "a": {} }""")]
    [InlineData("""{ "a": { "x": 1, "x": 2 } }""")]
    public void InvalidExternalFeaturesAreIgnoredWhole(string value) =>
        Assert.Empty(Features(new PluginConfiguration { ExternalFeatures = value }));

    [Fact]
    public void ManhwaIsOffByDefaultAndAnExternalEntryPassesThrough()
    {
        Assert.Null(Features(new PluginConfiguration())["manhwa"]);
        var features = Features(new PluginConfiguration { ExternalFeatures = """{ "manhwa": { "api": 1, "library": "/lib" } }""" });
        Assert.Equal("""{"api":1,"library":"/lib"}""", features["manhwa"]!.ToJsonString());
    }

    [Fact]
    public void SwitchedOnManhwaIsApiTwoRelativeToTheDocument()
    {
        var features = Features(new PluginConfiguration { ManhwaEnabled = true });
        Assert.Equal("""{"api":2,"base":"manhwa"}""", features["manhwa"]!.ToJsonString());
    }

    [Theory]
    [InlineData("""{ "manhwa": { "api": 1, "library": "/lib", "also": [ { "api": 2, "base": "/elsewhere" } ] } }""")]
    [InlineData("""{ "manhwa": { "api": 2, "base": "/other" } }""")]
    [InlineData("""{ "manhwa": { "base": "/no-api" } }""")]
    public void SwitchedOnManhwaReplacesAnyExternalEntry(string external)
    {
        var features = Features(new PluginConfiguration { ManhwaEnabled = true, ExternalFeatures = external });
        Assert.Equal("""{"api":2,"base":"manhwa"}""", features["manhwa"]!.ToJsonString());
    }

    [Fact]
    public void NotificationsAreAdvertisedOnceSwitchedOn()
    {
        Assert.False(Features(new PluginConfiguration()).ContainsKey("notifications"));
        var feature = Features(new PluginConfiguration { NotificationsEnabled = true })["notifications"]!;
        Assert.Equal(1, (int)feature["api"]!);
        Assert.Equal("notifications", (string)feature["base"]!);
    }

    [Fact]
    public void HomeIsOffByDefaultAndSwitchedOnIsApiOneWithItsRoutesRelativeToTheDocument()
    {
        Assert.Null(Features(new PluginConfiguration())["home"]);
        var features = Features(new PluginConfiguration { HomeEnabled = true, ExternalFeatures = """{ "home": { "api": 9 } }""" });
        Assert.Equal(
            """{"api":1,"continue":"home/continue","new":"home/new","hide":"home/continue/hide","unhide":"home/continue/unhide"}""",
            features["home"]!.ToJsonString());
    }

    [Fact]
    public void TheRouteIsAnAnonymousGet()
    {
        var action = typeof(CapabilitiesController).GetMethod(nameof(CapabilitiesController.GetCapabilities))!;
        Assert.Equal("adafin/v1", typeof(CapabilitiesController).GetCustomAttribute<RouteAttribute>()!.Template);
        Assert.Equal("capabilities", action.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.NotNull(action.GetCustomAttribute<AllowAnonymousAttribute>());
    }

    [Fact]
    public async Task TheEndpointServesTheDocumentWithoutCaching()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddControllers().AddApplicationPart(typeof(CapabilitiesController).Assembly);
        await using var app = builder.Build();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        using var response = await client.GetAsync("/adafin/v1/capabilities");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl!.NoCache);
        var document = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal(1, (int)document["schema"]!);
        Assert.Equal(CapabilitiesController.PluginVersion, (string)document["plugin"]!["version"]!);
    }
}
