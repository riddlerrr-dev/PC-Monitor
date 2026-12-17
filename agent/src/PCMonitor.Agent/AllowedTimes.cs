using System.Globalization;

namespace PCMonitor.Agent;

/// <summary>Why the PC is or isn't allowed on.</summary>
internal enum Reason
{
    Allowed,
    Blocked,
    OutsideHours,

    /// <summary>The PC's clock was set back, so the time isn't known until the hub is reached.</summary>
    ClockWrong,
}

/// <summary>
/// Whether the PC may be on at an instant. <paramref name="Deadline"/> is the end of the allowed time, or null when
/// not allowed or when it is more than <see cref="AllowedTimes.Far"/> away (no warnings are due).
/// </summary>
internal sealed record Verdict(bool Allowed, Reason Reason, DateTimeOffset? Deadline);

/// <summary>The time zone the backup is read in: the hub's zone, or a fixed offset when Windows can't find it.</summary>
internal sealed class BackupZone
{
    private readonly TimeZoneInfo? _zone;
    private readonly TimeSpan _fixed;

    private BackupZone(TimeZoneInfo? zone, TimeSpan fixedOffset, string name)
    {
        _zone = zone;
        _fixed = fixedOffset;
        Name = name;
    }

    public string Name { get; }

    /// <summary>Windows couldn't find the zone, so a fixed offset is used.</summary>
    public bool IsFixed => _zone is null;

    /// <summary>The hub's IANA zone, if Windows can find it (it converts the name with ICU).</summary>
    public static BackupZone? Find(string name) =>
        TimeZoneInfo.TryFindSystemTimeZoneById(name, out var zone) ? new BackupZone(zone, TimeSpan.Zero, name) : null;

    public static BackupZone Fixed(string name, TimeSpan offset) => new(null, offset, name);

    public TimeSpan OffsetAt(DateTimeOffset instant) => _zone?.GetUtcOffset(instant) ?? _fixed;

    public DateTime LocalAt(DateTimeOffset instant) => (instant.UtcDateTime + OffsetAt(instant)).ToUnspecified();

    /// <summary>
    /// A local time as an instant, as Python's <c>datetime(..., tzinfo=ZoneInfo(...))</c> reads it (fold=0), so the
    /// backup matches <c>policy.py</c> exactly: a time in the repeated hour when the clocks go back is its first
    /// occurrence (the earlier instant), and a time in the skipped hour when they go forward uses the offset from
    /// before the change.
    /// </summary>
    public DateTimeOffset ToInstant(DateTime local)
    {
        if (_zone is null)
        {
            return new DateTimeOffset(local.ToUnspecified(), _fixed);
        }

        local = local.ToUnspecified();
        TimeSpan offset;
        if (_zone.IsAmbiguousTime(local))
        {
            offset = _zone.GetAmbiguousTimeOffsets(local).Max();
        }
        else if (_zone.IsInvalidTime(local))
        {
            // A few hours earlier is before the change (clock changes are months apart), so has the offset before it.
            offset = _zone.GetUtcOffset(local.AddHours(-6));
        }
        else
        {
            offset = _zone.GetUtcOffset(local);
        }

        return new DateTimeOffset(local, offset);
    }
}

/// <summary>
/// Which times are allowed, from a plan (docs/decisions/0004-agent-enforcement.md, "Which allowed times apply").
/// <list type="bullet">
/// <item>Until the plan's horizon: its windows, exactly as sent. Block and extra time are already in them.</item>
/// <item>After the horizon: the weekly backup repeated, in the hub's time zone (never the PC's, which a standard user
/// can change), with holiday mode until its end date. A dated Block ends on its date; an open-ended one lasts until the
/// hub is reached again. Never "always allowed" or "always blocked".</item>
/// <item>A window that ends at the horizon joins the backup's time that carries on from it, so the horizon itself is
/// never a deadline unless the backup says so; likewise windows that run past midnight.</item>
/// </list>
/// The backup follows <c>policy.py</c> rule for rule, checked by the cases generated from it
/// (fixtures/policy-cases.json).
/// </summary>
internal sealed class AllowedTimes
{
    /// <summary>A deadline further away than this isn't given, as no warning can be due.</summary>
    public static readonly TimeSpan Far = TimeSpan.FromDays(7);

    private readonly List<(DateTimeOffset Start, DateTimeOffset End)> _windows = [];
    private readonly DateTimeOffset _horizon;
    private readonly PlanBackup _backup;
    private readonly bool _blockActive;
    private readonly DateTimeOffset? _blockUntil;
    private readonly DateOnly? _holidayUntil;

    /// <param name="plan">A plan that has passed <see cref="PlanCheck"/>.</param>
    /// <param name="zone">The zone the backup is read in.</param>
    public AllowedTimes(Plan plan, BackupZone zone)
    {
        ArgumentNullException.ThrowIfNull(plan);
        Zone = zone;
        foreach (var w in plan.Windows)
        {
            _windows.Add((Utc(w.Start), Utc(w.End)));
        }

        _horizon = Utc(plan.Horizon);
        _backup = plan.Backup;
        _blockActive = plan.Backup.Block.Active;
        _blockUntil = plan.Backup.Block.Until is { } until ? Utc(until) : null;
        _holidayUntil = plan.Backup.Holiday.Until is { } date
            ? DateOnly.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null;
    }

    public BackupZone Zone { get; }

    public DateTimeOffset Horizon => _horizon;

    /// <summary>"21:00": a time as the family's clocks show it, in the hub's zone.</summary>
    public string Clock(DateTimeOffset instant) => Zone.LocalAt(instant).ToString("HH:mm", CultureInfo.InvariantCulture);

    public Verdict At(DateTimeOffset now)
    {
        foreach (var (start, end) in Intervals(now))
        {
            if (start <= now && now < end)
            {
                return new Verdict(true, Reason.Allowed, end - now > Far ? null : end);
            }
        }

        return new Verdict(false, Blocked(now) ? Reason.Blocked : Reason.OutsideHours, null);
    }

    private bool Blocked(DateTimeOffset now) => _blockActive && (_blockUntil is not { } until || now < until);

    /// <summary>The plan's windows, then the backup's from the horizon on, merged where they touch or overlap.</summary>
    private List<(DateTimeOffset Start, DateTimeOffset End)> Intervals(DateTimeOffset now)
    {
        var raw = new List<(DateTimeOffset Start, DateTimeOffset End)>(_windows);
        var from = now > _horizon ? now : _horizon;
        if (from - now <= Far + TimeSpan.FromDays(1))
        {
            raw.AddRange(Backup(from));
        }

        raw.Sort((a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<(DateTimeOffset Start, DateTimeOffset End)>();
        foreach (var (start, end) in raw)
        {
            if (merged.Count > 0 && start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = (last.Start, end > last.End ? end : last.End);
            }
            else
            {
                merged.Add((start, end));
            }
        }

        return merged;
    }

    /// <summary>
    /// The backup's allowed times from a couple of days before <paramref name="from"/> to well past a week after it,
    /// never before the horizon (the plan's windows cover that).
    /// </summary>
    private IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> Backup(DateTimeOffset from)
    {
        if (_blockActive && _blockUntil is null)
        {
            yield break; // an open-ended Block: nothing until the hub is reached again
        }

        var first = DateOnly.FromDateTime(Zone.LocalAt(from)).AddDays(-2);
        for (var day = 0; day <= 11; day++)
        {
            var date = first.AddDays(day);
            if (DayInterval(date) is not var (start, end))
            {
                continue;
            }

            if (start < _horizon)
            {
                start = _horizon;
            }

            if (_blockActive && _blockUntil is { } until && start < until)
            {
                start = until;
            }

            if (start < end)
            {
                yield return (start, end);
            }
        }
    }

    /// <summary>One day's allowed time, as <c>policy.day_interval</c> works it out.</summary>
    private (DateTimeOffset Start, DateTimeOffset End)? DayInterval(DateOnly date)
    {
        var holiday = _backup.Holiday;
        PlanRule rule = holiday.Enabled && (_holidayUntil is not { } until || date <= until)
            ? new PlanRule { Mode = holiday.Mode, Start = holiday.Start, End = holiday.End }
            : _backup.Schedule[PlanCheck.Days[((int)date.DayOfWeek + 6) % 7]];
        if (rule.Mode == "none")
        {
            return null;
        }

        var (start, end) = rule.Mode == "all" ? (TimeOnly.MinValue, TimeOnly.MinValue) : (Hm(rule.Start), Hm(rule.End));
        // As policy.py: an end at or before the start (by the clock on the wall) runs past midnight; "all" is the
        // whole day, midnight to midnight.
        var endDate = end <= start ? date.AddDays(1) : date;
        return (Zone.ToInstant(date.ToDateTime(start)), Zone.ToInstant(endDate.ToDateTime(end)));
    }

    private static TimeOnly Hm(string text) => TimeOnly.ParseExact(text, "HH:mm", CultureInfo.InvariantCulture);

    private static DateTimeOffset Utc(string text) =>
        PlanCheck.TryUtc(text, out var value) ? value : throw new FormatException("The plan wasn't checked");
}

internal static class DateTimeExtensions
{
    public static DateTime ToUnspecified(this DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
}
