using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.Adafin.Seerr;

/// <summary>
/// What the browser app may ask of the admin's Seerr through this server, and how Seerr's session travels. Seerr
/// answers no page on another address, so a browser cannot call it itself.
/// </summary>
public sealed partial class SeerrRelay(Func<string?> url, HttpClient client)
{
    public const string Route = "adafin/v1/seerr";

    /// <summary>Requests are small: a title, seasons, or an issue's text.</summary>
    public const int MostBody = 64 * 1024;

    private const string CookiePrefix = "adafin-seerr-";
    private const string CsrfToken = "XSRF-TOKEN";

    /// <summary>Seerr's address, or null while there is nothing to pass on.</summary>
    public Uri? Address => url() is { } value ? new Uri(value + "/api/v1/") : null;

    /// <summary>Redirects are never followed and cookies never kept: one client serves every user.</summary>
    public static HttpClient CreateClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromSeconds(60),
    };

    // Exactly the calls the app makes (features/seerr/SeerrApi.ts in adafin-app), below api/v1/.
    [GeneratedRegex(@"^(status|auth/me|settings/(public|discover)|search|discover(/[a-z0-9-]+){1,3}|request(/\d+)?|(movie|tv)/\d+(/ratings)?|tv/\d+/season/\d+|person/\d+(/combined_credits)?|user(/\d+/quota)?|service/(radarr|sonarr)(/\d+)?)\z")]
    private static partial Regex Reads();

    [GeneratedRegex(@"^(auth/jellyfin(/quickconnect/(initiate|authenticate))?|request(/\d+/(approve|decline))?|issue)\z")]
    private static partial Regex Writes();

    [GeneratedRegex(@"^request/\d+\z")]
    private static partial Regex Deletes();

    public static bool Allows(string method, string path) => method switch
    {
        "GET" => Reads().IsMatch(path),
        "POST" => Writes().IsMatch(path),
        "DELETE" => Deletes().IsMatch(path),
        _ => false,
    };

    public Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    /// <summary>
    /// Seerr's cookies as the browser keeps them carry the Jellyfin user they belong to, so nobody who signs in
    /// after them in the same browser is taken for them.
    /// </summary>
    private static string Prefix(Guid user) => $"{CookiePrefix}{user:N}-";

    /// <summary>Puts this user's own Seerr cookies on a request to Seerr, and no other cookie.</summary>
    public static void AddSession(HttpRequestMessage request, Guid user, IEnumerable<CookieHeaderValue> cookies)
    {
        var prefix = Prefix(user);
        var own = cookies.Where(cookie => cookie.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(cookie => (Name: cookie.Name.Value![prefix.Length..], cookie.Value)).ToList();
        if (own.Count == 0) return;
        request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", own.Select(cookie => $"{cookie.Name}={cookie.Value}")));
        // Seerr's own forgery check wants its token back as a header; the page cannot read the cookie.
        if (own.FirstOrDefault(cookie => cookie.Name == CsrfToken).Value.Value is { Length: > 0 } token)
            request.Headers.TryAddWithoutValidation(CsrfToken, Uri.UnescapeDataString(token));
    }

    /// <summary>Seerr's cookies for the browser: this user's, for this route alone, and out of any script's reach.</summary>
    public static IEnumerable<string> SessionFor(HttpResponseMessage response, Guid user, string path, bool secure)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values)
            || !SetCookieHeaderValue.TryParseList([.. values], out var cookies)) return [];
        return cookies.Select(cookie => Cookie(Prefix(user) + cookie.Name, cookie.Value.Value, cookie.Expires, path, secure));
    }

    /// <summary>Takes every Seerr session this browser holds back from it.</summary>
    public static IEnumerable<string> Forgotten(IEnumerable<CookieHeaderValue> cookies, string path, bool secure) =>
        cookies.Where(cookie => cookie.Name.StartsWith(CookiePrefix, StringComparison.Ordinal))
            .Select(cookie => Cookie(cookie.Name.Value!, string.Empty, DateTimeOffset.UnixEpoch, path, secure));

    private static string Cookie(string name, string? value, DateTimeOffset? expires, string path, bool secure) =>
        new SetCookieHeaderValue(name, value)
        {
            Expires = expires,
            Path = path,
            HttpOnly = true,
            Secure = secure,
            SameSite = SameSiteMode.Strict,
        }.ToString();
}
