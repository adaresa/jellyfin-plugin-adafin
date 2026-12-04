using System.Security.Cryptography;

namespace Jellyfin.Plugin.Adafin.WebReader;

/// <summary>The reader script Jellyfin web loads, embedded in the plugin, and the tag that loads it.</summary>
public static class ReaderScript
{
    private static readonly Lazy<(byte[] Content, string Version)> Loaded = new(Load);

    public static byte[] Content => Loaded.Value.Content;

    /// <summary>The first 16 hex digits of the script's SHA-256: its ETag, and the tag's cache buster.</summary>
    public static string Version => Loaded.Value.Version;

    /// <summary>Marks the tag, so the page is never given it twice.</summary>
    public const string Marker = "data-adafin-reader";

    /// <summary>
    /// The script's URL relative to the page at <paramref name="requestPath"/> (<c>…/web</c>, <c>…/web/</c> or
    /// <c>…/web/index.html</c>). Relative, so it holds under Jellyfin's base URL and behind a proxy that strips a prefix.
    /// </summary>
    public static string Source(string requestPath, string version)
    {
        var path = requestPath.EndsWith("/web", StringComparison.OrdinalIgnoreCase) ? "adafin/v1/web/reader.js" : "../adafin/v1/web/reader.js";
        return path + "?v=" + version;
    }

    /// <summary>
    /// <paramref name="html"/> with the reader's script tag before <c>&lt;/head&gt;</c>, or null when it already has it
    /// or has no head end. Deferred, so it runs after Jellyfin web's own deferred bundles.
    /// </summary>
    public static string? Inject(string html, string source)
    {
        if (html.Contains(Marker, StringComparison.Ordinal)) return null;
        var end = html.IndexOf("</head>", StringComparison.OrdinalIgnoreCase);
        if (end < 0) return null;
        return html[..end] + "<script defer " + Marker + " src=\"" + source + "\"></script>" + html[end..];
    }

    private static (byte[], string) Load()
    {
        var name = typeof(ReaderScript).Namespace + ".reader.js";
        using var stream = typeof(ReaderScript).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("Missing embedded resource " + name);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var content = buffer.ToArray();
        return (content, Convert.ToHexStringLower(SHA256.HashData(content))[..16]);
    }
}
