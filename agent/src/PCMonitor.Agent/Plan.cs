using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCMonitor.Agent;

/// <summary>
/// The plan the hub sends at each check-in (docs/decisions/0002-agent-api.md, "The plan"). Unknown fields are ignored,
/// so a newer hub can add fields. Times stay as the strings received; <see cref="PlanCheck"/> checks them.
/// </summary>
internal sealed record Plan
{
    public required string HubTime { get; init; }
    public required string Horizon { get; init; }
    public required IReadOnlyList<PlanWindow> Windows { get; init; }
    public required IReadOnlyList<int> Warnings { get; init; }
    public required int GraceSeconds { get; init; }
    public required bool EnforcementEnabled { get; init; }
    public required PlanBackup Backup { get; init; }
    public required IReadOnlyList<PlanCommand> Commands { get; init; }
}

internal sealed record PlanWindow
{
    public required string Start { get; init; }
    public required string End { get; init; }
}

internal sealed record PlanBackup
{
    public required string TimeZone { get; init; }
    public required IReadOnlyDictionary<string, PlanRule> Schedule { get; init; }
    public required PlanHoliday Holiday { get; init; }
    public required PlanBlock Block { get; init; }
}

internal sealed record PlanRule
{
    public required string Mode { get; init; }
    public required string Start { get; init; }
    public required string End { get; init; }
}

internal sealed record PlanHoliday
{
    public required bool Enabled { get; init; }
    public required string Mode { get; init; }
    public required string Start { get; init; }
    public required string End { get; init; }

    /// <summary>A local date (inclusive), or null for no end date.</summary>
    public required string? Until { get; init; }
}

internal sealed record PlanBlock
{
    public required bool Active { get; init; }

    /// <summary>A UTC time, or null for "until unblocked".</summary>
    public required string? Until { get; init; }
}

/// <summary>A command for the PC: only <c>message</c> so far, shown once and acknowledged (#17).</summary>
internal sealed record PlanCommand
{
    public required long Id { get; init; }
    public required string Type { get; init; }
    public string? Text { get; init; }
    public required string ExpiresAt { get; init; }
}

/// <summary>The result of <see cref="PlanCheck.Validate"/>: the plan, or why it was refused.</summary>
internal sealed record PlanCheckResult(Plan? Plan, string? Problem)
{
    public bool Ok => Plan is not null;
}

/// <summary>
/// Checks a plan before it is saved, so a broken or hostile reply never replaces a good saved plan. The horizon is
/// compared with the hub's own time in the plan, not the PC's clock: a PC with a wrong clock must still save plans
/// (#17 checks the clock).
/// </summary>
internal static partial class PlanCheck
{
    public static readonly string[] Days = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"];

    public static PlanCheckResult Validate(ReadOnlySpan<byte> json)
    {
        Plan? plan;
        try
        {
            plan = JsonSerializer.Deserialize(json, AgentJson.Default.Plan);
        }
        catch (JsonException e)
        {
            // Only the path, never the reply itself.
            return Bad(e.Path is { Length: > 1 } path
                ? $"it isn't valid JSON, or a field is missing or has the wrong type (at {path})"
                : "it isn't valid JSON, or a field is missing or has the wrong type");
        }

        return plan is null ? Bad("it is empty") : Validate(plan);
    }

    private static PlanCheckResult Validate(Plan plan)
    {
        if (!TryUtc(plan.HubTime, out var hubTime))
        {
            return Bad("hub_time isn't a UTC time");
        }

        if (!TryUtc(plan.Horizon, out var horizon))
        {
            return Bad("horizon isn't a UTC time");
        }

        if (horizon <= hubTime)
        {
            return Bad("the horizon isn't after the hub's time");
        }

        DateTimeOffset previousEnd = DateTimeOffset.MinValue;
        for (var i = 0; i < plan.Windows.Count; i++)
        {
            var w = plan.Windows[i];
            if (!TryUtc(w.Start, out var start) || !TryUtc(w.End, out var end))
            {
                return Bad($"window {i + 1} has a time that isn't UTC");
            }

            if (start >= end)
            {
                return Bad($"window {i + 1} doesn't end after it starts");
            }

            if (start < previousEnd)
            {
                return Bad($"window {i + 1} is out of order or overlaps the one before");
            }

            if (end > horizon)
            {
                return Bad($"window {i + 1} ends after the horizon");
            }

            previousEnd = end;
        }

        if (plan.Warnings.Any(m => m < 0) || plan.GraceSeconds < 0)
        {
            return Bad("a warning or the countdown is negative");
        }

        var backup = plan.Backup;
        // The name only: whether Windows can find the zone isn't checked here. The windows are in UTC and the zone is
        // only for the backup, so a plan is never refused for it (#17); AllowedTimes falls back to a fixed offset.
        if (backup.TimeZone.Length > 64 || !ZonePattern().IsMatch(backup.TimeZone))
        {
            return Bad("the backup's time zone isn't a time zone name");
        }

        if (Days.Any(d => !backup.Schedule.ContainsKey(d)))
        {
            return Bad("the backup schedule doesn't have all seven days");
        }

        foreach (var day in Days)
        {
            if (RuleProblem(backup.Schedule[day]) is { } problem)
            {
                return Bad($"the backup's rule for {day} {problem}");
            }
        }

        if (RuleProblem(new PlanRule { Mode = backup.Holiday.Mode, Start = backup.Holiday.Start, End = backup.Holiday.End }) is { } holidayProblem)
        {
            return Bad($"the backup's holiday rule {holidayProblem}");
        }

        if (backup.Holiday.Until is { } until && !DateOnly.TryParseExact(
                until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            return Bad("holiday.until isn't a date");
        }

        if (backup.Block.Until is { } blockUntil && !TryUtc(blockUntil, out _))
        {
            return Bad("block.until isn't a UTC time");
        }

        foreach (var c in plan.Commands)
        {
            if (c.Id <= 0 || string.IsNullOrEmpty(c.Type) || !TryUtc(c.ExpiresAt, out _))
            {
                return Bad("a command has a bad id, type or expiry time");
            }
        }

        return new PlanCheckResult(plan, null);
    }

    /// <summary>What is wrong with a backup rule: a mode policy.py knows and two HH:MM times, or null if nothing.</summary>
    private static string? RuleProblem(PlanRule rule) =>
        rule.Mode is not ("window" or "all" or "none") ? "has an unknown mode"
        : !HmPattern().IsMatch(rule.Start) || !HmPattern().IsMatch(rule.End) ? "has a time that isn't HH:MM"
        : null;

    /// <summary>Parses an ISO 8601 time in UTC, written with <c>Z</c> as the hub does.</summary>
    public static bool TryUtc(string? text, out DateTimeOffset value)
    {
        value = default;
        return text is not null && UtcPattern().IsMatch(text) && DateTimeOffset.TryParse(
            text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out value);
    }

    private static PlanCheckResult Bad(string problem) => new(null, problem);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?Z\z")]
    private static partial Regex UtcPattern();

    [GeneratedRegex(@"^([01]\d|2[0-3]):[0-5]\d\z")]
    private static partial Regex HmPattern();

    // IANA names such as Europe/London, America/Argentina/Buenos_Aires, Etc/GMT+5 or UTC.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_+\-]*(/[A-Za-z0-9_+\-]+){0,2}\z")]
    private static partial Regex ZonePattern();
}

/// <summary>
/// What changed between two plans, for the log. A new plan comes at every check-in, but its <c>hub_time</c> and horizon
/// always move on, so those don't count, and nor do commands. Windows are compared only over the stretch both plans
/// cover (from the new hub time to the old horizon), as windows drop off the start and are added at the end every day.
/// </summary>
internal static class PlanChanges
{
    /// <summary>The parts that changed, in plain words, or null if nothing that matters did.</summary>
    public static string? Describe(Plan old, Plan plan)
    {
        ArgumentNullException.ThrowIfNull(old);
        ArgumentNullException.ThrowIfNull(plan);
        var parts = new List<string>();
        if (PlanCheck.TryUtc(plan.HubTime, out var from) && PlanCheck.TryUtc(old.Horizon, out var to)
            && !Clip(old.Windows, from, to).SequenceEqual(Clip(plan.Windows, from, to)))
        {
            parts.Add("the allowed times");
        }

        if (!old.Warnings.SequenceEqual(plan.Warnings))
        {
            parts.Add("the warnings");
        }

        if (old.GraceSeconds != plan.GraceSeconds)
        {
            parts.Add("the countdown");
        }

        if (old.EnforcementEnabled != plan.EnforcementEnabled)
        {
            parts.Add(plan.EnforcementEnabled ? "enforcement resumed" : "enforcement paused");
        }

        if (JsonSerializer.Serialize(old.Backup, AgentJson.Default.PlanBackup)
            != JsonSerializer.Serialize(plan.Backup, AgentJson.Default.PlanBackup))
        {
            parts.Add("the weekly backup");
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static IEnumerable<(DateTimeOffset, DateTimeOffset)> Clip(IEnumerable<PlanWindow> windows, DateTimeOffset from, DateTimeOffset to)
    {
        foreach (var w in windows)
        {
            if (PlanCheck.TryUtc(w.Start, out var start) && PlanCheck.TryUtc(w.End, out var end))
            {
                var s = start < from ? from : start;
                var e = end > to ? to : end;
                if (s < e)
                {
                    yield return (s, e);
                }
            }
        }
    }
}
