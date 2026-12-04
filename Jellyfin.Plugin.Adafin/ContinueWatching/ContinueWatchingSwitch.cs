namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>The admin's on/off switch for the rule, read on every event and request.</summary>
public sealed class ContinueWatchingSwitch(Func<bool> enabled)
{
    public bool Enabled => enabled();
}
