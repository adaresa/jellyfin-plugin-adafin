using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.WebReader;

/// <summary>
/// Adds the reader's script tag to Jellyfin web's index.html as it is served, from middleware ahead of Jellyfin's
/// own (an <see cref="IStartupFilter"/>), so the web folder is never written. Only a GET of the page is touched;
/// anything unexpected serves the page as Jellyfin made it.
/// </summary>
public sealed class ReaderInjection(WebReaderSwitch reader, ILogger<ReaderInjection> logger) : IStartupFilter
{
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
        if (!HttpMethods.IsGet(context.Request.Method) || !IsIndex(path) || !reader.Enabled)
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
                if (ReaderScript.Inject(Encoding.UTF8.GetString(bytes), ReaderScript.Source(path, ReaderScript.Version)) is { } html)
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
                logger.LogWarning(ex, "Serving Jellyfin web without the reader script");
            }
        }

        context.Response.ContentLength = bytes.Length;
        await body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }
}
