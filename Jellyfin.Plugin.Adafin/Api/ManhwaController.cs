using System.Globalization;
using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// Manhwa api 2 (<c>docs/api.md</c>): a Books library read as series, chapters and pre-cut page tiles.
/// Jellyfin's own auth; every lookup carries the caller, so a chapter the caller cannot see is a 404.
/// </summary>
[ApiController]
[Authorize]
[Route("adafin/v1/manhwa")]
public sealed class ManhwaController(
    IUserManager userManager,
    ManhwaCatalog catalog,
    TileService tiles,
    ManhwaSwitch enabled,
    ILogger<ManhwaController> logger) : ControllerBase
{
    public const string ImmutableCache = "private, max-age=31536000, immutable";

    [HttpGet("library")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetLibrary()
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        Response.Headers.CacheControl = "private, no-cache";
        return Json(ManhwaDocuments.Library(catalog.Library(user), Facts));
    }

    [HttpGet("series/{id}")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetSeries([FromRoute] Guid id)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (catalog.Series(id, user) is not { } found) return NotFound();
        Response.Headers.CacheControl = "private, no-cache";
        return Json(ManhwaDocuments.Series(found, Facts));
    }

    [HttpGet("chapters/{id}/pages")]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetPages([FromRoute] Guid id, CancellationToken cancellationToken)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (catalog.Chapter(id, user) is not { } chapter) return NotFound();
        try
        {
            var layout = await tiles.LayoutAsync(chapter.Id, chapter.Path, cancellationToken).ConfigureAwait(false);
            Response.Headers.CacheControl = "private, no-cache";
            return Json(ManhwaDocuments.Pages(chapter.Id, layout));
        }
        catch (FileNotFoundException)
        {
            return NotFound();
        }
        catch (ChapterUnreadableException ex)
        {
            return Unreadable(chapter.Id, ex);
        }
    }

    [HttpGet("chapters/{id}/tiles/{index:int}")]
    [Produces(MediaTypeNames.Image.Jpeg)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> GetTile([FromRoute] Guid id, [FromRoute] int index, [FromQuery] string? v, CancellationToken cancellationToken)
    {
        if (!enabled.Enabled) return NotFound();
        if (Caller() is not { } user) return Unauthorized();
        if (catalog.Chapter(id, user) is not { } chapter) return NotFound();
        var version = string.IsNullOrEmpty(v) ? null : v;
        try
        {
            if (await tiles.TileAsync(chapter.Id, chapter.Path, version, index, cancellationToken).ConfigureAwait(false) is not { } tile)
                return NotFound();
            // A versioned URL never changes; an unversioned one may after the chapter is replaced.
            Response.Headers.CacheControl = version is null ? "private, no-cache" : ImmutableCache;
            var etag = new EntityTagHeaderValue("\"" + tile.Layout.Version + "-" + index.ToString(CultureInfo.InvariantCulture) + "\"");
            // An open stream: eviction may remove the file meanwhile without breaking the response. MVC disposes it.
            return File(tile.Stream, MediaTypeNames.Image.Jpeg, lastModified: null, entityTag: etag);
        }
        catch (Exception ex) when (ex is StaleVersionException or FileNotFoundException)
        {
            return NotFound();
        }
        catch (ChapterUnreadableException ex)
        {
            return Unreadable(chapter.Id, ex);
        }
    }

    private ChapterFacts? Facts(ChapterSource chapter) => chapter.Path is { } path ? tiles.Facts(chapter.Id, path) : null;

    private Jellyfin.Database.Implementations.Entities.User? Caller() =>
        Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var id) && id != Guid.Empty ? userManager.GetUserById(id) : null;

    private ContentResult Json<T>(T value) =>
        Content(JsonSerializer.Serialize(value, ManhwaDocuments.Json), MediaTypeNames.Application.Json);

    // Written as text, not an object result: the tile route produces only JPEG, so content negotiation would
    // turn an object into a 406.
    private ContentResult Unreadable(Guid chapter, ChapterUnreadableException ex)
    {
        logger.LogWarning(ex, "Manhwa chapter {Chapter} is unreadable", chapter);
        var result = Json(new { error = "chapter_unreadable" });
        result.StatusCode = StatusCodes.Status422UnprocessableEntity;
        return result;
    }
}
