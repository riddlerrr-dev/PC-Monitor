using System.Text;
using System.Text.Json.Nodes;

namespace PCMonitor.Agent.Tests;

/// <summary>The plan check, against the shared sample plan the hub's tests write (so the two sides can't drift).</summary>
public class PlanCheckTests
{
    private static JsonObject Sample() => JsonNode.Parse(TestFiles.SamplePlan())!.AsObject();

    private static PlanCheckResult Check(JsonNode plan) => PlanCheck.Validate(Encoding.UTF8.GetBytes(plan.ToJsonString()));

    private static void AssertRefused(JsonNode plan, string because)
    {
        var result = Check(plan);
        Assert.False(result.Ok, "the plan should have been refused");
        Assert.Contains(because, result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHubsSamplePlanPasses()
    {
        var result = PlanCheck.Validate(TestFiles.SamplePlan());
        Assert.True(result.Ok, result.Problem);
        var plan = result.Plan!;
        Assert.Equal("2026-12-15T17:00:00Z", plan.HubTime);
        Assert.NotEmpty(plan.Windows);
        Assert.Equal("Europe/London", plan.Backup.TimeZone);
        Assert.True(plan.Backup.Block.Active);
        Assert.Equal("2026-12-20", plan.Backup.Holiday.Until);
        var command = Assert.Single(plan.Commands);
        Assert.Equal(("message", "Dinner in 10 minutes"), (command.Type, command.Text));
    }

    [Fact]
    public void UnknownFieldsAreIgnored()
    {
        var plan = Sample();
        plan["something_new"] = new JsonObject { ["nested"] = 1 };
        plan["backup"]!["extra"] = "x";
        ((JsonObject)plan["windows"]![0]!)["label"] = "evening";
        plan["commands"]!.AsArray().Add(new JsonObject
        {
            ["id"] = 99,
            ["type"] = "a_future_command",
            ["expires_at"] = "2026-12-15T18:00:00Z",
            ["colour"] = "blue",
        });
        Assert.True(Check(plan).Ok, Check(plan).Problem);
    }

    [Fact]
    public void UnsortedWindowsAreRefused()
    {
        var plan = Sample();
        var windows = plan["windows"]!.AsArray();
        var first = windows[0]!.DeepClone();
        windows.RemoveAt(0);
        windows.Add(first);
        AssertRefused(plan, "out of order");
    }

    [Fact]
    public void OverlappingWindowsAreRefused()
    {
        var plan = Sample();
        var windows = plan["windows"]!.AsArray();
        windows[1]!["start"] = windows[0]!["start"]!.GetValue<string>();
        AssertRefused(plan, "overlaps");
    }

    [Fact]
    public void AWindowThatEndsBeforeItStartsIsRefused()
    {
        var plan = Sample();
        plan["windows"]![0]!["end"] = plan["windows"]![0]!["start"]!.GetValue<string>();
        AssertRefused(plan, "doesn't end after it starts");
    }

    [Fact]
    public void AHorizonInThePastIsRefused()
    {
        var plan = Sample();
        plan["horizon"] = "2026-12-15T16:59:59Z"; // before the hub's time
        AssertRefused(plan, "horizon");
    }

    [Fact]
    public void AWindowPastTheHorizonIsRefused()
    {
        var plan = Sample();
        plan["windows"]!.AsArray().Add(new JsonObject { ["start"] = "2027-02-01T10:00:00Z", ["end"] = "2027-02-01T11:00:00Z" });
        AssertRefused(plan, "ends after the horizon");
    }

    [Theory]
    [InlineData("2026-12-16T13:00:00+01:00")]
    [InlineData("2026-12-16T13:00:00")]
    [InlineData("16/12/2026 13:00")]
    [InlineData("")]
    public void TimesMustBeUtc(string time)
    {
        var plan = Sample();
        plan["windows"]![0]!["start"] = time;
        AssertRefused(plan, "UTC");
    }

    [Fact]
    public void HubTimeMustBeUtc()
    {
        var plan = Sample();
        plan["hub_time"] = "2026-12-15T17:00:00+00:00";
        AssertRefused(plan, "hub_time");
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("not json")]
    public void BrokenJsonIsRefused(string text)
    {
        var result = PlanCheck.Validate(Encoding.UTF8.GetBytes(text));
        Assert.False(result.Ok);
        Assert.NotNull(result.Problem);
    }

    [Fact]
    public void HalfAPlanIsRefused()
    {
        // As if a write had been cut off by a power cut.
        var bytes = TestFiles.SamplePlan();
        Assert.False(PlanCheck.Validate(bytes.AsSpan(0, bytes.Length / 2)).Ok);
    }

    [Theory]
    [InlineData("hub_time")]
    [InlineData("horizon")]
    [InlineData("windows")]
    [InlineData("warnings")]
    [InlineData("grace_seconds")]
    [InlineData("enforcement_enabled")]
    [InlineData("backup")]
    [InlineData("commands")]
    public void AMissingFieldIsRefused(string field)
    {
        var plan = Sample();
        plan.Remove(field);
        Assert.False(Check(plan).Ok);
    }

    [Fact]
    public void ANullWhereAValueIsNeededIsRefused()
    {
        var plan = Sample();
        plan["backup"]!["time_zone"] = null;
        Assert.False(Check(plan).Ok);
    }

    [Fact]
    public void AWrongTypeIsRefused()
    {
        var plan = Sample();
        plan["grace_seconds"] = "sixty";
        Assert.False(Check(plan).Ok);
    }

    [Fact]
    public void TheBackupNeedsAllSevenDays()
    {
        var plan = Sample();
        plan["backup"]!["schedule"]!.AsObject().Remove("sun");
        AssertRefused(plan, "seven days");
    }

    [Fact]
    public void NoWindowsAtAllIsAValidPlan()
    {
        // An open-ended Block removes every window (docs/decisions/0002-agent-api.md).
        var plan = Sample();
        plan["windows"] = new JsonArray();
        plan["backup"]!["block"] = new JsonObject { ["active"] = true, ["until"] = null };
        Assert.True(Check(plan).Ok);
    }

    [Fact]
    public void TheProblemNeverQuotesThePlan()
    {
        var plan = Sample();
        plan["grace_seconds"] = "secret-looking-value";
        var problem = Check(plan).Problem!;
        Assert.DoesNotContain("secret-looking-value", problem, StringComparison.Ordinal);
    }
    [Theory]
    [InlineData("Nowhere/Made_Up")]
    [InlineData("Etc/GMT+5")]
    public void AZoneWindowsCantFindIsStillAccepted(string zone)
    {
        // The windows are in UTC; the zone only matters for the backup, which falls back to a fixed offset.
        var plan = Sample();
        plan["backup"]!["time_zone"] = zone;
        Assert.True(Check(plan).Ok, Check(plan).Problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../../etc")]
    [InlineData("Europe/London; rm")]
    public void ATimeZoneThatIsntANameIsRefused(string zone)
    {
        var plan = Sample();
        plan["backup"]!["time_zone"] = zone;
        AssertRefused(plan, "isn't a time zone name");
    }

    [Theory]
    [InlineData("mode", "sometimes", "has an unknown mode")]
    [InlineData("start", "24:00", "has a time that isn't HH:MM")]
    [InlineData("start", "9:00", "has a time that isn't HH:MM")]
    [InlineData("end", "21:60", "has a time that isn't HH:MM")]
    [InlineData("end", "21:00\n", "has a time that isn't HH:MM")]
    public void ABadBackupRuleIsRefused(string field, string value, string because)
    {
        var plan = Sample();
        plan["backup"]!["schedule"]!["wed"]![field] = value;
        AssertRefused(plan, $"rule for wed {because}");

        plan = Sample();
        plan["backup"]!["holiday"]![field] = value;
        AssertRefused(plan, $"holiday rule {because}");
    }

    [Theory]
    [InlineData("all")]
    [InlineData("none")]
    public void EveryModeThePolicyKnowsIsAccepted(string mode)
    {
        var plan = Sample();
        plan["backup"]!["schedule"]!["sun"]!["mode"] = mode;
        plan["backup"]!["holiday"]!["mode"] = mode;
        Assert.True(Check(plan).Ok, Check(plan).Problem);
    }

    [Fact]
    public void ABadHolidayDateOrBlockTimeIsRefused()
    {
        var plan = Sample();
        plan["backup"]!["holiday"]!["until"] = "20/12/2026";
        AssertRefused(plan, "holiday.until isn't a date");
        plan = Sample();
        plan["backup"]!["block"]!["until"] = "2026-12-16T13:00:00+01:00";
        AssertRefused(plan, "block.until isn't a UTC time");
    }
}

/// <summary>"Plan changed" is logged only when something that matters changed, not at every check-in.</summary>
public class PlanChangesTests
{
    private static Plan Parse(JsonNode node) => PlanCheck.Validate(Encoding.UTF8.GetBytes(node.ToJsonString())).Plan!;

    private static JsonObject Sample() => JsonNode.Parse(TestFiles.SamplePlan())!.AsObject();

    [Fact]
    public void TheNextCheckInsPlanIsNoChange()
    {
        // An hour later: the hub time and horizon have moved on, a window has appeared at the end, commands differ.
        var later = Sample();
        later["hub_time"] = "2026-12-15T18:00:00Z";
        later["horizon"] = "2027-01-12T18:00:00Z";
        later["windows"]!.AsArray().Add(new JsonObject { ["start"] = "2027-01-12T17:30:00Z", ["end"] = "2027-01-12T18:00:00Z" });
        later["commands"] = new JsonArray();
        Assert.Null(PlanChanges.Describe(Parse(Sample()), Parse(later)));
    }

    [Fact]
    public void ChangesAreNamed()
    {
        var changed = Sample();
        changed["windows"]![0]!["end"] = "2026-12-16T21:00:00Z"; // an hour less
        changed["warnings"] = new JsonArray(10, 1);
        changed["grace_seconds"] = 90;
        changed["enforcement_enabled"] = false;
        changed["backup"]!["block"]!["active"] = false;
        Assert.Equal(
            "the allowed times, the warnings, the countdown, enforcement paused, the weekly backup",
            PlanChanges.Describe(Parse(Sample()), Parse(changed)));
    }
}
