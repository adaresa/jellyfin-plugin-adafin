using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Adafin.Configuration;

/// <summary>Admin settings. Each feature has its own switch.</summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Serve <c>GET /adafin/v1/capabilities</c>. Off, the route answers 404 and the app sees a plain Jellyfin.</summary>
    public bool CapabilitiesEnabled { get; set; } = true;

    /// <summary>An absolute http(s) Seerr URL advertised to the app. Empty advertises none.</summary>
    public string SeerrUrl { get; set; } = string.Empty;

    /// <summary>
    /// A JSON object of extra features, keyed by feature name, for services outside this plugin.
    /// Copied into the public document as is, so it must never hold secrets.
    /// </summary>
    public string ExternalFeatures { get; set; } = string.Empty;

    /// <summary>Keep new movies and episodes out of Continue Watching until three minutes of real playback.</summary>
    public bool ContinueWatchingEnabled { get; set; }

    /// <summary>
    /// In Jellyfin's Continue Watching, for every client: one episode per show, the one played last. Movies stay.
    /// </summary>
    public bool ContinueWatchingBySeries { get; set; } = true;

    /// <summary>Serve manhwa api 2 from Books libraries and advertise it. Off, its routes answer 404.</summary>
    public bool ManhwaEnabled { get; set; }

    /// <summary>Render a chapter's tiles in the background when it is added, while the cache has room.</summary>
    public bool ManhwaPreRender { get; set; } = true;

    /// <summary>The size bound of the tile cache, in GiB. Chapters read least recently are removed first.</summary>
    public int ManhwaCacheSizeGb { get; set; } = 10;

    /// <summary>Serve Home's Continue and New for you feeds and advertise them. Off, their routes answer 404.</summary>
    public bool HomeEnabled { get; set; }

    /// <summary>
    /// Send phone notifications (new episodes, movies and chapters, and requests) and advertise them. Their text goes
    /// through Expo's push service to Apple and Google. Off, the routes answer 404 and nothing is sent.
    /// </summary>
    public bool NotificationsEnabled { get; set; }

    /// <summary>Pages rendered at the same time, 1 to 4 (each holds one page: ~40 MB typical, ~270 MB at the limits). Read at start.</summary>
    public int ManhwaRenderThreads { get; set; } = 2;

    /// <summary>
    /// The hook in Jellyfin web: its manhwa libraries, chapters and Read buttons open the Adafin web manhwa page
    /// (served while manhwa is on, whatever this says). Off leaves Jellyfin web exactly as Jellyfin ships it.
    /// </summary>
    public bool WebHookEnabled { get; set; } = true;

    /// <summary>
    /// Comma-separated names of the Books libraries the hook sends to the manhwa page. Other libraries keep Jellyfin
    /// web's own views and reader. Empty switches the hook off.
    /// </summary>
    public string WebHookLibraries { get; set; } = "Manhwa";

    /// <summary>
    /// In Jellyfin's own home rows, for every client: Continue Reading shows each series in the libraries above once,
    /// at the chapter the manhwa page continues it from (the one read last, or the next after a finished one), and
    /// their Recently Added lists series instead of chapters. Applies while manhwa is on.
    /// </summary>
    public bool ManhwaRowsGrouped { get; set; } = true;

    /// <summary>
    /// Serve the Adafin app's browser build at <c>adafin/web/app</c>. Off, its address answers 404. Jellyfin web
    /// stays as it is either way.
    /// </summary>
    public bool WebAppEnabled { get; set; }
}
