using System.Net.Http.Headers;
using System.Net.Mime;
using Jellyfin.Plugin.Adafin.Seerr;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using CookieHeaderValue = Microsoft.Net.Http.Headers.CookieHeaderValue;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// The browser app's way to Seerr (<c>docs/api.md</c>): the calls it makes, passed on to the admin's Seerr URL for a
/// signed-in Jellyfin user. Seerr decides what that user may do, as it does for the phone app.
/// </summary>
[ApiController]
[Authorize]
public sealed class SeerrController(SeerrRelay relay, ILogger<SeerrController> logger) : ControllerBase
{
    // The token of a Jellyfin address, which is not Seerr's to see.
    private static readonly string[] JellyfinTokens = ["api_key", "ApiKey"];

    [AcceptVerbs("GET", "POST", "DELETE", Route = SeerrRelay.Route + "/api/v1/{**path}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> Relay([FromRoute] string? path, CancellationToken cancellationToken)
    {
        if (relay.Address is not { } address || path is null || !SeerrRelay.Allows(Request.Method, path)) return NotFound();
        // An API key has no user, so no Seerr session either.
        if (!Guid.TryParse(User.FindFirst("Jellyfin-UserId")?.Value, out var user) || user == Guid.Empty) return Unauthorized();

        using var request = new HttpRequestMessage(new HttpMethod(Request.Method), new Uri(address, path + Query()));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(MediaTypeNames.Application.Json));
        if (HttpMethods.IsPost(Request.Method))
        {
            if (await Body(cancellationToken).ConfigureAwait(false) is not { } body) return StatusCode(StatusCodes.Status413PayloadTooLarge);
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(MediaTypeNames.Application.Json);
        }
        SeerrRelay.AddSession(request, user, SentCookies());
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.XContentTypeOptions = "nosniff";

        HttpResponseMessage response;
        try
        {
            response = await relay.Send(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Seerr did not answer {Method} {Path}: {Reason}", request.Method, path, ex.Message);
            return StatusCode(StatusCodes.Status502BadGateway);
        }
        HttpContext.Response.RegisterForDispose(response);
        Response.Headers.Append("Set-Cookie", SeerrRelay.SessionFor(response, user, CookiePath, Secure).ToArray());

        var status = (int)response.StatusCode;
        // Only data leaves here. A page (a gateway's sign-in, say) would run as this server's own.
        if (response.Content.Headers.ContentType?.MediaType != MediaTypeNames.Application.Json)
            return StatusCode(status is StatusCodes.Status204NoContent or >= 400 ? status : StatusCodes.Status502BadGateway);
        Response.StatusCode = status;
        return new FileStreamResult(await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false), MediaTypeNames.Application.Json);
    }

    /// <summary>
    /// Forgets this browser's Seerr sessions, on sign-out. Anonymous, since the Jellyfin session may have ended
    /// first; it touches nothing but the caller's own cookies.
    /// </summary>
    [HttpDelete(SeerrRelay.Route + "/session")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public IActionResult Forget()
    {
        Response.Headers.Append("Set-Cookie", SeerrRelay.Forgotten(SentCookies(), CookiePath, Secure).ToArray());
        return NoContent();
    }

    private string CookiePath => $"{Request.PathBase}/{SeerrRelay.Route}";

    // Jellyfin behind a proxy it was not told about takes every request for plain HTTP.
    private bool Secure => Request.IsHttps
        || Request.Headers["X-Forwarded-Proto"].ToString().StartsWith("https", StringComparison.OrdinalIgnoreCase);

    private IList<CookieHeaderValue> SentCookies() =>
        CookieHeaderValue.TryParseList([.. Request.Headers.Cookie!], out var cookies) ? cookies : [];

    private string Query()
    {
        if (!JellyfinTokens.Any(name => Request.Query.ContainsKey(name))) return Request.QueryString.Value ?? string.Empty;
        return new QueryBuilder(Request.Query.Where(pair => !JellyfinTokens.Contains(pair.Key, StringComparer.OrdinalIgnoreCase))).ToString();
    }

    private async Task<byte[]?> Body(CancellationToken cancellationToken)
    {
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await Request.Body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (body.Length + read > SeerrRelay.MostBody) return null;
            body.Write(buffer, 0, read);
        }
        return body.ToArray();
    }
}
