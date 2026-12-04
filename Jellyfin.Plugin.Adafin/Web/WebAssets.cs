using System.Collections.Frozen;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Adafin.Web;

/// <summary>One of Adafin web's static files: its bytes, its type and a version from its content (its ETag).</summary>
public sealed record WebAsset(string Path, byte[] Content, string ContentType, string Version);

/// <summary>
/// Adafin web's static files, embedded in the plugin under <c>Web/Assets</c>: the manhwa page (<c>manhwa/…</c>)
/// and the hook Jellyfin web loads (<c>hook.js</c>). They hold no data, so they are served without sign-in.
/// </summary>
public static class WebAssets
{
    private const string Prefix = "adafin-web/";

    private static readonly Lazy<FrozenDictionary<string, WebAsset>> Loaded = new(Load);

    public const string HookPath = "hook.js";

    /// <summary>The asset at <paramref name="path"/> (<c>hook.js</c>, <c>manhwa/app.js</c>), or null.</summary>
    public static WebAsset? Find(string path) => Loaded.Value.GetValueOrDefault(path);

    public static WebAsset Hook => Find(HookPath) ?? throw new InvalidOperationException("Missing embedded " + HookPath);

    public static IEnumerable<string> Paths => Loaded.Value.Keys;

    public static string ContentType(string path) => System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".svg" => "image/svg+xml",
        _ => "application/octet-stream",
    };

    private static FrozenDictionary<string, WebAsset> Load()
    {
        var assembly = typeof(WebAssets).Assembly;
        var assets = new Dictionary<string, WebAsset>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            // RecursiveDir keeps the build machine's separator.
            var path = name[Prefix.Length..].Replace('\\', '/');
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var content = buffer.ToArray();
            assets[path] = new WebAsset(path, content, ContentType(path), Convert.ToHexStringLower(SHA256.HashData(content))[..16]);
        }
        return assets.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
