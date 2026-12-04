using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.Web;

/// <summary>
/// The hook's only change to Jellyfin web: its script tag, added to Jellyfin web's index.html as it is served, from
/// middleware ahead of Jellyfin's own (an <see cref="IStartupFilter"/>), so the web folder is never written. Only a
/// GET of the page is touched, and only while the hook is on; anything unexpected serves the page as Jellyfin made it.
/// </summary>
public sealed class HookInjection(WebSwitch web, ILogger<HookInjection> logger) : IStartupFilter
{
    /// <summary>Marks the tag, so the page is never given it twice.</summary>
    public const string Marker = "data-adafin-hook";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    /// <summary>Jellyfin web's page however it is asked for, below any base URL: <c>…/web</c>, <c>…/web/</c>, <c>…/web/index.html</c>.</summary>
    public static bool IsIndex(string? path) =>
        path is not null && (path.EndsWith("/web", StringComparison.OrdinalIgnoreCase)
                             || path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase)
                             || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    private async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var path = context.Request.PathBase.Value + context.Request.Path.Value;
        if (!HttpMethods.IsGet(context.Request.Method) || !IsIndex(path) || !web.HookEnabled)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // A plain, whole 200 to rewrite: no compression, no range, and no 304 for a copy cached without the tag.
        var headers = context.Request.Headers;
        foreach (var name in new[] { HeaderNames.AcceptEncoding, HeaderNames.Range, HeaderNames.IfRange, HeaderNames.IfNoneMatch, HeaderNames.IfModifiedSince })
            headers.Remove(name);

        var body = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK
            && context.Response.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true
            && !context.Response.Headers.ContainsKey(HeaderNames.ContentEncoding))
        {
            try
            {
                if (Inject(Encoding.UTF8.GetString(bytes), Source(path, WebAssets.Hook.Version)) is { } html)
                {
                    bytes = Encoding.UTF8.GetBytes(html);
                    context.Response.Headers.Remove(HeaderNames.ETag);
                    context.Response.Headers.Remove(HeaderNames.LastModified);
                    context.Response.Headers.Remove(HeaderNames.AcceptRanges);
                    context.Response.Headers.CacheControl = "no-cache";
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or DecoderFallbackException)
            {
                logger.LogWarning(ex, "Serving Jellyfin web without the Adafin hook");
            }
        }

        context.Response.ContentLength = bytes.Length;
        await body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// The hook's URL relative to the page at <paramref name="requestPath"/> (<c>…/web</c>, <c>…/web/</c> or
    /// <c>…/web/index.html</c>). Relative, so it holds under Jellyfin's base URL and behind a proxy that strips a prefix.
    /// </summary>
    public static string Source(string requestPath, string version)
    {
        var path = requestPath.EndsWith("/web", StringComparison.OrdinalIgnoreCase) ? "adafin/web/hook.js" : "../adafin/web/hook.js";
        return path + "?v=" + version;
    }

    /// <summary>
    /// <paramref name="html"/> with the hook's script tag before <c>&lt;/head&gt;</c>, or null when it already has it
    /// or has no head end. Deferred, so it runs after Jellyfin web's own deferred bundles.
    /// </summary>
    public static string? Inject(string html, string source)
    {
        if (html.Contains(Marker, StringComparison.Ordinal)) return null;
        var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return null;
        return html[..end] + "<script defer " + Marker + " src=\"" + source + "\"></script>" + html[end..];
    }
}
