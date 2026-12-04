namespace Jellyfin.Plugin.Adafin.WebReader;

/// <summary>
/// The web reader's switch, read per call: on while manhwa is on and at least one library is named. Only chapters
/// in a named library open in it; every other book keeps Jellyfin web's own reader.
/// </summary>
public sealed class WebReaderSwitch(Func<bool> manhwaEnabled, Func<string?> libraries)
{
    public bool Enabled => manhwaEnabled() && Libraries(libraries()).Count > 0;

    /// <summary>Whether one of <paramref name="libraryNames"/> is a reader library. False while switched off.</summary>
    public bool Covers(IEnumerable<string?> libraryNames)
    {
        if (!manhwaEnabled()) return false;
        var named = Libraries(libraries());
        return named.Count > 0 && libraryNames.Any(name => name is not null && named.Contains(name.Trim()));
    }

    /// <summary>The library names in a comma-separated setting, trimmed, case ignored; empty names dropped.</summary>
    public static IReadOnlySet<string> Libraries(string? value) =>
        (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
