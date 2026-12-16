namespace PCMonitor.Agent.Tests;

/// <summary>Warnings and shutdowns, as tests/test_monitor.py checks them for the hub.</summary>
public class EnforcerTests
{
    private static readonly DateTimeOffset Deadline = new(2026, 12, 15, 21, 0, 0, TimeSpan.Zero);
    private static readonly EnforcementSettings Settings = new([15, 5, 1], 60, true);

    private readonly FakePower _power = new();
    private readonly FakeScreen _screen = new();
    private readonly List<(string Type, string Message)> _events = [];
    private readonly CapturedLog _log = new();
    private readonly Enforcer _enforcer;

    public EnforcerTests()
    {
        _enforcer = new Enforcer(_power, _screen, (type, message) => _events.Add((type, message)), _log);
        _enforcer.NewSession();
    }

    private static string Clock(DateTimeOffset t) => t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private void Allowed(DateTimeOffset now, DateTimeOffset? deadline = null, EnforcementSettings? settings = null) =>
        _enforcer.Step(now, new Verdict(true, Reason.Allowed, deadline ?? Deadline), settings ?? Settings, Clock);

    private void NotAllowed(DateTimeOffset now, Reason reason = Reason.OutsideHours, EnforcementSettings? settings = null) =>
        _enforcer.Step(now, new Verdict(false, reason, null), settings ?? Settings, Clock);

    [Fact]
    public void EachWarningIsSentOncePerDeadlineWithTodaysWording()
    {
        for (var now = Deadline.AddMinutes(-20); now < Deadline; now = now.AddSeconds(2))
        {
            Allowed(now);
        }

        Assert.Equal(
            ["This PC will shut down in 15 minutes (at 21:00). Save your work now.",
             "This PC will shut down in 5 minutes (at 21:00). Save your work now.",
             "This PC will shut down in 1 minute (at 21:00). Save your work now."],
            _screen.Shown.Select(s => s.Text));
        Assert.Equal(
            ["15 minutes warning sent (shutdown at 21:00)", "5 minutes warning sent (shutdown at 21:00)", "1 minute warning sent (shutdown at 21:00)"],
            _events.Select(e => e.Message));
        Assert.All(_events, e => Assert.Equal("warning", e.Type));
        // Windows' shutdown is scheduled for the deadline each time.
        Assert.Equal([900, 300, 60], _power.Shutdowns.Select(s => s.Seconds));
        // Each box closes when the next warning comes, or at the deadline.
        Assert.Equal([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(1)], _screen.Shown.Select(s => s.Timeout));
    }

    [Fact]
    public void SwitchedOnInsideTheLastMinutesGetsOneWarning()
    {
        Allowed(Deadline.AddMinutes(-3));
        Assert.Single(_events);
        Assert.Equal("3 minutes warning sent (shutdown at 21:00)", _events[0].Message);
        Allowed(Deadline.AddMinutes(-2));
        Assert.Single(_events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnblockingCancelsTheCountdownEvenWithNoEndInSight(bool endWithinAWeek)
    {
        // Found on the test laptop: unblocked during the countdown, with the whole day allowed (no deadline within a
        // week), the countdown wasn't cancelled and the PC shut down.
        var now = Deadline.AddHours(-3);
        var deadline = endWithinAWeek ? Deadline : (DateTimeOffset?)null;
        NotAllowed(now, Reason.Blocked);
        Assert.Single(_power.Shutdowns);

        _enforcer.Step(now.AddSeconds(20), new Verdict(true, Reason.Allowed, deadline), Settings, Clock);

        Assert.Equal(1, _power.Cancels);
        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
        _enforcer.Step(now.AddMinutes(5), new Verdict(true, Reason.Allowed, deadline), Settings, Clock);
        Assert.Single(_power.Shutdowns); // nothing new sent
    }

    [Fact]
    public void ExtraTimeCancelsTheShutdownAndWarningsStartAgain()
    {
        Allowed(Deadline.AddMinutes(-15));
        Allowed(Deadline.AddMinutes(-5));
        var later = Deadline.AddMinutes(30);
        Allowed(Deadline.AddMinutes(-4), later);
        Assert.Equal(1, _power.Cancels);
        Assert.Contains("now allowed until 21:30", _log.All, StringComparison.Ordinal);
        Assert.Equal(2, _events.Count); // no warning yet for 21:30: 34 minutes away
        Allowed(later.AddMinutes(-15), later);
        Assert.Equal("15 minutes warning sent (shutdown at 21:30)", _events[^1].Message);
    }

    [Fact]
    public void AfterTheDeadlineItWaitsForWindowsThenShutsDownAgainAtOnce()
    {
        Allowed(Deadline.AddMinutes(-1));
        // Windows should have shut down at 21:00. If it is still on (shutdown /a), the agent steps in.
        NotAllowed(Deadline.AddSeconds(10));
        Assert.Single(_power.Shutdowns);
        NotAllowed(Deadline + Enforcer.RetryAfterShutdown);
        Assert.Equal(2, _power.Shutdowns.Count);
        Assert.Equal(0, _power.Shutdowns[^1].Seconds);
        Assert.Equal(("shutdown_sent", "Shutdown sent immediately, outside allowed hours"), _events[^1]);
        Assert.Equal("It's outside the allowed hours. Shutting down now.", _screen.Shown[^1].Text);

        // Cancelled again: again 30 seconds later, counted.
        NotAllowed(Deadline + Enforcer.RetryAfterShutdown + Enforcer.RetryAfterShutdown);
        Assert.Equal("Shutdown sent immediately, outside allowed hours (attempt 2)", _events[^1].Message);
    }

    [Fact]
    public void SwitchedOnOutsideAllowedHoursGetsTheCountdown()
    {
        var now = Deadline.AddHours(1);
        NotAllowed(now);
        Assert.Equal((60, "PC Monitor: outside allowed hours."), _power.Shutdowns.Single());
        Assert.Equal("It's outside the allowed hours. Shutting down in 60 seconds. Save your work.", _screen.Shown.Single().Text);
        Assert.Equal(("shutdown_sent", "Shutdown sent in 60s, outside allowed hours"), _events.Single());

        // Nothing more while Windows counts down, and a little after.
        NotAllowed(now.AddSeconds(60));
        NotAllowed(now.AddSeconds(89));
        Assert.Single(_power.Shutdowns);
        // shutdown /a as Child: still on 30 seconds after the countdown, so it shuts down at once.
        NotAllowed(now.AddSeconds(90));
        Assert.Equal(0, _power.Shutdowns[^1].Seconds);
        Assert.Equal("Shutdown sent immediately, outside allowed hours (attempt 2)", _events[^1].Message);
    }

    [Fact]
    public void ABlockGetsItsOwnCountdownEvenAfterWarnings()
    {
        Allowed(Deadline.AddMinutes(-15));
        NotAllowed(Deadline.AddMinutes(-14), Reason.Blocked);
        Assert.Equal(60, _power.Shutdowns[^1].Seconds);
        Assert.Equal("This PC is blocked right now. Shutting down in 60 seconds. Save your work.", _screen.Shown[^1].Text);
        Assert.Equal("Shutdown sent in 60s, blocked", _events[^1].Message);
    }

    [Fact]
    public void AWrongClockIsWordedWithoutBlame()
    {
        NotAllowed(Deadline, Reason.ClockWrong);
        Assert.Equal("Shutdown sent in 60s, the PC's clock looked wrong", _events.Single().Message);
        Assert.StartsWith("This PC's clock looks wrong", _screen.Shown.Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void BecomingAllowedCancelsTheCountdown()
    {
        NotAllowed(Deadline.AddHours(-6), Reason.Blocked);
        Allowed(Deadline.AddHours(-6).AddSeconds(20)); // unblocked from the dashboard
        Assert.Equal(1, _power.Cancels);
        Assert.False(_enforcer.ShutdownPending);
    }

    [Fact]
    public void PausedEnforcementCancelsAndDoesNothingElse()
    {
        Allowed(Deadline.AddMinutes(-5));
        var paused = Settings with { Enabled = false };
        NotAllowed(Deadline.AddMinutes(10), settings: paused);
        Assert.Equal(1, _power.Cancels);
        NotAllowed(Deadline.AddHours(1), settings: paused);
        Assert.Single(_power.Shutdowns);
        Assert.Equal(1, _power.Cancels);
    }

    [Fact]
    public void FailuresAreRetriedAndReportedOnTheFirstAndEveryTenth()
    {
        _power.Failure = "Windows error 5 (Access is denied.)";
        var now = Deadline.AddHours(1);
        for (var i = 0; i < 300; i++)
        {
            NotAllowed(now);
            now = now.AddSeconds(1);
        }

        var failures = _events.Where(e => e.Type == "shutdown_failed").Select(e => e.Message).ToList();
        Assert.Equal(4, failures.Count); // 30 tries, at most one every 10 seconds: the 1st, 10th, 20th and 30th
        Assert.Equal("Shutdown command failed, retrying: Windows error 5 (Access is denied.)", failures[0]);
        Assert.EndsWith("(failed 10 times in a row)", failures[1], StringComparison.Ordinal);
        Assert.Empty(_screen.Shown); // nothing shown until a shutdown is really on its way

        _power.Failure = null;
        NotAllowed(now.AddSeconds(10));
        Assert.Single(_power.Shutdowns);
        Assert.Equal(60, _power.Shutdowns[0].Seconds);
    }

    [Fact]
    public void ANewSessionStartsAfresh()
    {
        Allowed(Deadline.AddMinutes(-5));
        _enforcer.NewSession();
        Allowed(Deadline.AddMinutes(-4));
        Assert.Equal(2, _events.Count(e => e.Type == "warning"));
    }

    [Theory]
    [InlineData(29, "1 minute")]
    [InlineData(90, "2 minutes")] // 1.5 rounds to even, as Python does
    [InlineData(150, "2 minutes")] // 2.5 too
    [InlineData(900, "15 minutes")]
    public void MinutesAreRoundedAsTheHubDoes(double seconds, string words) => Assert.Equal(words, Enforcer.Minutes(seconds));
}
