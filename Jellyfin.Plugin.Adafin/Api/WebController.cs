using System.Net.Mime;
using System.Text.Json;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// Where the manhwa page shows an item: <c>library</c>, a <c>series</c>, or a <c>chapter</c> in its series.
/// </summary>
public sealed record LocationDto(string View, string? SeriesId = null, string? ChapterId = null);

/// <summary>
/// Adafin web (<c>docs/api.md</c>): the app's browser build, the manhwa page and the hook Jellyfin web loads, all static and anonymous since
/// they hold no data, and the hook's lookup, which needs Jellyfin's auth like everything the page reads.
/// </summary>
[ApiController]
public sealed class WebController(
    IUserManager userManager,
    ILibraryManager libraryManager,
    ManhwaCatalog catalog,
    WebSwitch web,
    WebApp app) : ControllerBase
{
    /// <summary>The Adafin app in a browser: its files, and its page at every address inside it.</summary>
    [HttpGet(WebApp.Route + "/{**path}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetApp([FromRoute] string? path)
    {
        if (!web.AppEnabled || app.Find(path, Request.PathBase.Value ?? string.Empty) is not { } file) return NotFound();
        var gzip = file.Gzipped && Request.GetTypedHeaders().AcceptEncoding
            .Any(encoding => encoding.Value.Equals("gzip", StringComparison.OrdinalIgnoreCase) && encoding.Quality is not 0);
        Response.Headers.CacheControl = file.Immutable ? "public, max-age=31536000, immutable" : "no-cache";
        if (file.Gzipped) Response.Headers.Vary = "Accept-Encoding";
        if (gzip) Response.Headers.ContentEncoding = "gzip";
        PageHeaders(file.ContentType);
        // Safari plays a video only from a server that answers for parts of it.
        return File(gzip || !file.Gzipped ? file.Content : WebApp.Unzip(file.Content), file.ContentType, lastModified: null,
            entityTag: new EntityTagHeaderValue("\"" + file.Version + (gzip ? "-gzip" : "") + "\""), enableRangeProcessing: !file.Gzipped);
    }

    /// <summary>The manhwa page. Without its trailing slash it redirects, so the page's relative URLs resolve.</summary>
    [HttpGet("adafin/web/manhwa")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status301MovedPermanently)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetPage()
    {
        if (!web.PageEnabled) return NotFound();
        if (!(Request.Path.Value ?? string.Empty).EndsWith('/')) return RedirectPermanent("manhwa/" + Request.QueryString);
        return Asset("manhwa/index.html");
    }

    [HttpGet("adafin/web/manhwa/{file}")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetPageFile([FromRoute] string file)
    {
        if (!web.PageEnabled || file == "index.html") return NotFound();
        return Asset("manhwa/" + file);
    }

    [HttpGet("adafin/web/" + WebAssets.HookPath)]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status304NotModified)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetHook() => web.HookEnabled ? Asset(WebAssets.HookPath) : NotFound();

    /// <summary>
    /// Where the page shows <paramref name="id"/>: the hook asks before it sends Jellyfin web's library, folder or
    /// item there. A hook library or a folder in one is the library; a series folder its series; a chapter itself.
    /// 404 for anything else, anything the caller cannot see, and while the hook is off.
    /// </summary>
    [HttpGet("adafin/v1/web/locate/{id}")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult Locate([FromRoute] Guid id)
    {
        if (!web.HookEnabled) return NotFound();
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var userId) || userId == Guid.Empty
            || userManager.GetUserById(userId) is not { } user) return Unauthorized();
        if (id == Guid.Empty || libraryManager.GetItemById<BaseItem>(id, user) is not { } item) return NotFound();

        // A library's own item (Jellyfin web's books view) is named itself; anything else by its libraries.
        IEnumerable<string?> libraries = item is CollectionFolder library ? [library.Name]
            : libraryManager.GetCollectionFolders(item).Select(folder => folder.Name);
        if (!web.Covers(libraries)) return NotFound();

        LocationDto? location = null;
        if (ManhwaCatalog.IsChapter(item))
        {
            location = new LocationDto("chapter", ManhwaDocuments.Id(catalog.SeriesKey(item)), ManhwaDocuments.Id(item.Id));
        }
        else if (item is Folder)
        {
            location = catalog.Series(item.Id, user) is { } series
                ? new LocationDto("series", ManhwaDocuments.Id(series.Id))
                : new LocationDto("library");
        }
        if (location is null) return NotFound();
        Response.Headers.CacheControl = "private, no-cache";
        return Content(JsonSerializer.Serialize(location, ManhwaDocuments.Json), MediaTypeNames.Application.Json);
    }

    /// <summary>A static file, revalidated on every load so a new plugin version reaches browsers on their next one.</summary>
    private IActionResult Asset(string path)
    {
        if (WebAssets.Find(path) is not { } asset) return NotFound();
        Response.Headers.CacheControl = "no-cache";
        PageHeaders(asset.ContentType);
        return File(asset.Content, asset.ContentType, lastModified: null, entityTag: new EntityTagHeaderValue("\"" + asset.Version + "\""));
    }

    private void PageHeaders(string contentType)
    {
        Response.Headers.XContentTypeOptions = "nosniff";
        if (!contentType.StartsWith("text/html", StringComparison.Ordinal)) return;
        // Only Jellyfin web's own pages may frame it (the hook's panel in the apps).
        Response.Headers.ContentSecurityPolicy = "frame-ancestors 'self'";
        Response.Headers["Referrer-Policy"] = "same-origin";
    }
}
