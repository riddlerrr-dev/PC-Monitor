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
    public void EachWarningIsSentOncePerDeadlineAndTheShutdownAtTheDeadline()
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
        // Each box closes when the next warning comes, or at the deadline.
        Assert.Equal([TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(1)], _screen.Shown.Select(s => s.Timeout));
        // Nothing is scheduled in Windows ahead of time (it would show its own notices, and shutdown /a could cancel it).
        Assert.Empty(_power.Shutdowns);

        NotAllowed(Deadline);
        Assert.Equal(["PC Monitor: outside allowed hours."], _power.Shutdowns);
        Assert.Equal(3, _events.Count); // as with the hub: the warnings, then the shutdown itself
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
    public void UnblockingCallsOffTheCountdownEvenWithNoEndInSight(bool endWithinAWeek)
    {
        // Found on the test laptop: unblocked during the countdown, with the whole day allowed (no deadline within a
        // week), the countdown wasn't cancelled and the PC shut down.
        var now = Deadline.AddHours(-3);
        var deadline = endWithinAWeek ? Deadline : (DateTimeOffset?)null;
        NotAllowed(now, Reason.Blocked);

        _enforcer.Step(now.AddSeconds(20), new Verdict(true, Reason.Allowed, deadline), Settings, Clock);

        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
        Assert.False(_enforcer.ShutdownPending);
        _enforcer.Step(now.AddMinutes(5), new Verdict(true, Reason.Allowed, deadline), Settings, Clock);
        Assert.Empty(_power.Shutdowns); // the countdown's end passed: nothing sent
    }

    [Theory]
    [InlineData(true, "This PC is blocked right now. Shutting down in 60 seconds. Save your work.")]
    [InlineData(false, "It's outside the allowed hours. Shutting down in 60 seconds. Save your work.")]
    public void ACountdownCalledOffDoesntCountSoTheNextOneGetsItsCountdownToo(bool blocked, string countdown)
    {
        var reason = blocked ? Reason.Blocked : Reason.OutsideHours;
        // Found on the test laptop: Block, Unblock within the countdown, then Block again shut the PC down at once
        // ("attempt 2"). The called-off countdown never reached Windows, so it isn't an attempt.
        var now = Deadline.AddHours(-3);
        NotAllowed(now, reason);
        _enforcer.Step(now.AddSeconds(20), new Verdict(true, Reason.Allowed, null), Settings, Clock);

        NotAllowed(now.AddMinutes(2), reason);

        Assert.Empty(_power.Shutdowns);
        Assert.Equal([countdown, "Shutdown cancelled. This PC can stay on.", countdown], _screen.Shown.Select(s => s.Text));
        Assert.Equal(1, _enforcer.Attempts); // only the countdown under way
        Assert.DoesNotContain(_events, e => e.Message.Contains("attempt", StringComparison.Ordinal));
        NotAllowed(now.AddMinutes(3), reason);
        Assert.Single(_power.Shutdowns); // and it still shuts down when that countdown ends
    }

    [Theory]
    [InlineData(true, "Shutdown cancelled. This PC can stay on until 21:00.")]
    [InlineData(false, "Shutdown cancelled. This PC can stay on.")]
    public void UnblockingDuringTheCountdownSaysSo(bool endWithinAWeek, string expected)
    {
        var now = Deadline.AddHours(-3);
        NotAllowed(now, Reason.Blocked);

        _enforcer.Step(now.AddSeconds(50), new Verdict(true, Reason.Allowed, endWithinAWeek ? Deadline : null), Settings, Clock);

        // On top of the countdown box, which can't be closed early: up at least 30 seconds, and as long as that one.
        Assert.Equal((expected, Enforcer.CancelledNotice), _screen.Shown[^1]);
        _enforcer.Step(now.AddSeconds(52), new Verdict(true, Reason.Allowed, endWithinAWeek ? Deadline : null), Settings, Clock);
        Assert.Equal(2, _screen.Shown.Count); // once
    }

    [Fact]
    public void TheCancelledBoxOutlastsTheOldOne()
    {
        var now = Deadline.AddHours(-3);
        NotAllowed(now, Reason.Blocked);
        _enforcer.Step(now.AddSeconds(10), new Verdict(true, Reason.Allowed, Deadline), Settings, Clock);
        Assert.Equal(TimeSpan.FromSeconds(50), _screen.Shown[^1].Timeout); // the countdown box has 50 seconds left
    }

    [Fact]
    public void ExtraTimeDuringTheWarningsSaysSoInOneBox()
    {
        Allowed(Deadline.AddMinutes(-15));
        Allowed(Deadline.AddMinutes(-1));
        var later = Deadline.AddMinutes(10);

        Allowed(Deadline.AddSeconds(-50), later); // 10 minutes 50 seconds left: within the 15-minute warning

        Assert.Equal(3, _screen.Shown.Count);
        Assert.Equal(
            ("Shutdown cancelled. This PC can now stay on until 21:10, 11 minutes from now. Save your work before then.", TimeSpan.FromSeconds(350)),
            _screen.Shown[2]); // closes when the 5-minute warning is due
        Assert.Equal("11 minutes warning sent (shutdown at 21:10)", _events[^1].Message);
    }

    [Fact]
    public void ExtraTimeBeyondTheWarningsSaysSo()
    {
        Allowed(Deadline.AddMinutes(-5));
        Allowed(Deadline.AddMinutes(-4), Deadline.AddMinutes(30));
        Assert.Equal(("Shutdown cancelled. This PC can stay on until 21:30.", TimeSpan.FromMinutes(3)), _screen.Shown[^1]); // the 5-minute box had 3 minutes left
    }

    [Fact]
    public void LessTimeIsntCalledCancelled()
    {
        Allowed(Deadline.AddMinutes(-15));
        Allowed(Deadline.AddMinutes(-14), Deadline.AddMinutes(-5));
        Assert.Equal("This PC will shut down in 9 minutes (at 20:55). Save your work now.", _screen.Shown[^1].Text);
        Assert.DoesNotContain(_screen.Shown, s => s.Text.Contains("cancelled", StringComparison.Ordinal));
    }

    [Fact]
    public void AShutdownIsSoonDuringAnyCountdownOrTheLastMinute()
    {
        var soon = AgentWorker.ShutdownSoon;
        Assert.False(_enforcer.ShutdownWithin(Deadline, soon));
        Allowed(Deadline.AddMinutes(-5));
        Assert.False(_enforcer.ShutdownWithin(Deadline.AddMinutes(-5), soon));
        Assert.True(_enforcer.ShutdownWithin(Deadline.AddSeconds(-60), soon));

        _enforcer.NewSession();
        NotAllowed(Deadline.AddHours(1));
        Assert.True(_enforcer.ShutdownWithin(Deadline.AddHours(1), soon)); // the whole countdown
        NotAllowed(Deadline.AddHours(1).AddSeconds(60));
        Assert.False(_enforcer.ShutdownWithin(Deadline.AddHours(1).AddSeconds(60), soon)); // sent: nothing to wait for
    }

    [Fact]
    public void SigningInDuringACountdownShowsTheTimeLeft()
    {
        // Found on the test laptop: switched on outside the hours, the countdown was shown to nobody (the sign-in
        // screen), so whoever signed in during it had no warning.
        var now = Deadline.AddHours(1);
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now);
        Assert.Empty(_screen.Shown);

        _screen.Result = MessageResult.Shown; // Child signs in
        NotAllowed(now.AddSeconds(20));
        NotAllowed(now.AddSeconds(22));

        Assert.Equal([("It's outside the allowed hours. Shutting down in 40 seconds. Save your work.", TimeSpan.FromSeconds(40))], _screen.Shown);
        NotAllowed(now.AddSeconds(58));
        Assert.Empty(_power.Shutdowns);
        NotAllowed(now.AddSeconds(60));
        Assert.Single(_power.Shutdowns); // on time: there was enough left
    }

    [Fact]
    public void OnlyACountdownSomeoneSawHoldsBackAWake()
    {
        // Found on the test laptop: a Block that arrived while the screen was off started a countdown nobody saw, and
        // waking then carried on with it, with no power-on reported.
        var now = Deadline.AddHours(1);
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now);
        Assert.False(_enforcer.CountingDown);

        _screen.Result = MessageResult.Shown; // Child signs in and sees the time left
        NotAllowed(now.AddSeconds(20));
        Assert.True(_enforcer.CountingDown);
    }

    [Fact]
    public void ACountdownShownAtOnceHoldsBackAWake()
    {
        NotAllowed(Deadline.AddHours(1));
        Assert.True(_enforcer.CountingDown);
    }

    [Fact]
    public void SigningInAtTheLastMomentGetsThirtySecondsButOnlyOnce()
    {
        var now = Deadline.AddHours(1);
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked);

        _screen.Result = MessageResult.Shown;
        NotAllowed(now.AddSeconds(55), Reason.Blocked);
        Assert.Equal("This PC is blocked right now. Shutting down in 30 seconds. Save your work.", _screen.Shown[^1].Text);
        Assert.Contains("put the shutdown back to 22:01", _log.All, StringComparison.Ordinal);
        NotAllowed(now.AddSeconds(61), Reason.Blocked);
        Assert.Empty(_power.Shutdowns);

        // Locking and unlocking shows the box again, but doesn't put the shutdown off again.
        _screen.Person = null;
        NotAllowed(now.AddSeconds(70), Reason.Blocked);
        _screen.Person = "1:Child";
        NotAllowed(now.AddSeconds(72), Reason.Blocked);
        Assert.Equal("This PC is blocked right now. Shutting down in 13 seconds. Save your work.", _screen.Shown[^1].Text);
        NotAllowed(now.AddSeconds(85), Reason.Blocked);
        Assert.Single(_power.Shutdowns);
    }

    [Fact]
    public void ABoxForSomeoneWhoSignsInWaitsForTheHubSoItIsntOutOfDate()
    {
        // Found on the test laptop: switched on after an Unblock, the saved plan still said blocked, so the child signed
        // in to the countdown and then "Shutdown cancelled": two boxes, the first one wrong.
        var now = Deadline.AddHours(1);
        _enforcer.CanAskHub = true;
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked); // at the sign-in screen

        _screen.Result = MessageResult.Shown; // Child signs in
        NotAllowed(now.AddSeconds(3), Reason.Blocked);
        Assert.True(_enforcer.WaitingForHub);
        _enforcer.HubAnsweredAt = now.AddSeconds(4); // unblocked
        _enforcer.Step(now.AddSeconds(4), new Verdict(true, Reason.Allowed, null), Settings, Clock);
        _enforcer.Step(now.AddSeconds(6), new Verdict(true, Reason.Allowed, null), Settings, Clock);

        Assert.False(_enforcer.WaitingForHub);
        Assert.Empty(_screen.Shown); // nothing at all: the countdown was never seen, so its end isn't news either
    }

    [Fact]
    public void WithNoAnswerTheBoxShowsAfterTenSeconds()
    {
        var now = Deadline.AddHours(1);
        _enforcer.CanAskHub = true;
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked);

        _screen.Result = MessageResult.Shown;
        NotAllowed(now.AddSeconds(5), Reason.Blocked);
        NotAllowed(now.AddSeconds(10), Reason.Blocked);
        Assert.Empty(_screen.Shown);
        NotAllowed(now.AddSeconds(15), Reason.Blocked);

        Assert.Equal([("This PC is blocked right now. Shutting down in 45 seconds. Save your work.", TimeSpan.FromSeconds(45))], _screen.Shown);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABoxIsShownAtOnceWhenTheHubJustAnsweredOrIsKnownToBeOffline(bool hubJustAnswered)
    {
        var now = Deadline.AddHours(1);
        _enforcer.CanAskHub = hubJustAnswered;
        _enforcer.HubAnsweredAt = hubJustAnswered ? now.AddSeconds(4) : DateTimeOffset.MinValue;
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked);

        _screen.Result = MessageResult.Shown;
        NotAllowed(now.AddSeconds(5), Reason.Blocked);

        Assert.Equal("This PC is blocked right now. Shutting down in 55 seconds. Save your work.", _screen.Shown.Single().Text);
    }

    [Fact]
    public void LockingAndUnlockingWhileTheHubIsSlowCantStretchTheCountdown()
    {
        var now = Deadline.AddHours(1);
        _enforcer.CanAskHub = true; // the hub never answers
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked); // shutdown due at +60

        // Signs in with 5 seconds left: 30 seconds are claimed at once, so the shutdown can't come while the box waits.
        _screen.Result = MessageResult.Shown;
        NotAllowed(now.AddSeconds(55), Reason.Blocked);
        NotAllowed(now.AddSeconds(60), Reason.Blocked);
        Assert.Empty(_power.Shutdowns);
        NotAllowed(now.AddSeconds(65), Reason.Blocked); // the box, 10 seconds on: still 30 seconds to save work
        Assert.Equal("This PC is blocked right now. Shutting down in 30 seconds. Save your work.", _screen.Shown.Single().Text);

        // Lock and unlock, again and again: the box shows the time left, but nothing more is given.
        for (var t = 70; t < 90; t += 4)
        {
            _screen.Person = null;
            NotAllowed(now.AddSeconds(t), Reason.Blocked);
            _screen.Person = "1:Child";
            NotAllowed(now.AddSeconds(t + 2), Reason.Blocked);
        }

        Assert.Empty(_power.Shutdowns);
        NotAllowed(now.AddSeconds(95), Reason.Blocked);
        Assert.Single(_power.Shutdowns);
        // Put back twice, both for the one arrival: on signing in, then to 30 seconds from when the box showed.
        Assert.Equal(2, _log.Entries.Count(e => e.Message.Contains("put the shutdown back", StringComparison.Ordinal)));
    }

    [Fact]
    public void ACountdownNobodySawEndsWithNoCancelledBox()
    {
        var now = Deadline.AddHours(1);
        _screen.Result = MessageResult.NobodyThere;
        NotAllowed(now, Reason.Blocked);
        _screen.Result = MessageResult.Shown;
        _screen.Person = null; // the sign-in screen
        _enforcer.Step(now.AddSeconds(5), new Verdict(true, Reason.Allowed, null), Settings, Clock);

        Assert.Empty(_screen.Shown);
        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public void UnlockingDuringTheWarningsShowsTheCurrentOne()
    {
        Allowed(Deadline.AddMinutes(-15));
        _screen.Person = null; // locked
        Allowed(Deadline.AddMinutes(-12));
        _screen.Person = "1:Child"; // unlocked
        Allowed(Deadline.AddMinutes(-10));
        Allowed(Deadline.AddMinutes(-9));

        Assert.Equal(2, _screen.Shown.Count);
        Assert.Equal(("This PC will shut down in 10 minutes (at 21:00). Save your work now.", TimeSpan.FromMinutes(5)), _screen.Shown[1]);
        Assert.Single(_events); // shown again, not a new warning
        Assert.Equal(2, _screen.Shown.Count);
    }

    [Fact]
    public void SigningInJustBeforeTheDeadlinePutsTheShutdownBack()
    {
        _screen.Result = MessageResult.NobodyThere; // warned, but nobody was there
        for (var now = Deadline.AddMinutes(-16); now < Deadline.AddSeconds(-10); now = now.AddSeconds(2))
        {
            Allowed(now);
        }

        _screen.Result = MessageResult.Shown;
        Allowed(Deadline.AddSeconds(-10));
        Assert.Equal("This PC will shut down in 30 seconds (at 21:00). Save your work now.", _screen.Shown[^1].Text);
        NotAllowed(Deadline.AddSeconds(2));
        Assert.Empty(_power.Shutdowns);
        NotAllowed(Deadline.AddSeconds(20));
        Assert.Single(_power.Shutdowns);
    }

    [Fact]
    public void AFirstWarningWithSecondsLeftGivesThirtySeconds()
    {
        // Found on the test laptop: in Modern Standby the agent only runs now and then, and the 1-minute warning came
        // with 8 seconds left.
        Allowed(Deadline.AddSeconds(-8));

        Assert.Equal(("This PC will shut down in 30 seconds (at 21:00). Save your work now.", TimeSpan.FromSeconds(30)), _screen.Shown[^1]);
        Assert.Contains("put the shutdown back to 21:00", _log.All, StringComparison.Ordinal);
        Assert.Equal("30 seconds warning sent (shutdown at 21:00)", _events[^1].Message); // as the box says
        NotAllowed(Deadline.AddSeconds(20));
        Assert.Empty(_power.Shutdowns);
        NotAllowed(Deadline.AddSeconds(22));
        Assert.Single(_power.Shutdowns);
    }

    [Fact]
    public void WithNobodyAtTheScreenALastMomentWarningPutsNothingBack()
    {
        _screen.Result = MessageResult.NobodyThere; // for example the screen is off, in Modern Standby
        Allowed(Deadline.AddSeconds(-8));
        NotAllowed(Deadline);
        Assert.Single(_power.Shutdowns);
    }

    [Fact]
    public void SigningInWithNothingToComeShowsNothing()
    {
        _screen.Person = null;
        Allowed(Deadline.AddHours(-3));
        _screen.Person = "1:Child";
        Allowed(Deadline.AddHours(-3).AddSeconds(2));
        Assert.Empty(_screen.Shown);
    }

    [Fact]
    public void ExtraTimeCallsOffTheShutdownAndWarningsStartAgain()
    {
        Allowed(Deadline.AddMinutes(-15));
        Allowed(Deadline.AddMinutes(-5));
        var later = Deadline.AddMinutes(30);
        Allowed(Deadline.AddMinutes(-4), later);
        Assert.Contains("Cancelled the pending shutdown: now allowed until 21:30", _log.All, StringComparison.Ordinal);
        Assert.Equal(2, _events.Count); // no warning yet for 21:30: 34 minutes away
        Allowed(Deadline.AddSeconds(5), later);
        Assert.Empty(_power.Shutdowns); // 21:00 passed while allowed
        Allowed(later.AddMinutes(-15), later);
        Assert.Equal("15 minutes warning sent (shutdown at 21:30)", _events[^1].Message);
    }

    [Fact]
    public void AtTheDeadlineItShutsDownAtOnceAndAgainIfStillOn()
    {
        Allowed(Deadline.AddMinutes(-1));
        NotAllowed(Deadline);
        Assert.Single(_power.Shutdowns);
        NotAllowed(Deadline.AddSeconds(10)); // Windows is shutting down
        Assert.Single(_power.Shutdowns);

        // Still on 30 seconds later: sent again, and reported as the hub does.
        NotAllowed(Deadline + Enforcer.RetryAfterShutdown);
        Assert.Equal(2, _power.Shutdowns.Count);
        Assert.Equal(("shutdown_sent", "Shutdown sent immediately, outside allowed hours"), _events[^1]);
        Assert.Equal("It's outside the allowed hours. Shutting down now.", _screen.Shown[^1].Text);

        NotAllowed(Deadline + Enforcer.RetryAfterShutdown + Enforcer.RetryAfterShutdown);
        Assert.Equal("Shutdown sent immediately, outside allowed hours (attempt 2)", _events[^1].Message);
    }

    [Fact]
    public void SwitchedOnOutsideAllowedHoursGetsTheCountdown()
    {
        var now = Deadline.AddHours(1);
        NotAllowed(now);
        Assert.Empty(_power.Shutdowns); // counted down by the agent, not by Windows
        var box = _screen.Shown.Single();
        Assert.Equal("It's outside the allowed hours. Shutting down in 60 seconds. Save your work.", box.Text);
        Assert.Equal(TimeSpan.FromSeconds(60), box.Timeout);
        Assert.Equal(("shutdown_sent", "Shutdown sent in 60s, outside allowed hours"), _events.Single());

        NotAllowed(now.AddSeconds(59));
        Assert.Empty(_power.Shutdowns);
        NotAllowed(now.AddSeconds(60));
        Assert.Equal(["PC Monitor: outside allowed hours."], _power.Shutdowns);
        Assert.Single(_events);

        NotAllowed(now.AddSeconds(89));
        Assert.Single(_power.Shutdowns);
        NotAllowed(now.AddSeconds(90)); // still on 30 seconds later
        Assert.Equal(2, _power.Shutdowns.Count);
        Assert.Equal("Shutdown sent immediately, outside allowed hours (attempt 2)", _events[^1].Message);
    }

    [Fact]
    public void ABlockGetsItsOwnCountdownEvenAfterWarnings()
    {
        Allowed(Deadline.AddMinutes(-15));
        NotAllowed(Deadline.AddMinutes(-14), Reason.Blocked);
        Assert.Equal("This PC is blocked right now. Shutting down in 60 seconds. Save your work.", _screen.Shown[^1].Text);
        Assert.Equal("Shutdown sent in 60s, blocked", _events[^1].Message);
        NotAllowed(Deadline.AddMinutes(-13), Reason.Blocked);
        Assert.Equal(["PC Monitor: blocked."], _power.Shutdowns);
    }

    [Fact]
    public void AWrongClockIsWordedWithoutBlame()
    {
        NotAllowed(Deadline, Reason.ClockWrong);
        Assert.Equal("Shutdown sent in 60s, the PC's clock looked wrong", _events.Single().Message);
        Assert.StartsWith("This PC's clock looks wrong", _screen.Shown.Single().Text, StringComparison.Ordinal);
    }

    [Fact]
    public void PausedEnforcementCallsOffAndDoesNothingElse()
    {
        Allowed(Deadline.AddMinutes(-5));
        var paused = Settings with { Enabled = false };
        NotAllowed(Deadline.AddMinutes(10), settings: paused);
        Assert.Contains("Cancelled the pending shutdown: enforcement is paused", _log.All, StringComparison.Ordinal);
        NotAllowed(Deadline.AddHours(1), settings: paused);
        Assert.Empty(_power.Shutdowns);
        Assert.False(_enforcer.ShutdownPending);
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
        // The countdown ends after 60 seconds; then 24 tries, at most one every 10 seconds: the 1st, 10th and 20th.
        Assert.Equal(3, failures.Count);
        Assert.Equal("Shutdown command failed, retrying: Windows error 5 (Access is denied.)", failures[0]);
        Assert.EndsWith("(failed 10 times in a row)", failures[1], StringComparison.Ordinal);

        _power.Failure = null;
        NotAllowed(now.AddSeconds(10));
        Assert.Single(_power.Shutdowns);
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
