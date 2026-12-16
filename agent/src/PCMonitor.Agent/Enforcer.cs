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
/// <item>Warnings at the minutes in <c>warnings</c> before the end of the allowed time, each once per deadline. The
/// first schedules Windows' shutdown for the deadline.</item>
/// <item>If the deadline moves (extra time, unblocked, a new plan), that shutdown is cancelled and warnings start again
/// for the new deadline.</item>
/// <item>Switched on or resumed outside the allowed time: a <c>grace_seconds</c> countdown, then shutdown.</item>
/// <item>Windows' pending shutdown isn't relied on, as a standard user may cancel it (<c>shutdown /a</c>): if the PC
/// is still on <see cref="RetryAfterShutdown"/> after it should have shut down, it is shut down again at once, and
/// attempts are counted.</item>
/// <item>Failures are retried every <see cref="RetryAfterFailure"/> and reported on the first and every tenth.</item>
/// </list>
/// It applies to the whole PC, whoever is signed in.
/// </summary>
internal sealed partial class Enforcer(IPower power, IMessenger messenger, ReportEvent report, ILogger logger)
{
    /// <summary>
    /// How long Windows is given to shut down before the agent tries again. The hub waits 45 or 90 seconds because it
    /// works over SSH; the agent is on the PC.
    /// </summary>
    public static readonly TimeSpan RetryAfterShutdown = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromSeconds(10);

    /// <summary>A message the hub sent closes itself after this long.</summary>
    public static readonly TimeSpan MessageTimeout = TimeSpan.FromMinutes(30);

    private readonly Dictionary<DateTimeOffset, HashSet<int>> _warned = [];
    private Pending? _pending;
    private DateTimeOffset _holdUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _retryAfter = DateTimeOffset.MinValue;
    private bool _warnedThisSession;
    private bool _blockSent;
    private int _failStreak;

    /// <summary>Shutdowns sent since the PC was switched on.</summary>
    public int Attempts { get; private set; }

    /// <summary>Whether a shutdown the agent asked for is pending.</summary>
    public bool ShutdownPending => _pending is not null;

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

        if (!settings.Enabled)
        {
            CancelPending(now, "enforcement is paused");
        }
        else if (verdict.Allowed)
        {
            Allowed(now, verdict.Deadline, settings, clock);
        }
        else
        {
            NotAllowed(now, verdict.Reason, settings);
        }
    }

    private void Allowed(DateTimeOffset now, DateTimeOffset? deadline, EnforcementSettings settings, Func<DateTimeOffset, string> clock)
    {
        // The rules changed (extra time, unblocked, a new plan): cancel the old shutdown first. A countdown (no deadline
        // of its own) is always out of date once the PC is allowed, even when the new deadline is "none within a week".
        if (_pending is { } p && (p.Deadline is null || p.Deadline != deadline)
            && !CancelPending(now, deadline is { } d ? $"now allowed until {clock(d)}" : "now allowed"))
        {
            return;
        }

        if (deadline is not { } end)
        {
            return; // no end within a week
        }

        var secondsLeft = (end - now).TotalSeconds;
        var thresholds = settings.Warnings.Where(w => w > 0).ToHashSet();
        var covered = thresholds.Where(w => secondsLeft / 60 <= w).ToHashSet();
        var sent = _warned.GetValueOrDefault(end) ?? [];
        if (covered.All(sent.Contains))
        {
            return;
        }

        var at = clock(end);
        if (power.Shutdown((int)secondsLeft, $"PC Monitor: the allowed time ends at {at}.") is { } failed)
        {
            Failed(now, $"Couldn't send warning, will retry: {failed}");
            return;
        }

        // Marked sent only once the shutdown really is scheduled; after a failure the next try sends it.
        if (!_warned.TryGetValue(end, out var warned))
        {
            _warned[end] = warned = [];
        }

        warned.UnionWith(covered);
        _warnedThisSession = true;
        _pending = new Pending(end, end, Reason.OutsideHours);
        _holdUntil = end + RetryAfterShutdown;
        _failStreak = 0;

        // The box closes when the next warning is due, or at the deadline, so old warnings don't pile up.
        var next = thresholds.Where(w => w * 60 < secondsLeft).DefaultIfEmpty(0).Max();
        Show($"This PC will shut down in {Minutes(secondsLeft)} (at {at}). Save your work now.", TimeSpan.FromSeconds(secondsLeft - (next * 60)));
        report("warning", $"{Minutes(secondsLeft)} warning sent (shutdown at {at})");
    }

    private void NotAllowed(DateTimeOffset now, Reason reason, EnforcementSettings settings)
    {
        var seconds = CountdownDue(reason) ? Math.Max(0, settings.GraceSeconds) : 0;
        if (ShouldWait(reason, now))
        {
            return;
        }

        var why = reason switch
        {
            Reason.Blocked => "This PC is blocked right now.",
            Reason.ClockWrong => "This PC's clock looks wrong, so PC Monitor can't tell the time until the PC reaches the hub.",
            _ => "It's outside the allowed hours.",
        };
        var label = reason switch
        {
            Reason.Blocked => "blocked",
            Reason.ClockWrong => "the PC's clock looked wrong",
            _ => "outside allowed hours",
        };
        if (power.Shutdown(seconds, $"PC Monitor: {label}.") is { } failed)
        {
            Failed(now, $"Shutdown command failed, retrying: {failed}");
            return;
        }

        // Only a shutdown that was really sent counts. After a failure the next try sends it.
        _pending = new Pending(null, now.AddSeconds(seconds), reason);
        _holdUntil = now.AddSeconds(seconds) + RetryAfterShutdown;
        Attempts++;
        _blockSent |= reason == Reason.Blocked;
        _failStreak = 0;

        Show(seconds > 0 ? $"{why} Shutting down in {seconds} seconds. Save your work." : $"{why} Shutting down now.",
            TimeSpan.FromSeconds(Math.Max(seconds, 30)));
        var when = seconds > 0 ? $"in {seconds}s" : "immediately";
        var extra = Attempts > 1 ? $" (attempt {Attempts})" : "";
        report("shutdown_sent", $"Shutdown sent {when}, {label}{extra}");
    }

    /// <summary>Should the next shutdown give the usual countdown rather than happen at once?</summary>
    private bool CountdownDue(Reason reason) =>
        reason == Reason.Blocked ? !_blockSent : Attempts == 0 && !_warnedThisSession;

    /// <summary>Is a shutdown for this same reason already on its way? Then leave it alone until its time is up.</summary>
    private bool ShouldWait(Reason reason, DateTimeOffset now) =>
        now < _holdUntil && (_pending is null || _pending.Reason == reason);

    /// <summary>Cancels the shutdown the agent scheduled. Returns true once nothing is pending.</summary>
    private bool CancelPending(DateTimeOffset now, string why)
    {
        if (_pending is null)
        {
            return true;
        }

        if (power.Cancel() is { } failed)
        {
            Failed(now, $"Couldn't cancel the pending shutdown, will keep trying: {failed}");
            return false;
        }

        _pending = null;
        _holdUntil = DateTimeOffset.MinValue;
        _failStreak = 0;
        LogCancelled(logger, why);
        return true;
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

    private void Show(string text, TimeSpan timeout)
    {
        var result = messenger.Show(text, timeout < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : timeout);
        LogShown(logger, text, result);
    }

    /// <summary>"5 minutes", rounded as the hub rounds (Python's round, to even), never under 1.</summary>
    public static string Minutes(double seconds)
    {
        var m = Math.Max(1, (int)Math.Round(seconds / 60, MidpointRounding.ToEven));
        return m == 1 ? "1 minute" : $"{m} minutes";
    }

    /// <summary>A shutdown the agent scheduled: for a deadline (after warnings), or for not being allowed (null).</summary>
    private sealed record Pending(DateTimeOffset? Deadline, DateTimeOffset At, Reason Reason);

    [LoggerMessage(41, LogLevel.Information, "Cancelled the pending shutdown: {Why}")]
    private static partial void LogCancelled(ILogger logger, string why);

    [LoggerMessage(42, LogLevel.Warning, "{Message}")]
    private static partial void LogFailed(ILogger logger, string message);

    [LoggerMessage(43, LogLevel.Information, "Message on the screen ({Result}): {Text}")]
    private static partial void LogShown(ILogger logger, string text, MessageResult result);
}
