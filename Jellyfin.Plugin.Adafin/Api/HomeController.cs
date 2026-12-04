using System.Globalization;
using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.Adafin.Home;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// Home's feeds (<c>docs/api.md</c>): Continue and New for you in one request each, and Continue's hides, shared
/// by every device. Jellyfin's own auth; every query runs as the caller.
/// </summary>
[ApiController]
[Authorize]
[Route("adafin/v1/home")]
public sealed class HomeController(IUserManager userManager, HomeFeedService feed, HomeHides hides, HomeSwitch enabled) : ControllerBase
{
    private const int MaxBody = 4096;
    private const int MaxLibraries = 100;

    [HttpGet("continue")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetContinue([FromQuery] string? excludeLibraries)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (LibraryIds(excludeLibraries) is not { } excluded) return BadRequest();
        return Json((await feed.ContinueAsync(user, excluded).ConfigureAwait(false)).ToJsonString());
    }

    [HttpGet("new")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> GetNew([FromQuery] string? excludeLibraries)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (LibraryIds(excludeLibraries) is not { } excluded) return BadRequest();
        return Json((await feed.NewAsync(user, excluded).ConfigureAwait(false)).ToJsonString());
    }

    /// <summary>Takes a title out of Continue until there is new activity on it: <c>{ titleKey, key, activityAt? }</c>.</summary>
    [HttpPost("continue/hide")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Hide(CancellationToken cancellationToken)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (await Body(cancellationToken).ConfigureAwait(false) is not { } body
            || HomeHides.TitleKey(Text(body, "titleKey")) is not { } titleKey
            || Text(body, "key") is not { Length: > 0 and <= HomeHides.MaxKeyLength } key)
            return BadRequest();
        DateTime? activityAt = null;
        if (body.TryGetProperty("activityAt", out var activity) && activity.ValueKind != JsonValueKind.Null)
        {
            if (activity.ValueKind != JsonValueKind.String
                || !DateTime.TryParse(activity.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
                return BadRequest();
            activityAt = DateTime.SpecifyKind(at, DateTimeKind.Utc);
        }
        return hides.Hide(user.Id, titleKey, key, activityAt) ? NoContent() : StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Puts a hidden title back (an undo): <c>{ titleKey }</c>. 204 whether or not it was hidden.</summary>
    [HttpPost("continue/unhide")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Unhide(CancellationToken cancellationToken)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (await Body(cancellationToken).ConfigureAwait(false) is not { } body
            || HomeHides.TitleKey(Text(body, "titleKey")) is not { } titleKey)
            return BadRequest();
        hides.Unhide(user.Id, titleKey);
        return NoContent();
    }

    private Jellyfin.Database.Implementations.Entities.User? Caller() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? userManager.GetUserById(id) : null;

    /// <summary>Comma-separated library ids; empty for none, null when any is not an id or there are too many.</summary>
    internal static Guid[]? LibraryIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var parts = value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > MaxLibraries) return null;
        var ids = new Guid[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!Guid.TryParse(parts[i], out ids[i]) || ids[i] == Guid.Empty) return null;
        return ids;
    }

    private ContentResult Json(string document)
    {
        Response.Headers.CacheControl = "private, no-cache";
        return Content(document, MediaTypeNames.Application.Json);
    }

    private static string? Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>The request's JSON object, read here so the host's JSON settings never change the contract; null when not one.</summary>
    private async Task<JsonElement?> Body(CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBody + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await Request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
            length += read;
        if (length == 0 || length > MaxBody) return null;
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
