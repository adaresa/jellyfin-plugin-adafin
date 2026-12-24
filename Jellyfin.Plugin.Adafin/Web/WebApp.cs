using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;

namespace Jellyfin.Plugin.Adafin.Web;

/// <summary>One file of the Adafin app's browser build, as it is stored.</summary>
/// <param name="Content">Gzipped when <paramref name="Gzipped"/>.</param>
/// <param name="Immutable">Its name holds a hash of its content, so a browser may keep it for good.</param>
public sealed record WebAppFile(byte[] Content, bool Gzipped, string ContentType, string Version, bool Immutable);

/// <summary>
/// The Adafin app built for a browser (<c>web-app.json</c> names the version, <c>scripts/web_app.py</c> packs it),
/// served below <c>adafin/web/app</c>. It is one embedded zip whose entries are stored, most of them gzipped
/// already, so it is read from the plugin's file as asked and never held in memory whole.
/// </summary>
public sealed class WebApp(Func<Stream?> open)
{
    public const string Resource = "adafin-web-app.zip";

    /// <summary>Where the build expects to be served; a server's base URL is put before it.</summary>
    public const string Route = "adafin/web/app";

    private const string Page = "index.html";
    private const string GzipSuffix = ".gz";
    private readonly ConcurrentDictionary<string, WebAppFile> _belowBase = new(StringComparer.Ordinal);

    /// <summary>The build in this plugin. A plugin built without one has no such page.</summary>
    public static WebApp Embedded() => new(() => typeof(WebApp).Assembly.GetManifestResourceStream(Resource));

    /// <summary>
    /// The file at <paramref name="path"/>, or the page for an address inside the app; null for a file that is not
    /// there. <paramref name="basePath"/> is the server's base URL (<c>/jellyfin</c>), empty without one.
    /// </summary>
    public WebAppFile? Find(string? path, string basePath)
    {
        path = path?.Trim('/') ?? string.Empty;
        // An address inside the app is a route, such as series/{id}; a file's last part has an extension.
        var name = path.Length == 0 || !Path.HasExtension(path) ? Page : path;
        if (basePath.Length == 0 || !HoldsAddresses(name)) return Read(name);
        if (_belowBase.TryGetValue(name, out var known)) return known;
        if (Read(name) is not { } file) return null;
        var text = Encoding.UTF8.GetString(file.Gzipped ? Unzip(file.Content) : file.Content)
            .Replace("/" + Route, basePath + "/" + Route, StringComparison.Ordinal);
        return _belowBase[name] = file with { Content = Zip(Encoding.UTF8.GetBytes(text)), Gzipped = true };
    }

    public static byte[] Unzip(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(new MemoryStream(content), CompressionMode.Decompress)) gzip.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] Zip(byte[] content)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(content);
        return output.ToArray();
    }

    private static bool HoldsAddresses(string path) => Path.GetExtension(path) is ".html" or ".js" or ".css";

    private WebAppFile? Read(string path)
    {
        using var stream = open();
        if (stream is null) return null;
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        var gzipped = zip.GetEntry(path + GzipSuffix);
        if ((gzipped ?? zip.GetEntry(path)) is not { } entry) return null;
        using var content = entry.Open();
        using var buffer = new MemoryStream((int)entry.Length);
        content.CopyTo(buffer);
        return new WebAppFile(
            buffer.ToArray(),
            gzipped is not null,
            ContentType(path),
            entry.Crc32.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + entry.Length.ToString("x", System.Globalization.CultureInfo.InvariantCulture),
            path.StartsWith("_expo/static/", StringComparison.Ordinal) || path.StartsWith("assets/", StringComparison.Ordinal));
    }

    private static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".json" => "application/json",
        ".wasm" => "application/wasm",
        ".ttf" => "font/ttf",
        ".woff2" => "font/woff2",
        ".png" => "image/png",
        ".jpg" => "image/jpeg",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".mp4" => "video/mp4",
        ".mp3" => "audio/mpeg",
        _ => WebAssets.ContentType(path),
    };
}
