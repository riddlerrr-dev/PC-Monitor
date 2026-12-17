namespace PCMonitor.Agent.Tests;

/// <summary>Waking, from Windows' resume signal and, with Modern Standby, the screen coming on.</summary>
public sealed class WakeSignalTests : IDisposable
{
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 16, 22, 0, 0, TimeSpan.Zero));
    private readonly WakeSignal _wake;

    public WakeSignalTests() => _wake = new WakeSignal(_time);

    public void Dispose() => _wake.Dispose();

    [Fact]
    public void AResumeIsAWake()
    {
        _wake.Resumed();
        Assert.True(_wake.TakeResumed());
        Assert.Equal((TimeSpan.Zero, "resume"), _wake.Take());
        Assert.False(_wake.TakeResumed());
    }

    [Fact]
    public void WithModernStandbyTheScreenComingOnIsTheWake()
    {
        // Found on the test laptop: Windows said "resumed" a few seconds after it went into standby, or not at all.
        _wake.ScreenChanged(on: false);
        Assert.True(_wake.ScreenOff);
        _time.Advance(TimeSpan.FromSeconds(6));
        _wake.Resumed();
        Assert.False(_wake.TakeResumed()); // while the screen is off: ignored

        _time.Advance(TimeSpan.FromMinutes(10));
        _wake.ScreenChanged(on: true);
        Assert.True(_wake.TakeResumed());
    }

    [Fact]
    public void AResumeAndTheScreenComingOnTogetherAreOneWake()
    {
        _wake.ScreenChanged(on: false);
        _time.Advance(TimeSpan.FromMinutes(10));
        _wake.ScreenChanged(on: true);
        Assert.True(_wake.TakeResumed());
        _time.Advance(TimeSpan.FromSeconds(3));
        _wake.Resumed();
        Assert.False(_wake.TakeResumed());

        _time.Advance(WakeSignal.SameWake);
        _wake.Resumed(); // a later one counts again
        Assert.True(_wake.TakeResumed());
    }

    [Fact]
    public void TheScreenOnWithoutHavingBeenOffIsNoWake()
    {
        _wake.ScreenChanged(on: true); // Windows tells the current state when the agent starts listening
        _wake.ScreenChanged(on: true); // dimmed, then on again
        Assert.False(_wake.TakeResumed());
    }
}
