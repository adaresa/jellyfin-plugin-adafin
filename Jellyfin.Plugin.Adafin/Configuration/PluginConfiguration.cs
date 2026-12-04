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
}
