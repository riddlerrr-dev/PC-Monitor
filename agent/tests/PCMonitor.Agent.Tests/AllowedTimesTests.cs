using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCMonitor.Agent.Tests;

/// <summary>
/// The window lookup, and above all the weekly backup after the horizon, checked against the hub's own rules: the
/// cases in fixtures/policy-cases.json come from policy.py (tests/test_agent_policy_cases.py).
/// </summary>
public class AllowedTimesTests
{
    private static readonly JsonArray Cases = (JsonArray)JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "policy-cases.json")))!["cases"]!;

    public static TheoryData<string> CaseNames()
    {
        var names = new TheoryData<string>();
        foreach (var c in Cases)
        {
            names.Add((string)c!["name"]!);
        }

        return names;
    }

    private static Plan PlanOf(JsonNode plan)
    {
        var check = PlanCheck.Validate(Encoding.UTF8.GetBytes(plan.ToJsonString()));
        Assert.True(check.Ok, check.Problem);
        return check.Plan!;
    }

    private static AllowedTimes Times(Plan plan) => new(plan, BackupZone.Find(plan.Backup.TimeZone)!);

    private static DateTimeOffset Utc(string text) => PlanCheck.TryUtc(text, out var t) ? t : throw new FormatException(text);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void MatchesThePolicyOfTheHub(string name)
    {
        var c = Cases.Single(x => (string)x!["name"]! == name)!;
        var times = Times(PlanOf(c["plan"]!));
        var wrong = new List<string>();
        foreach (var p in c["probes"]!.AsArray())
        {
            var at = Utc((string)p![0]!);
            var expected = new Verdict(
                (bool)p[1]!,
                (string)p[2]! switch { "allowed" => Reason.Allowed, "blocked" => Reason.Blocked, _ => Reason.OutsideHours },
                p[3] is null ? null : Utc((string)p[3]!));
            var actual = times.At(at);
            if (actual != expected)
            {
                wrong.Add($"{p[0]}: expected {expected}, got {actual}");
            }
        }

        Assert.True(wrong.Count == 0, $"{wrong.Count} probes differ from policy.py:\n" + string.Join('\n', wrong.Take(20)));
    }

    [Fact]
    public void TheCasesAreThere()
    {
        Assert.True(Cases.Count >= 10);
        Assert.All(Cases, c => Assert.True(c!["probes"]!.AsArray().Count > 100));
    }

    [Fact]
    public void AWindowEndingAtTheHorizonJoinsTheBackupSoTheHorizonIsNoDeadline()
    {
        // The sample plan: 16:00-21:00 every weekday; the horizon is a Tuesday at 17:00, inside that window.
        var c = Cases.Single(x => (string)x!["name"]! == "school-week")!;
        var plan = PlanOf(c["plan"]!);
        var horizon = Utc(plan.Horizon);
        Assert.Equal(plan.Horizon, plan.Windows[^1].End);
        var verdict = Times(plan).At(horizon - TimeSpan.FromMinutes(10));
        Assert.True(verdict.Allowed);
        Assert.Equal(horizon.Date.AddHours(21), verdict.Deadline?.UtcDateTime); // 21:00, not the horizon
    }

    [Fact]
    public void AnOpenEndedBlockStaysAfterTheListRunsOut()
    {
        var c = Cases.Single(x => (string)x!["name"]! == "block-open-ended")!;
        var plan = PlanOf(c["plan"]!);
        var times = Times(plan);
        for (var days = 0; days < 60; days++)
        {
            var at = Utc(plan.Horizon).AddDays(days).AddHours(1);
            Assert.Equal(new Verdict(false, Reason.Blocked, null), times.At(at));
        }
    }

    [Fact]
    public void LongAfterTheHorizonTheWeeklyScheduleStillRepeats()
    {
        var c = Cases.Single(x => (string)x!["name"]! == "school-week")!;
        var plan = PlanOf(c["plan"]!);
        var times = Times(plan);
        // A Wednesday in March, months after the plan: Wednesday is 16:00-21:00, and London is on GMT until the 28th.
        Assert.Equal(new Verdict(true, Reason.Allowed, Utc("2027-03-10T21:00:00Z")), times.At(Utc("2027-03-10T18:00:00Z")));
        Assert.Equal(new Verdict(false, Reason.OutsideHours, null), times.At(Utc("2027-03-10T22:00:00Z")));
        // In BST, the same rule is an hour earlier in UTC.
        Assert.Equal(new Verdict(true, Reason.Allowed, Utc("2027-04-07T20:00:00Z")), times.At(Utc("2027-04-07T19:00:00Z")));
    }

    [Fact]
    public void WithoutTheTimeZoneAFixedOffsetIsUsedAndNothingIsAlwaysAllowed()
    {
        var c = Cases.Single(x => (string)x!["name"]! == "school-week")!;
        var plan = PlanOf(c["plan"]!);
        var times = new AllowedTimes(plan, BackupZone.Fixed("Europe/London", TimeSpan.Zero));
        Assert.True(times.Zone.IsFixed);
        // Before the horizon the plan's windows (UTC) decide, zone or not.
        Assert.False(times.At(Utc("2026-12-16T10:00:00Z")).Allowed);
        // After it, the backup at the fixed offset: in winter, the same as London.
        Assert.True(times.At(Utc("2027-01-20T17:00:00Z")).Allowed);
        Assert.False(times.At(Utc("2027-01-20T22:00:00Z")).Allowed);
        // In summer it is an hour out (the known cost), but still the schedule, never all day.
        Assert.True(times.At(Utc("2027-06-16T20:30:00Z")).Allowed);
        Assert.False(times.At(Utc("2027-06-16T23:00:00Z")).Allowed);
    }

    [Fact]
    public void ClockTimesAreShownInTheHubsZone()
    {
        var c = Cases.Single(x => (string)x!["name"]! == "spring-forward-new-york")!;
        var times = Times(PlanOf(c["plan"]!));
        Assert.Equal("21:00", times.Clock(Utc("2027-02-11T02:00:00Z"))); // EST, UTC-5
        Assert.Equal("22:00", times.Clock(Utc("2027-03-15T02:00:00Z"))); // EDT, UTC-4
    }

    [Theory]
    [InlineData("2027-03-28T01:30", "2027-03-28T01:30:00Z")] // skipped hour in London: the offset from before (GMT)
    [InlineData("2027-10-31T01:30", "2027-10-31T00:30:00Z")] // repeated hour: its first occurrence (BST)
    [InlineData("2027-07-01T12:00", "2027-07-01T11:00:00Z")]
    public void LocalTimesBecomeInstantsAsPythonReadsThem(string local, string utc)
    {
        var zone = BackupZone.Find("Europe/London")!;
        var instant = zone.ToInstant(DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(Utc(utc), instant);
    }

    [Fact]
    public void AnUnknownZoneIsNotFound()
    {
        Assert.Null(BackupZone.Find("Mars/Olympus_Mons"));
    }

    [Fact]
    public void TheSamplePlanFromTheHubIsReadable()
    {
        var plan = PlanCheck.Validate(TestFiles.SamplePlan()).Plan!;
        var times = Times(plan);
        Assert.Equal(Reason.Blocked, times.At(Utc("2026-12-15T17:00:00Z")).Reason); // the sample's dated Block
        Assert.True(times.At(Utc("2026-12-16T13:00:00Z")).Allowed); // holiday mode, once the Block ends
        _ = JsonSerializer.Serialize(plan, AgentJson.Default.Plan);
    }
}
