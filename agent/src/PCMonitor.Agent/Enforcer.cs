namespace PCMonitor.Agent;

/// <summary>The plan's settings for warnings and shutdowns.</summary>
internal sealed record EnforcementSettings(IReadOnlyList<int> Warnings, int GraceSeconds, bool Enabled)
{
    public static EnforcementSettings Of(Plan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(plan.Warnings, plan.GraceSeconds, plan.EnforcementEnabled);
    }
}

/// <summary>Reports an event to the hub (it is queued, and sent once the hub can be reached).</summary>
internal delegate void ReportEvent(string type, string message);

/// <summary>
/// Warnings and shutdowns, as the hub does them today over SSH (<c>monitor._allowed</c> and <c>_not_allowed</c>, and
/// <c>state.EnforcementSession</c>), so the child sees the same thing whichever enforces (docs/decisions/0004).
/// <list type="bullet">
/// <item>Warnings at the minutes in <c>warnings</c> before the end of the allowed time, each once per deadline.</item>
/// <item>Switched on or resumed outside the allowed time: a <c>grace_seconds</c> countdown, then shutdown.</item>
/// <item>The agent does the timing itself (decided at the #17 laptop tests): Windows' shutdown is never scheduled in
/// advance, as Windows then shows its own "you're about to be signed out" notices on top of the agent's, and a
/// standard user can cancel it (<c>shutdown /a</c>). When the deadline or the countdown is reached, the shutdown is
/// sent with no delay.</item>
/// <item>If the deadline moves (extra time, unblocked, a new plan) before then, the shutdown is called off and
/// warnings start again for the new deadline.</item>
/// <item>If the PC is still on <see cref="RetryAfterShutdown"/> after a shutdown was sent, it is sent again, and
/// attempts are counted.</item>
/// <item>Failures are retried every <see cref="RetryAfterFailure"/> and reported on the first and every tenth.</item>
/// <item>Someone who signs in or unlocks during a countdown or a warning period gets the box again, with the time
/// left. If that is under <see cref="MinimumNotice"/>, the shutdown is put back to give them that long, once per
/// shutdown, so locking and unlocking can't keep putting it off.</item>
/// <item>When the PC becomes allowed for longer (Unblock, extra time), a "Shutdown cancelled" box with the new end
/// time goes on top of the old one, which can't be closed early (<c>WTSSendMessageW</c> has no way to), and stays up
/// at least as long as it.</item>
/// </list>
/// It applies to the whole PC, whoever is signed in.
/// </summary>
internal sealed partial class Enforcer(IPower power, IMessenger messenger, ReportEvent report, ILogger logger)
{
    /// <summary>
    /// How long Windows is given to shut down before the agent sends the shutdown again. The hub waits 45 or 90 seconds
    /// because it works over SSH; the agent is on the PC.
    /// </summary>
    public static readonly TimeSpan RetryAfterShutdown = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(10);

    /// <summary>The least time to save work that someone signing in during a countdown or warning gets.</summary>
    public static readonly TimeSpan MinimumNotice = TimeSpan.FromSeconds(30);

    /// <summary>The "Shutdown cancelled" box stays up at least this long.</summary>
    public static readonly TimeSpan CancelledNotice = TimeSpan.FromSeconds(30);

    /// <summary>A message the hub sent closes itself after this long.</summary>
    public static readonly TimeSpan MessageTimeout = TimeSpan.FromMinutes(30);

    private readonly Dictionary<DateTimeOffset, HashSet<int>> _warned = [];
    private Pending? _pending;
    private DateTimeOffset _holdUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _warnedThisSession;
    private bool _blockSent;
    private int _failStreak;
    private string? _atScreen;
    private bool _shownThisStep;
    private DateTimeOffset _now;
    private DateTimeOffset _boxUntil = DateTimeOffset.MinValue;
    private DateTimeOffset? _owedSince;

    /// <summary>Shutdowns sent since the PC was switched on.</summary>
    public int Attempts { get; private set; }

    /// <summary>Whether the agent means to shut the PC down: warned of, counting down, or sent.</summary>
    public bool ShutdownPending => _pending is not null;

    /// <summary>
    /// Counting down to a shutdown someone has seen, or one was sent: a wake now carries on rather than starting again,
    /// so sleeping can't buy time. A countdown nobody saw (it started at the sign-in screen or while the screen was off)
    /// doesn't hold back a wake: that is reported as a power-on and gets the full countdown.
    /// </summary>
    public bool CountingDown => _pending is { } p && (p.Sent || (p.Deadline is null && p.Seen));

    /// <summary>
    /// Whether a shutdown is still to come within <paramref name="within"/> (any countdown): the agent then checks in
    /// often, so an Unblock or extra time reaches it in time.
    /// </summary>
    public bool ShutdownWithin(DateTimeOffset now, TimeSpan within) =>
        _pending is { Sent: false } p && (p.Deadline is null || p.At - now <= within);

    /// <summary>
    /// How long a box owed to someone who just signed in or unlocked waits for the hub's answer, so it isn't out of date
    /// (an Unblock may be on its way).
    /// </summary>
    public static readonly TimeSpan ArrivalWait = TimeSpan.FromSeconds(10);

    /// <summary>A plan this recent needs no fresh check-in before a box is shown.</summary>
    public static readonly TimeSpan FreshEnough = TimeSpan.FromSeconds(2);

    /// <summary>Whether the hub may be asked before a box is shown: paired, and not known to be offline.</summary>
    public bool CanAskHub { get; set; }

    /// <summary>The trusted time of the hub's last answer.</summary>
    public DateTimeOffset HubAnsweredAt { get; set; } = DateTimeOffset.MinValue;

    /// <summary>A box for someone who just arrived is waiting for the hub's answer: check in now.</summary>
    public bool WaitingForHub { get; private set; }

    /// <summary>
    /// The PC woke during a countdown, which carries on: whoever is at the screen counts as just arrived, so they get
    /// the box with the time left (and at least <see cref="MinimumNotice"/>, once).
    /// </summary>
    public void WokeDuringCountdown() => _atScreen = null;

    /// <summary>The PC was switched on, woke up, or the agent started: start again from nothing.</summary>
    public void NewSession()
    {
        _warned.Clear();
        _pending = null;
        _holdUntil = DateTimeOffset.MinValue;
        _retryAfter = DateTimeOffset.MinValue;
        _warnedThisSession = false;
        _blockSent = false;
        _failStreak = 0;
        _atScreen = null;
        _boxUntil = DateTimeOffset.MinValue;
        _owedSince = null;
        Attempts = 0;
    }

    /// <param name="now">The trusted time.</param>
    /// <param name="verdict">Whether the PC may be on now.</param>
    /// <param name="settings">The plan's settings.</param>
    /// <param name="clock">Shows an instant as the family's clocks do, such as "21:00".</param>
    public void Step(DateTimeOffset now, Verdict verdict, EnforcementSettings settings, Func<DateTimeOffset, string> clock)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(clock);
        if (now < _retryAfter)
        {
            return;
        }

        _shownThisStep = false;
        WaitingForHub = false;
        _now = now;
        if (!settings.Enabled)
        {
            CallOff("enforcement is paused");
        }
        else if (verdict.Allowed)
        {
            Allowed(now, verdict.Deadline, settings, clock);
        }
        else
        {
            NotAllowed(now, verdict.Reason, settings);
        }

        NoticeWhoIsAtScreen(now, settings, clock);
    }

    private void Allowed(DateTimeOffset now, DateTimeOffset? deadline, EnforcementSettings settings, Func<DateTimeOffset, string> clock)
    {
        // The rules changed (extra time, unblocked, a new plan): call the old shutdown off. A countdown (no deadline of
        // its own) is always out of date once the PC is allowed, even when the new deadline is "none within a week".
        // The child is told when that gives them longer; a shorter time just gets its own warnings.
        var cancelled = false;
        if (_pending is { } p && (p.Deadline is null || p.Deadline != deadline))
        {
            CallOff(deadline is { } d ? $"now allowed until {clock(d)}" : "now allowed");
            cancelled = !p.Sent && p.Seen && (deadline is not { } later || later > p.At);
        }

        if (deadline is not { } end)
        {
            if (cancelled)
            {
                ShowCancelled("Shutdown cancelled. This PC can stay on.", CancelledNotice);
            }

            return; // no end within a week
        }

        var secondsLeft = (end - now).TotalSeconds;
        var thresholds = settings.Warnings.Where(w => w > 0).ToHashSet();
        var covered = thresholds.Where(w => secondsLeft / 60 <= w).ToHashSet();
        var sent = _warned.GetValueOrDefault(end) ?? [];
        if (covered.All(sent.Contains))
        {
            if (cancelled)
            {
                ShowCancelled($"Shutdown cancelled. This PC can stay on until {clock(end)}.", CancelledNotice);
            }

            return;
        }

        if (!_warned.TryGetValue(end, out var warned))
        {
            _warned[end] = warned = [];
        }

        warned.UnionWith(covered);
        _warnedThisSession = true;
        // Sent when the deadline comes (or later, if it was put back for someone who signed in at the last moment).
        var pending = _pending is { } same && same.Deadline == end ? same : new Pending(end, end, Reason.OutsideHours, Sent: false);

        // A first warning with under MinimumNotice left (the PC was in Modern Standby, where the agent only runs now
        // and then, or the end was set seconds away): put the shutdown back to give whoever is at the screen that long,
        // once, as on signing in. With nobody there, signing in later does it.
        var inTime = Minutes(secondsLeft);
        if (secondsLeft < MinimumNotice.TotalSeconds && !pending.PutBack && messenger.WhoIsAtScreen() is not null)
        {
            pending = pending with { At = now + MinimumNotice, PutBack = true };
            inTime = $"{(int)MinimumNotice.TotalSeconds} seconds";
            LogPutBack(logger, clock(pending.At));
        }

        _pending = pending;

        // The box closes when the next warning is due, or at the deadline, so old warnings don't pile up.
        var at = clock(pending.At);
        var next = thresholds.Where(w => w * 60 < secondsLeft).DefaultIfEmpty(0).Max();
        var until = pending.PutBack && pending.At > end ? pending.At - now : TimeSpan.FromSeconds(secondsLeft - (next * 60));
        MessageResult shown;
        if (cancelled)
        {
            // One box, not two: the warning for the new end is part of the news.
            shown = ShowCancelled($"Shutdown cancelled. This PC can now stay on until {at}, {Minutes(secondsLeft)} from now. Save your work before then.", until);
        }
        else
        {
            shown = Show($"This PC will shut down in {inTime} (at {at}). Save your work now.", until);
        }

        _pending = pending with { Seen = pending.Seen || shown == MessageResult.Shown };

        report("warning", $"{inTime} warning sent (shutdown at {at})");
    }

    private void NotAllowed(DateTimeOffset now, Reason reason, EnforcementSettings settings)
    {
        if (_pending is { } p && p.Reason == reason)
        {
            if (!p.Sent)
            {
                if (now >= p.At)
                {
                    Send(now, p); // the deadline or the countdown has been reached
                }

                return;
            }

            if (now < _holdUntil)
            {
                return; // Windows is shutting down
            }
        }

        var seconds = CountdownDue(reason) ? Math.Max(0, settings.GraceSeconds) : 0;
        var why = Why(reason);
        var pending = new Pending(null, now.AddSeconds(seconds), reason, Sent: false);
        if (seconds == 0 && !Send(now, pending))
        {
            return; // retried; only a shutdown that was really sent counts
        }

        Attempts++;
        _blockSent |= reason == Reason.Blocked;
        var shown = Show(seconds > 0 ? $"{why} Shutting down in {seconds} seconds. Save your work." : $"{why} Shutting down now.",
            TimeSpan.FromSeconds(seconds > 0 ? seconds : 30));
        if (seconds > 0)
        {
            _pending = pending with { Seen = shown == MessageResult.Shown };
        }

        var when = seconds > 0 ? $"in {seconds}s" : "immediately";
        var extra = Attempts > 1 ? $" (attempt {Attempts})" : "";
        report("shutdown_sent", $"Shutdown sent {when}, {Label(reason)}{extra}");
    }

    /// <summary>Sends the shutdown, with no delay. Returns whether it was sent; a failure is retried.</summary>
    private bool Send(DateTimeOffset now, Pending pending)
    {
        if (power.Shutdown($"PC Monitor: {Label(pending.Reason)}.") is { } failed)
        {
            Failed(now, $"Shutdown command failed, retrying: {failed}");
            return false;
        }

        _pending = pending with { Sent = true };
        _holdUntil = now + RetryAfterShutdown;
        _failStreak = 0;
        LogSent(logger, Label(pending.Reason));
        return true;
    }

    /// <summary>
    /// Someone who signs in or unlocks while a shutdown is still to come (a countdown, or a deadline they were warned of)
    /// gets the box again with the time left, as they can't have seen it: it was shown to nobody, or to a locked screen.
    /// </summary>
    private void NoticeWhoIsAtScreen(DateTimeOffset now, EnforcementSettings settings, Func<DateTimeOffset, string> clock)
    {
        var person = messenger.WhoIsAtScreen();
        if (person is not null && person != _atScreen)
        {
            _owedSince ??= now;
        }

        _atScreen = person;
        if (person is null || _shownThisStep || _pending is not { Sent: false } p)
        {
            _owedSince = null; // gone again, just shown the latest, or nothing to come
            return;
        }

        if (_owedSince is not { } since)
        {
            return;
        }

        // Too little time left: the shutdown is put back to give them MinimumNotice, once per countdown. It is claimed on
        // arrival, so it can't come while their box waits for the hub, and only that arrival gets the wait added on:
        // locking and unlocking can't stretch it.
        if (since == now && !p.PutBack && p.At - now < MinimumNotice)
        {
            _pending = p = p with { At = now + MinimumNotice, PutBack = true, GraceFrom = since };
            LogPutBack(logger, clock(p.At));
        }

        // The box waits (up to ArrivalWait) for the hub's answer, so it isn't out of date: the saved plan may say blocked
        // when the hub already says unblocked. Not when the hub is known to be offline.
        if (CanAskHub && HubAnsweredAt < since - FreshEnough && now - since < ArrivalWait)
        {
            WaitingForHub = true;
            return;
        }

        _owedSince = null;
        if (p.At - now < MinimumNotice && (!p.PutBack || p.GraceFrom == since))
        {
            _pending = p = p with { At = now + MinimumNotice, PutBack = true, GraceFrom = since };
            LogPutBack(logger, clock(p.At));
        }

        var left = (p.At - now).TotalSeconds;

        if (left < 1)
        {
            return; // it is sent this pass or the next
        }

        if (p.Deadline is null)
        {
            var shown = Show($"{Why(p.Reason)} Shutting down in {(int)Math.Ceiling(left)} seconds. Save your work.", TimeSpan.FromSeconds(left));
            _pending = p with { Seen = p.Seen || shown == MessageResult.Shown };
            return;
        }

        // As a warning: the box closes when the next warning is due, or at the deadline.
        var next = settings.Warnings.Where(w => w > 0 && w * 60 < left).DefaultIfEmpty(0).Max();
        var inTime = left < 90 ? $"{(int)Math.Ceiling(left)} seconds" : Minutes(left);
        var warned = Show($"This PC will shut down in {inTime} (at {clock(p.At)}). Save your work now.", TimeSpan.FromSeconds(left - (next * 60)));
        _pending = p with { Seen = p.Seen || warned == MessageResult.Shown };
    }

    private static string Why(Reason reason) => reason switch
    {
        Reason.Blocked => "This PC is blocked right now.",
        Reason.ClockWrong => "This PC's clock looks wrong, so PC Monitor can't tell the time until the PC reaches the hub.",
        _ => "It's outside the allowed hours.",
    };

    private static string Label(Reason reason) => reason switch
    {
        Reason.Blocked => "blocked",
        Reason.ClockWrong => "the PC's clock looked wrong",
        _ => "outside allowed hours",
    };

    /// <summary>Should the next shutdown give the usual countdown rather than happen at once?</summary>
    private bool CountdownDue(Reason reason) =>
        reason == Reason.Blocked ? !_blockSent : Attempts == 0 && !_warnedThisSession;

    /// <summary>
    /// Calls off the shutdown the agent meant to send (nothing is scheduled in Windows). Once one has been sent, Windows
    /// is already shutting down and it is too late; the record is dropped all the same.
    /// </summary>
    private void CallOff(string why)
    {
        if (_pending is not { } p)
        {
            return;
        }

        // A countdown called off before it ended never reached Windows, so it doesn't count: the next Block (or
        // switch-on outside the hours) gets its countdown too, not a shutdown at once. The hub counts it because its
        // countdown is a Windows shutdown timer.
        if (p is { Deadline: null, Sent: false })
        {
            Attempts = Math.Max(0, Attempts - 1);
            _blockSent &= p.Reason != Reason.Blocked;
        }

        _pending = null;
        _holdUntil = DateTimeOffset.MinValue;
        _failStreak = 0;
        LogCancelled(logger, why);
    }

    /// <summary>Only the first failure in a row, and every tenth after, is reported, as the hub does.</summary>
    private void Failed(DateTimeOffset now, string message)
    {
        _failStreak++;
        _retryAfter = now + RetryAfterFailure;
        LogFailed(logger, message);
        if (_failStreak == 1 || _failStreak % 10 == 0)
        {
            report("shutdown_failed", _failStreak > 1 ? $"{message} (failed {_failStreak} times in a row)" : message);
        }
    }

    /// <summary>Goes on top of the old box, so it stays up at least as long as that one can.</summary>
    private MessageResult ShowCancelled(string text, TimeSpan timeout)
    {
        var oldBox = _boxUntil - _now;
        return Show(text, oldBox > timeout ? oldBox : timeout);
    }

    private MessageResult Show(string text, TimeSpan timeout)
    {
        timeout = timeout < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : timeout;
        var result = messenger.Show(text, timeout);
        _shownThisStep = true;
        _boxUntil = _now + timeout;
        LogShown(logger, text, result);
        return result;
    }

    /// <summary>"5 minutes", rounded as the hub rounds (Python's round, to even), never under 1.</summary>
    public static string Minutes(double seconds)
    {
        var m = Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.ToEven));
        return m == 1 ? "1 minute" : $"{m} minutes";
    }

    /// <summary>
    /// A shutdown the agent means to send at <paramref name="At"/>: for a deadline it warned of, or (no deadline) at the
    /// end of a countdown. <paramref name="Sent"/> once it really was. <paramref name="PutBack"/> once it was put back
    /// for someone who signed in at the last moment (<paramref name="GraceFrom"/>: when they arrived).
    /// <paramref name="Seen"/> once its box was shown to someone: only then is a cancelled shutdown news, and only a
    /// countdown someone saw holds back a wake.
    /// </summary>
    private sealed record Pending(
        DateTimeOffset? Deadline, DateTimeOffset At, Reason Reason, bool Sent, bool PutBack = false, bool Seen = false, DateTimeOffset? GraceFrom = null);

    [LoggerMessage(41, LogLevel.Information, "Cancelled the pending shutdown: {Why}")]
    private static partial void LogCancelled(ILogger logger, string why);

    [LoggerMessage(54, LogLevel.Information, "Too little time left to save work: put the shutdown back to {At}")]
    private static partial void LogPutBack(ILogger logger, string at);

    [LoggerMessage(52, LogLevel.Information, "Shutdown sent: {Label}")]
    private static partial void LogSent(ILogger logger, string label);

    [LoggerMessage(42, LogLevel.Warning, "{Message}")]
    private static partial void LogFailed(ILogger logger, string message);

    [LoggerMessage(43, LogLevel.Information, "Message on the screen ({Result}): {Text}")]
    private static partial void LogShown(ILogger logger, string text, MessageResult result);
}
