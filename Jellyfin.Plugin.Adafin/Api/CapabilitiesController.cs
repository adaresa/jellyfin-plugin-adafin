using System.Net.Mime;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>What this server offers the Adafin app. Anonymous, so the app can ask before sign-in.</summary>
[ApiController]
[Route("adafin/v1")]
public sealed class CapabilitiesController : ControllerBase
{
    internal static string PluginVersion =>
        typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

    [HttpGet("capabilities")]
    [AllowAnonymous]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public IActionResult GetCapabilities()
    {
        var document = CapabilitiesDocument.Build(Plugin.CurrentConfiguration, PluginVersion);
        if (document is null) return NotFound();
        // Admin changes show at the app's next check.
        Response.Headers.CacheControl = "no-cache";
        return Content(document.ToJsonString(), MediaTypeNames.Application.Json);
    }
}
