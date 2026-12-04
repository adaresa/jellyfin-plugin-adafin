using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.WebReader;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>What the reader opens: the chapter, and its series as <c>manhwa/series/{id}</c> gives it.</summary>
public sealed record ReaderDto(string ChapterId, SeriesDto Series);

/// <summary>
/// The web reader (<c>docs/api.md</c>): its script for Jellyfin web, anonymous since it holds no data, and the
/// lookup that tells it whether an item opens in it. The lookup and everything it reads need Jellyfin's auth.
/// </summary>
[ApiController]
[Route("adafin/v1")]
public sealed class WebReaderController(
    IUserManager userManager,
    ILibraryManager libraryManager,
    ManhwaCatalog catalog,
    TileService tiles,
    WebReaderSwitch reader) : ControllerBase
{
    [HttpGet("web/reader.js")]
    [AllowAnonymous]
    [Produces("text/javascript")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetScript()
    {
        if (!reader.Enabled) return NotFound();
        // Revalidated on every load, so a new plugin version reaches open browsers on their next page load.
        Response.Headers.CacheControl = "no-cache";
        return File(ReaderScript.Content, "text/javascript; charset=utf-8", lastModified: null,
            entityTag: new EntityTagHeaderValue("\"" + ReaderScript.Version + "\""));
    }

    /// <summary>
    /// <paramref name="id"/> is a chapter, or a series folder (which opens its resume chapter). 404 unless it is in a
    /// reader library and the caller can see it.
    /// </summary>
    [HttpGet("manhwa/reader/{id}")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Open([FromRoute] Guid id)
    {
        if (!reader.Enabled) return NotFound();
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty
            || userManager.GetUserById(userId) is not { } user) return Unauthorized();
        if (id == Guid.Empty || libraryManager.GetItemById<BaseItem>(id, user) is not { } item) return NotFound();
        if (!reader.Covers(libraryManager.GetCollectionFolders(item).Select(folder => folder.Name))) return NotFound();

        var chapter = ManhwaCatalog.IsChapter(item) ? item.Id : (Guid?)null;
        if (chapter is null && item is not Folder) return NotFound();
        if (catalog.Series(chapter is null ? item.Id : catalog.SeriesKey(item), user) is not { } series) return NotFound();

        var document = ManhwaDocuments.Series(series, source => source.Path is { } path ? tiles.Facts(source.Id, path) : null);
        var open = chapter is { } known ? ManhwaDocuments.Id(known) : document.Resume?.ChapterId ?? document.Chapters[0].Id;
        Response.Headers.CacheControl = "private, no-cache";
        return Content(JsonSerializer.Serialize(new ReaderDto(open, document), ManhwaDocuments.Json), MediaTypeNames.Application.Json);
    }
}
