namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>One playback attempt; no timer or synthetic progress can qualify it.</summary>
public sealed class PlaybackWindow(double timestamp, long? position, bool paused)
{
    public const double RequiredSeconds = 180;
    // Jellyfin's event protocol has no playback-rate field. Allow common rates
    // up to 4x, but discard larger jumps rather than treating seeks as viewing.
    private const double MaximumPlaybackRate = 4;
    private const double PositionRoundingSeconds = 1;
    private double _timestamp = timestamp;
    private long? _position = position;
    private bool _paused = paused;
    public double WatchedSeconds { get; private set; }

    public bool Observe(double timestamp, long? position, bool? paused = null)
    {
        if (timestamp <= _timestamp) return WatchedSeconds >= RequiredSeconds;
        var elapsed = timestamp - _timestamp;
        if (!_paused && position.HasValue && _position.HasValue)
        {
            var advanced = (position.Value - _position.Value) / (double)TimeSpan.TicksPerSecond;
            if (advanced > 0 && advanced <= elapsed * MaximumPlaybackRate + PositionRoundingSeconds)
            {
                // Wall time prevents a seek or fast playback from manufacturing
                // minutes; media advancement prevents stalls from doing so.
                WatchedSeconds += Math.Min(elapsed, advanced);
            }
        }
        _timestamp = timestamp;
        _position = position;
        _paused = paused ?? _paused;
        return WatchedSeconds >= RequiredSeconds;
    }
}
