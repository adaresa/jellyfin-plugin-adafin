using Jellyfin.Plugin.Adafin.ContinueWatching;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class PlaybackWindowTests
{
    private static long Ticks(double seconds) => (long)(seconds * TimeSpan.TicksPerSecond);

    [Fact]
    public void QuickMidpointSeekCannotQualify()
    {
        var window = new PlaybackWindow(0, 0, false);
        Assert.False(window.Observe(1, Ticks(1500)));
        Assert.False(window.Observe(31, Ticks(1530)));
        Assert.Equal(30, window.WatchedSeconds);
    }

    [Fact]
    public void ExactlyThreeMinutesQualifyAndDuplicateReportsAddNothing()
    {
        var window = new PlaybackWindow(0, Ticks(1500), false);
        for (var seconds = 10; seconds < 180; seconds += 10)
            Assert.False(window.Observe(seconds, Ticks(1500 + seconds)));
        Assert.True(window.Observe(180, Ticks(1680)));
        window.Observe(180, Ticks(1700));
        Assert.Equal(180, window.WatchedSeconds);
    }

    [Fact]
    public void PauseAndBufferingAddNoTime()
    {
        var window = new PlaybackWindow(0, 0, false);
        window.Observe(30, Ticks(30), true);
        window.Observe(600, Ticks(30), true);
        window.Observe(610, Ticks(30), false);
        window.Observe(640, Ticks(60));
        window.Observe(700, Ticks(60));
        Assert.Equal(60, window.WatchedSeconds);
    }

    [Fact]
    public void SeeksDoNotAddSkippedMinutes()
    {
        var window = new PlaybackWindow(0, Ticks(1200), false);
        window.Observe(10, Ticks(1210));
        window.Observe(11, Ticks(300));
        window.Observe(12, Ticks(1800));
        window.Observe(32, Ticks(1820));
        Assert.Equal(30, window.WatchedSeconds);
    }

    [Fact]
    public void DoubleSpeedStillNeedsThreeWallClockMinutes()
    {
        var window = new PlaybackWindow(0, 0, false);
        for (var seconds = 10; seconds < 180; seconds += 10)
            Assert.False(window.Observe(seconds, Ticks(seconds * 2)));
        Assert.True(window.Observe(180, Ticks(360)));
    }
}
