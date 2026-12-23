using System.Globalization;
using System.Net.Mime;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Notifications;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// Phone notifications (<c>docs/api.md</c>): a phone's registration, the caller's own choices, and the reports of
/// request services, which sign in with a Jellyfin API key.
/// </summary>
[ApiController]
[Authorize]
[Route("adafin/v1/notifications")]
public sealed class NotificationsController(IUserManager userManager, NotificationStore store, NotificationAudience audience,
    NotificationService service, ExpoPush push, NotificationSwitch switches, ManhwaSwitch manhwa, TimeProvider clock) : ControllerBase
{
    private const int MaxBody = 64 * 1024;
    private const int MaxDeviceId = 200;
    private const int MaxTitle = 500;
    private const double MaxPauseHours = 24 * 365;

    /// <summary>Takes this phone's push token for the caller: <c>{ token, deviceId, capabilities?: { channels, categories } }</c>.</summary>
    [HttpPost("device")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Register(CancellationToken cancellationToken)
    {
        if (!switches.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (await JsonBody.ObjectAsync(Request, MaxBody, cancellationToken).ConfigureAwait(false) is not { } body
            || JsonBody.Text(body, "token") is not { } token || !ExpoPush.IsToken(token)
            || JsonBody.Text(body, "deviceId") is not { Length: > 0 and <= MaxDeviceId } deviceId)
            return BadRequest();
        // The phone the caller signed in on, so nobody registers over someone else's. The claim is what the request
        // says, so the caller must have a session on that phone too.
        if (User.FindFirst("Jellyfin-DeviceId")?.Value is { Length: > 0 } own && own != deviceId || !audience.SignedIn(user.Id, deviceId)) return BadRequest();
        var capabilities = body.TryGetProperty("capabilities", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        return Kept(store.Register(deviceId, token, user.Id, Level(capabilities, "channels"), Level(capabilities, "categories"))) ?? NoContent();
    }

    /// <summary>Forgets this phone, on sign-out. 204 whether or not it was known.</summary>
    [HttpDelete("device/{deviceId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Unregister(string deviceId)
    {
        // Works while notifications are off too: signing out must always drop the token.
        if (Caller() is not { } user) return Unauthorized();
        store.Unregister(deviceId, user.Id);
        return NoContent();
    }

    [HttpGet("mine")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Mine()
    {
        if (!switches.Enabled) return NotFound();
        return Caller() is { } user ? Document(user) : Unauthorized();
    }

    /// <summary>Replaces the caller's events, muted libraries and follows. A missing field keeps what it was.</summary>
    [HttpPut("mine")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Update(CancellationToken cancellationToken)
    {
        if (!switches.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (await JsonBody.ObjectAsync(Request, MaxBody, cancellationToken).ConfigureAwait(false) is not { } body) return BadRequest();

        Dictionary<string, bool>? events = null;
        if (body.TryGetProperty("events", out var sent))
        {
            if (sent.ValueKind != JsonValueKind.Object) return BadRequest();
            events = [];
            foreach (var item in sent.EnumerateObject())
            {
                if (Flag(item.Value) is not { } on) return BadRequest();
                if (NotificationEvents.Known.Contains(item.Name)) events[item.Name] = on;
            }
        }
        List<Guid>? muted = null;
        if (body.TryGetProperty("mutedLibraries", out var libraries))
        {
            if (libraries.ValueKind != JsonValueKind.Array || libraries.GetArrayLength() > NotificationStore.MutedLimit) return BadRequest();
            muted = [];
            foreach (var item in libraries.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id)) return BadRequest();
                if (!muted.Contains(id)) muted.Add(id);
            }
        }
        bool? favorites = null, started = null;
        if (body.TryGetProperty("follow", out var follow))
        {
            if (follow.ValueKind != JsonValueKind.Object) return BadRequest();
            favorites = follow.TryGetProperty("favorites", out var f) ? Flag(f) : null;
            started = follow.TryGetProperty("started", out var s) ? Flag(s) : null;
        }
        return Change(user, choices => choices with
        {
            Events = events is null ? choices.Events
                : choices.Events.Where(pair => !events.ContainsKey(pair.Key)).Concat(events).ToDictionary(),
            MutedLibraries = muted ?? choices.MutedLibraries,
            Favorites = favorites ?? choices.Favorites,
            Started = started ?? choices.Started,
        });
    }

    /// <summary>Pauses everything: <c>{ hours }</c>, or null until turned back on.</summary>
    [HttpPost("mine/pause")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Pause(CancellationToken cancellationToken)
    {
        if (!switches.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (await JsonBody.ObjectAsync(Request, MaxBody, cancellationToken).ConfigureAwait(false) is not { } body
            || !body.TryGetProperty("hours", out var sent)) return BadRequest();
        DateTime? until = null;
        if (sent.ValueKind != JsonValueKind.Null)
        {
            if (sent.ValueKind != JsonValueKind.Number || !sent.TryGetDouble(out var hours) || hours is not (> 0 and <= MaxPauseHours)) return BadRequest();
            until = clock.GetUtcNow().UtcDateTime.AddHours(hours);
        }
        return Change(user, choices => choices with { Paused = true, PausedUntil = until });
    }

    [HttpDelete("mine/pause")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Resume()
    {
        if (!switches.Enabled) return NotFound();
        return Caller() is { } user ? Change(user, choices => choices with { Paused = false, PausedUntil = null }) : Unauthorized();
    }

    /// <summary>Turns one series off: a show, or a manhwa series.</summary>
    [HttpPost("mine/shows/{id}/mute")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Mute(Guid id)
    {
        if (!switches.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (audience.Visible(id, user) is null) return NotFound();
        return Change(user, choices => choices.MutedSeries.Contains(id) ? choices
            : choices with { MutedSeries = choices.MutedSeries.Append(id).TakeLast(NotificationStore.MutedLimit).ToArray() });
    }

    [HttpDelete("mine/shows/{id}/mute")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Unmute(Guid id)
    {
        if (!switches.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        return Change(user, choices => choices with { MutedSeries = choices.MutedSeries.Where(series => series != id).ToArray() });
    }

    /// <summary>
    /// What became of a request, from the service that took it: <c>{ event, userId, title, mediaType?, itemId? }</c>.
    /// Events and media types are Seerr's own words, so its webhook can post here; others are taken and ignored.
    /// </summary>
    [HttpPost("requests")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Requests(CancellationToken cancellationToken)
    {
        if (!switches.Enabled) return NotFound();
        if (await JsonBody.ObjectAsync(Request, MaxBody, cancellationToken).ConfigureAwait(false) is not { } body
            || JsonBody.Text(body, "event") is not { } name) return BadRequest();
        var outcome = name.ToUpperInvariant() switch
        {
            "MEDIA_AVAILABLE" or "AVAILABLE" => "available",
            "MEDIA_APPROVED" or "APPROVED" => "approved",
            "MEDIA_DECLINED" or "DECLINED" => "declined",
            _ => null,
        };
        // Seerr's test message, or an event nobody is told about; and a requester without a Jellyfin account.
        if (outcome is null || !Guid.TryParse(JsonBody.Text(body, "userId"), out var userId)) return NoContent();
        if (JsonBody.Text(body, "title")?.Trim() is not { Length: > 0 and <= MaxTitle } title) return BadRequest();
        var item = Guid.TryParse(JsonBody.Text(body, "itemId"), out var id) && id != Guid.Empty ? id : (Guid?)null;
        return service.Report(new RequestReport(outcome, userId, title, JsonBody.Text(body, "mediaType"), item))
            ? NoContent() : StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>For the admin: how many phones are registered and what became of messages since Jellyfin started.</summary>
    [HttpGet("status")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Status()
    {
        if (!switches.Enabled) return NotFound();
        var devices = store.Devices();
        var status = push.Status;
        return Json(new JsonObject
        {
            ["people"] = devices.Count,
            ["devices"] = devices.Sum(person => person.Count()),
            ["accepted"] = status.Accepted,
            ["delivered"] = status.Delivered,
            ["failed"] = status.Failed,
            ["lastError"] = status.LastError,
        });
    }

    private User? Caller() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? userManager.GetUserById(id) : null;

    private IActionResult Change(User user, Func<NotificationChoices, NotificationChoices> change) =>
        Kept(store.Change(user.Id, change)) ?? (IActionResult)Document(user);

    private StatusCodeResult? Kept(bool kept) => kept ? null : StatusCode(StatusCodes.Status503ServiceUnavailable);

    /// <summary>The caller's choices. Only what can reach them is described, so the app shows nothing that does nothing.</summary>
    private ContentResult Document(User user)
    {
        var choices = store.Choices(user.Id);
        var events = new JsonArray { Event(NotificationEvents.ItemAdded, NotificationEvents.NewContentFamily) };
        if (manhwa.Enabled) events.Add(Event(NotificationEvents.ChapterAdded, NotificationEvents.NewContentFamily));
        if (switches.Requests) events.Add(Event(NotificationEvents.Requests, NotificationEvents.RequestsFamily));
        return Json(new JsonObject
        {
            ["pause"] = !choices.IsPaused(clock.GetUtcNow().UtcDateTime) ? null : new JsonObject
            {
                ["until"] = choices.PausedUntil?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            },
            ["events"] = events,
            ["libraries"] = new JsonArray(audience.Libraries(user).Select(library => (JsonNode)new JsonObject
            {
                ["id"] = ManhwaDocuments.Id(library.Id),
                ["name"] = library.Name,
                ["enabled"] = !choices.MutedLibraries.Contains(library.Id),
            }).ToArray()),
            ["follow"] = new JsonObject { ["favorites"] = choices.Favorites, ["started"] = choices.Started },
            ["mutedShows"] = new JsonArray(choices.MutedSeries
                .Select(id => (Id: id, Item: audience.Visible(id, user)))
                .Where(series => series.Item is not null)
                .OrderBy(series => series.Item!.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(series => (JsonNode)new JsonObject { ["id"] = ManhwaDocuments.Id(series.Id), ["name"] = series.Item!.Name })
                .ToArray()),
        });

        JsonObject Event(string key, string family) => new() { ["key"] = key, ["family"] = family, ["enabled"] = choices.Wants(key) };
    }

    private ContentResult Json(JsonObject document)
    {
        Response.Headers.CacheControl = "private, no-cache";
        return Content(document.ToJsonString(), MediaTypeNames.Application.Json);
    }

    private static bool? Flag(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static int Level(JsonElement capabilities, string name) =>
        capabilities.ValueKind == JsonValueKind.Object && capabilities.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var level) ? level : 0;
}
