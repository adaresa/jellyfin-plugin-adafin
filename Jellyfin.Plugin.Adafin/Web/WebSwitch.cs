namespace Jellyfin.Plugin.Adafin.Web;

/// <summary>
/// Adafin web's switches, read per call. The manhwa page is served while manhwa is on. The hook in Jellyfin web is
/// on while the page is, the hook setting is on and at least one library is named; only items in a named library
/// go to the page, and everything else stays Jellyfin web's own. The app's browser build has a switch of its own.
/// </summary>
public sealed class WebSwitch(Func<bool> manhwaEnabled, Func<bool> hookEnabled, Func<string?> hookLibraries, Func<bool> appEnabled)
{
    public bool AppEnabled => appEnabled();

    public bool PageEnabled => manhwaEnabled();

    public bool HookEnabled => PageEnabled && hookEnabled() && Libraries(hookLibraries()).Count > 0;

    /// <summary>Whether one of <paramref name="libraryNames"/> is a hook library. False while the hook is off.</summary>
    public bool Covers(IEnumerable<string?> libraryNames)
    {
        if (!PageEnabled || !hookEnabled()) return false;
        var named = Libraries(hookLibraries());
        return named.Count > 0 && libraryNames.Any(name => name is not null && named.Contains(name.Trim()));
    }

    /// <summary>The library names in a comma-separated setting, trimmed, case ignored; empty names dropped.</summary>
    public static IReadOnlySet<string> Libraries(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
