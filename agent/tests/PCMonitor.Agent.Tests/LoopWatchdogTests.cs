namespace PCMonitor.Agent.Tests;

public class LoopWatchdogTests
{
    private TimeSpan _awake = TimeSpan.FromHours(1);
    private readonly List<string> _stalls = [];

    private LoopWatchdog Watchdog() => new(() => _awake, _stalls.Add);

    [Fact]
    public void ALoopThatKeepsComingRoundIsLeftAlone()
    {
        using var watchdog = Watchdog();
        for (var i = 0; i < 100; i++)
        {
            watchdog.Expect(TimeSpan.Zero);
            _awake += TimeSpan.FromSeconds(1);
            watchdog.Expect(TimeSpan.FromSeconds(2));
            _awake += TimeSpan.FromSeconds(2);
            Assert.False(watchdog.Check());
        }

        Assert.Empty(_stalls);
    }

    [Fact]
    public void APassStuckForMoreThanTwoMinutesEndsTheServiceOnce()
    {
        using var watchdog = Watchdog();
        watchdog.Expect(TimeSpan.Zero);
        _awake += LoopWatchdog.StallLimit;
        Assert.False(watchdog.Check());
        _awake += TimeSpan.FromSeconds(1);
        Assert.True(watchdog.Check());
        Assert.True(watchdog.Check());
        Assert.Contains("stalled for more than 2 minutes", Assert.Single(_stalls), StringComparison.Ordinal);
    }

    [Fact]
    public void ALongWaitTheLoopAskedForIsNotAStall()
    {
        using var watchdog = Watchdog();
        watchdog.Expect(TimeSpan.FromMinutes(3)); // the lockdown retry
        _awake += TimeSpan.FromMinutes(4);
        Assert.False(watchdog.Check());
        _awake += TimeSpan.FromMinutes(2);
        Assert.True(watchdog.Check());
    }

    [Fact]
    public void NothingIsWatchedBeforeTheLoopStartsOrAfterItStops()
    {
        using var watchdog = Watchdog();
        _awake += TimeSpan.FromHours(5);
        Assert.False(watchdog.Check());
        watchdog.Expect(TimeSpan.Zero);
        watchdog.Stop();
        _awake += TimeSpan.FromHours(5);
        Assert.False(watchdog.Check());
    }

    [Fact]
    public void TheClockItUsesSkipsSleep() =>
        Assert.True(LoopWatchdog.AwakeTime() > TimeSpan.Zero); // QueryUnbiasedInterruptTime answers
}
