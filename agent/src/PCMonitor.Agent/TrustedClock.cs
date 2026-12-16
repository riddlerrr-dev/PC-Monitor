using System.Globalization;

namespace PCMonitor.Agent;

/// <summary>
/// The PC's clock for <see cref="TimeProvider.GetUtcNow"/>, and for timestamps a counter that setting the clock
/// doesn't change: <c>GetTickCount64</c>, the milliseconds since Windows started, which Microsoft documents as
/// counting through sleep and hibernation. A full shutdown or restart starts it again from zero, so it is also the
/// PC's uptime.
/// </summary>
internal sealed class AgentTime : TimeProvider
{
    public override long TimestampFrequency => 1000;

    public override long GetTimestamp() => Environment.TickCount64;
}

/// <summary>A <c>clock_wrong</c> event to report, worded for parents: it never blames the child.</summary>
internal sealed record ClockReport(string Message);

/// <summary>
/// The time the agent trusts (docs/decisions/0004-agent-enforcement.md). The PC's clock is never trusted on its own: a
/// standard user can't change it, but an administrator, the BIOS or a flat clock battery can. The trusted time is the
/// hub's <c>hub_time</c> from the last check-in, moved on by a counter the clock setting doesn't change, so changing
/// the clock (either way) while the PC is on changes nothing.
/// <list type="bullet">
/// <item>At start-up and resume, without the hub: if the PC's clock is more than <see cref="SetBackSlack"/> earlier
/// than the saved (or counted-on) trusted time, the clock was set back or the clock battery is flat. The PC then
/// counts as not allowed until it reaches the hub. Otherwise the later of the two is used.</item>
/// <item>At each check-in, <c>hub_time</c> resets it, so a flat battery doesn't lock the child out for good.</item>
/// <item>The PC's clock being more than <see cref="WrongAfter"/> off from the trusted time is reported once, until it
/// is right again.</item>
/// </list>
/// Known limit: the BIOS clock set forward while the PC is off (or in Fast Startup's hibernation) and started offline
/// can't be told apart from time passing, until the PC reaches the hub.
/// </summary>
internal sealed class TrustedClock(TimeProvider time)
{
    public static readonly TimeSpan SetBackSlack = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan WrongAfter = TimeSpan.FromMinutes(5);

    private DateTimeOffset _anchor;
    private long _anchorTicks;
    private bool _wrongReported;

    /// <summary>The PC's clock was found set back, and the hub hasn't been reached since.</summary>
    public bool SetBack { get; private set; }

    public DateTimeOffset Now => _anchor + time.GetElapsedTime(_anchorTicks);

    /// <summary>At service start, from what was saved (null the first time).</summary>
    public ClockReport? Start(TimeState? saved)
    {
        if (saved is null || !PlanCheck.TryUtc(saved.Trusted, out var trusted))
        {
            Anchor(time.GetUtcNow());
            return null;
        }

        SetBack = saved.SetBack;
        return Compare(trusted, "the last time PC Monitor saved the time");
    }

    /// <summary>After sleep or Fast Startup: the counter has carried on, but the clock may have been changed meanwhile.</summary>
    public ClockReport? Resume() => Compare(Now, "the time PC Monitor counted while it was asleep");

    private ClockReport? Compare(DateTimeOffset trusted, string what)
    {
        var pc = time.GetUtcNow();
        if (pc < trusted - SetBackSlack)
        {
            Anchor(trusted);
            var newly = !SetBack;
            SetBack = true;
            _wrongReported = true; // reported here, so not again for the same difference
            return newly
                ? new ClockReport($"PC clock was {Describe(trusted - pc)} behind {what} (set back, or the clock battery may be flat). The PC counts as outside allowed hours until it reaches the hub")
                : null;
        }

        Anchor(pc > trusted ? pc : trusted);
        return null;
    }

    /// <summary>The hub was reached: its time is the trusted time from now on.</summary>
    public ClockReport? FromHub(DateTimeOffset hubTime)
    {
        Anchor(hubTime);
        SetBack = false;
        var off = time.GetUtcNow() - hubTime;
        if (off.Duration() <= WrongAfter)
        {
            _wrongReported = false;
            return null;
        }

        if (_wrongReported)
        {
            return null;
        }

        _wrongReported = true;
        return new ClockReport(
            $"PC clock was {Describe(off.Duration())} {(off < TimeSpan.Zero ? "behind" : "ahead of")} the hub's (set back, or the clock battery may be flat). PC Monitor uses the hub's time");
    }

    /// <summary>While running: notices the PC's clock being changed, which doesn't change the trusted time.</summary>
    public ClockReport? Watch()
    {
        var off = time.GetUtcNow() - Now;
        if (off.Duration() <= WrongAfter)
        {
            _wrongReported = false;
            return null;
        }

        if (_wrongReported)
        {
            return null;
        }

        _wrongReported = true;
        return new ClockReport(
            $"PC clock was changed while the PC was on: it is now {Describe(off.Duration())} {(off < TimeSpan.Zero ? "behind" : "ahead of")} PC Monitor's time, which it keeps using");
    }

    public TimeState Save(TimeState? previous) => new()
    {
        Trusted = Iso(Now),
        SetBack = SetBack,
        ZoneName = previous?.ZoneName,
        ZoneOffsetMinutes = previous?.ZoneOffsetMinutes,
    };

    private void Anchor(DateTimeOffset trusted)
    {
        _anchor = trusted;
        _anchorTicks = time.GetTimestamp();
    }

    public static string Iso(DateTimeOffset t) =>
        t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>"3 hours", "12 minutes", "2 days": rounded, in plain words.</summary>
    public static string Describe(TimeSpan span)
    {
        var minutes = (int)Math.Round(span.TotalMinutes);
        if (minutes < 120)
        {
            return Plural(Math.Max(1, minutes), "minute");
        }

        var hours = (int)Math.Round(span.TotalHours);
        return hours < 48 ? Plural(hours, "hour") : Plural((int)Math.Round(span.TotalDays), "day");
    }

    private static string Plural(int n, string unit) => n == 1 ? $"1 {unit}" : $"{n} {unit}s";
}
