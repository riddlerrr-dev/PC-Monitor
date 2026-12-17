using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

/// <summary>Waking, from Windows' resume signal and, with Modern Standby, the screen coming on.</summary>
public sealed class WakeSignalTests : IDisposable
{
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 12, 16, 22, 0, 0, TimeSpan.Zero));
    private readonly FakeStandbyLog _standby = new();
    private readonly CapturedLog _log = new();
    private readonly WakeSignal _wake;

    public WakeSignalTests() => _wake = new WakeSignal(_time, _standby, _log);

    private void ScreenOffFor(TimeSpan off)
    {
        _wake.ScreenChanged(on: false);
        _time.Advance(off);
        _wake.ScreenChanged(on: true);
    }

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
    public void ABlinkOfTheScreenIsntAWakeEvenIfWindowsDippedIntoStandby()
    {
        // Found on the test laptop: Start, Shut down went into standby for a few seconds and came back, twice, and
        // each blink of the screen was reported as the PC waking.
        ScreenOffFor(TimeSpan.FromSeconds(10));

        Assert.False(_wake.TakeResumed());
        Assert.False(_wake.Deciding);
        Assert.Empty(_standby.Asked);
        Assert.Contains("Screen on after 10 seconds off: too short to be a sleep", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public void TheScreenGoingOffOnItsOwnIsntAWake()
    {
        _standby.Entered = false; // idle: the screen went off, but Windows stayed awake
        ScreenOffFor(TimeSpan.FromMinutes(5));

        Assert.False(_wake.TakeResumed());
        Assert.True(_wake.Deciding); // the standby may yet reach the log
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(_wake.TakeResumed());
        _time.Advance(WakeSignal.StandbyLogWait);
        Assert.False(_wake.TakeResumed());

        Assert.False(_wake.Deciding);
        Assert.Contains("Windows didn't go into standby", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public void ARealSleepIsAWake()
    {
        ScreenOffFor(TimeSpan.FromMinutes(2));

        Assert.True(_wake.Deciding);
        Assert.True(_wake.TakeResumed());
        Assert.False(_wake.Deciding);
        Assert.True(_standby.Asked.Single() >= TimeSpan.FromMinutes(2)); // the whole time the screen was off
        Assert.Contains("Windows was in standby: woke", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public void AStandbyThatReachesTheLogLateStillCounts()
    {
        _standby.Entered = false;
        ScreenOffFor(TimeSpan.FromMinutes(2));
        Assert.False(_wake.TakeResumed());

        _time.Advance(TimeSpan.FromSeconds(2));
        _standby.Entered = true;
        Assert.True(_wake.TakeResumed());
    }

    [Fact]
    public void WhenTheLogCantBeReadThirtySecondsOffCountsAsAWake()
    {
        _standby.Entered = null;
        ScreenOffFor(TimeSpan.FromSeconds(40));

        Assert.True(_wake.TakeResumed());
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith("Can't read Windows' log", StringComparison.Ordinal));
    }

    [Fact]
    public void TheScreenOnWithoutHavingBeenOffIsNoWake()
    {
        _wake.ScreenChanged(on: true); // Windows tells the current state when the agent starts listening
        _wake.ScreenChanged(on: true); // dimmed, then on again
        Assert.False(_wake.TakeResumed());
    }
}
