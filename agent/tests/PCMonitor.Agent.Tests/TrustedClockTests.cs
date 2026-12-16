namespace PCMonitor.Agent.Tests;

public class TrustedClockTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);

    private static TimeState Saved(DateTimeOffset trusted, bool setBack = false) =>
        new() { Trusted = TrustedClock.Iso(trusted), SetBack = setBack };

    [Fact]
    public void ChangingTheClockWhileTheAgentRunsChangesNothing()
    {
        var time = new ManualTime(Start);
        var clock = new TrustedClock(time);
        clock.Start(null);
        time.Advance(TimeSpan.FromMinutes(10));
        time.SetClock(Start.AddHours(-5)); // set back
        Assert.Equal(Start.AddMinutes(10), clock.Now);
        time.SetClock(Start.AddDays(3)); // set forward
        Assert.Equal(Start.AddMinutes(10), clock.Now);
        Assert.False(clock.SetBack);
    }

    [Fact]
    public void AClockChangedWhileRunningIsReportedOnceUntilItIsRightAgain()
    {
        var time = new ManualTime(Start);
        var clock = new TrustedClock(time);
        clock.Start(null);
        time.SetClock(Start.AddHours(-3));
        var report = clock.Watch();
        Assert.NotNull(report);
        Assert.Contains("3 hours behind", report.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("child", report.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(clock.Watch());
        time.SetClock(Start.AddMinutes(1)); // put right
        Assert.Null(clock.Watch());
        time.SetClock(Start.AddHours(2));
        Assert.Contains("2 hours ahead", clock.Watch()?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AtStartAClockEarlierThanTheSavedTimeCountsAsSetBack()
    {
        var time = new ManualTime(Start.AddHours(-2)); // the clock was set back 2 hours while the PC was off
        var clock = new TrustedClock(time);
        var report = clock.Start(Saved(Start));
        Assert.True(clock.SetBack);
        Assert.Equal(Start, clock.Now); // the saved time, carried on
        Assert.NotNull(report);
        Assert.Contains("2 hours behind", report.Message, StringComparison.Ordinal);
        Assert.Contains("clock battery may be flat", report.Message, StringComparison.Ordinal);
        Assert.Null(clock.Watch()); // already reported
        Assert.True(clock.Save(null).SetBack); // saved, so a restart doesn't clear it
    }

    [Fact]
    public void AFlatClockBatteryIsSetBackToo()
    {
        var time = new ManualTime(new DateTimeOffset(2009, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var clock = new TrustedClock(time);
        Assert.Contains("behind", clock.Start(Saved(Start))?.Message, StringComparison.Ordinal);
        Assert.True(clock.SetBack);
    }

    [Fact]
    public void SetBackStaysAfterARestartUntilTheHubIsReached()
    {
        var time = new ManualTime(Start.AddHours(-2));
        var clock = new TrustedClock(time);
        Assert.Null(clock.Start(Saved(Start, setBack: true))); // not reported a second time
        Assert.True(clock.SetBack);

        var hubTime = Start.AddMinutes(30);
        Assert.Null(clock.FromHub(hubTime)); // still well off, but the same episode: already reported
        Assert.False(clock.SetBack);
        Assert.Equal(hubTime, clock.Now);
        time.SetClock(hubTime);
        Assert.Null(clock.FromHub(hubTime)); // put right: a later difference is a new episode
        time.SetClock(hubTime.AddHours(-1));
        Assert.Contains("60 minutes behind the hub's", clock.FromHub(hubTime)?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AClockAWhileAheadOfTheSavedTimeIsUsed()
    {
        // Normal: the PC was off for a day. The later time is used, and nothing is reported.
        var time = new ManualTime(Start.AddDays(1));
        var clock = new TrustedClock(time);
        Assert.Null(clock.Start(Saved(Start)));
        Assert.False(clock.SetBack);
        Assert.Equal(Start.AddDays(1), clock.Now);
    }

    [Fact]
    public void ALittleSlowIsAllowed()
    {
        var time = new ManualTime(Start.AddSeconds(-90));
        var clock = new TrustedClock(time);
        Assert.Null(clock.Start(Saved(Start)));
        Assert.False(clock.SetBack);
        Assert.Equal(Start, clock.Now); // the later of the two
    }

    [Fact]
    public void AClockSetForwardOfflineCantBeTold()
    {
        // The known limit: set forward in the BIOS while off, started offline. It looks like time passing.
        var time = new ManualTime(Start.AddDays(2));
        var clock = new TrustedClock(time);
        Assert.Null(clock.Start(Saved(Start)));
        Assert.Equal(Start.AddDays(2), clock.Now);
        // Reaching the hub puts it right, and reports it.
        Assert.Contains("2 days ahead of the hub's", clock.FromHub(Start.AddMinutes(5))?.Message, StringComparison.Ordinal);
        Assert.Equal(Start.AddMinutes(5), clock.Now);
    }

    [Fact]
    public void AtResumeTheCounterCarriesOnAndASetBackClockIsCaught()
    {
        var time = new ManualTime(Start);
        var clock = new TrustedClock(time);
        clock.Start(null);
        // Asleep for 8 hours: the counter counts it; the clock, set back in the BIOS meanwhile, says only 1 hour passed.
        time.Advance(TimeSpan.FromHours(8));
        time.SetClock(Start.AddHours(1));
        Assert.NotNull(clock.Resume());
        Assert.True(clock.SetBack);
        Assert.Equal(Start.AddHours(8), clock.Now);
    }

    [Fact]
    public void AtResumeAClockAheadOfTheCounterIsUsed()
    {
        // If the counter didn't count the sleep (or less of it), the later time is taken: never extra time.
        var time = new ManualTime(Start);
        var clock = new TrustedClock(time);
        clock.Start(null);
        time.Counter += TimeSpan.FromHours(1);
        time.SetClock(Start.AddHours(8));
        Assert.Null(clock.Resume());
        Assert.Equal(Start.AddHours(8), clock.Now);
    }

    [Fact]
    public void TheHubsTimeAlwaysWins()
    {
        var time = new ManualTime(Start);
        var clock = new TrustedClock(time);
        clock.Start(null);
        Assert.Null(clock.FromHub(Start.AddMinutes(4))); // within 5 minutes: nothing to report
        Assert.Equal(Start.AddMinutes(4), clock.Now);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(Start.AddMinutes(4).AddSeconds(30), clock.Now);
    }

    [Theory]
    [InlineData(30, "1 minute")]
    [InlineData(600, "10 minutes")]
    [InlineData(7200, "2 hours")]
    [InlineData(3 * 86400, "3 days")]
    [InlineData(7170, "2 hours")] // 1 hour 59.5 minutes
    [InlineData(2 * 86400 - 300, "2 days")]
    public void DifferencesAreInPlainWords(int seconds, string words) =>
        Assert.Equal(words, TrustedClock.Describe(TimeSpan.FromSeconds(seconds)));
}
