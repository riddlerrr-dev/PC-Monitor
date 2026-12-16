using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace PCMonitor.Agent.Tests;

public class StateStoreTests
{
    internal static readonly string Token = new('T', 43);

    internal static Pairing SamplePairing(string host = "192.0.2.5") => new()
    {
        Host = host,
        Port = 8444,
        Pin = new string('a', 64),
        AgentId = 3,
        Token = Token,
    };

    private static byte[] PlanAt(string hubTime)
    {
        var plan = JsonNode.Parse(TestFiles.SamplePlan())!.AsObject();
        plan["hub_time"] = hubTime;
        return Encoding.UTF8.GetBytes(plan.ToJsonString());
    }

    [Fact]
    public void APlanIsSavedExactlyAsReceivedWithNoTemporaryFileLeft()
    {
        using var folder = new TempFolder();
        var store = TestFiles.Store(folder.Path);
        var bytes = TestFiles.SamplePlan();
        store.SavePlan(bytes);
        Assert.Equal(bytes, File.ReadAllBytes(folder.File(StateStore.PlanFile)));
        Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
    }

    [Fact]
    public void TheLastGoodPlanBecomesThePreviousCopy()
    {
        using var folder = new TempFolder();
        var store = TestFiles.Store(folder.Path);
        var first = PlanAt("2026-12-15T17:00:00Z");
        var second = PlanAt("2026-12-15T17:00:30Z");
        store.SavePlan(first);
        store.SavePlan(second);
        Assert.Equal(second, File.ReadAllBytes(folder.File(StateStore.PlanFile)));
        Assert.Equal(first, File.ReadAllBytes(folder.File(StateStore.PreviousPlanFile)));
    }

    [Fact]
    public void ABrokenPlanFallsBackToThePreviousGoodCopy()
    {
        using var folder = new TempFolder();
        var good = PlanAt("2026-12-15T17:00:00Z");
        File.WriteAllBytes(folder.File(StateStore.PreviousPlanFile), good);
        File.WriteAllText(folder.File(StateStore.PlanFile), "{\"hub_time\": \"2026-12-15T17:");

        var store = TestFiles.Store(folder.Path);
        var loaded = store.LoadPlan(out var problems);
        Assert.NotNull(loaded);
        Assert.Equal(StateStore.PreviousPlanFile, loaded.File);
        Assert.Equal(good, loaded.Bytes);
        Assert.Contains(problems, p => p.Contains(StateStore.PlanFile, StringComparison.Ordinal));
    }

    [Fact]
    public void ABrokenPlanIsNeverMovedIntoTheBackupSlot()
    {
        using var folder = new TempFolder();
        var good = PlanAt("2026-12-15T17:00:00Z");
        File.WriteAllBytes(folder.File(StateStore.PreviousPlanFile), good);
        File.WriteAllText(folder.File(StateStore.PlanFile), "broken");
        var store = TestFiles.Store(folder.Path);
        store.LoadPlan(out _);

        var next = PlanAt("2026-12-15T17:00:30Z");
        store.SavePlan(next);
        Assert.Equal(next, File.ReadAllBytes(folder.File(StateStore.PlanFile)));
        Assert.Equal(good, File.ReadAllBytes(folder.File(StateStore.PreviousPlanFile)));
    }

    [Fact]
    public void AMissingPlanFileFallsBackToThePreviousCopy()
    {
        // A power cut between the two moves of a save leaves only the previous copy.
        using var folder = new TempFolder();
        File.WriteAllBytes(folder.File(StateStore.PreviousPlanFile), TestFiles.SamplePlan());
        var loaded = TestFiles.Store(folder.Path).LoadPlan(out var problems);
        Assert.Equal(StateStore.PreviousPlanFile, loaded?.File);
        Assert.Empty(problems);
    }

    [Fact]
    public void NoPlanAtAllIsNotAProblem()
    {
        using var folder = new TempFolder();
        Assert.Null(TestFiles.Store(folder.Path).LoadPlan(out var problems));
        Assert.Empty(problems);
    }

    [Fact]
    public void BothCopiesBrokenGivesNoPlanAndSaysWhy()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(StateStore.PlanFile), "x");
        File.WriteAllText(folder.File(StateStore.PreviousPlanFile), "y");
        Assert.Null(TestFiles.Store(folder.Path).LoadPlan(out var problems));
        Assert.Equal(2, problems.Count);
    }

    [Fact]
    public void PairingIsSavedAndLoaded()
    {
        using var folder = new TempFolder();
        var store = TestFiles.Store(folder.Path);
        store.SavePairing(SamplePairing());
        Assert.Equal(SamplePairing(), store.LoadPairing(out var problem));
        Assert.Null(problem);
        Assert.Empty(Directory.GetFiles(folder.Path, "*.tmp"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"host\": \"h\", \"port\": 8444}")]
    [InlineData("{\"host\": \"bad host\", \"port\": 8444, \"pin\": \"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\", \"agent_id\": 1, \"token\": \"TTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTT\"}")]
    [InlineData("{\"host\": \"h\", \"port\": 8444, \"pin\": \"short\", \"agent_id\": 1, \"token\": \"TTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTTT\"}")]
    public void ABadPairingFileIsNotUsed(string text)
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(StateStore.PairingFile), text);
        Assert.Null(TestFiles.Store(folder.Path).LoadPairing(out var problem));
        Assert.NotNull(problem);
        Assert.DoesNotContain("TTTT", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void PairingNeverPrintsItsToken()
    {
        Assert.DoesNotContain(Token, SamplePairing().ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ARequestIsDeletedAsSoonAsItIsRead()
    {
        using var folder = new TempFolder();
        // Windows PowerShell may write a byte-order mark.
        File.WriteAllText(folder.File(StateStore.RequestFile),
            "{\"id\": \"r1\", \"action\": \"pair\", \"host\": \"hub\", \"port\": 8444, \"code\": \"123456\"}",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var request = TestFiles.Store(folder.Path).TakeRequest(out var problem);
        Assert.Null(problem);
        Assert.Equal("123456", request?.Code);
        Assert.False(File.Exists(folder.File(StateStore.RequestFile)));
        Assert.DoesNotContain("123456", request!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ABrokenRequestIsDeletedToo()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(StateStore.RequestFile), "{\"code\": \"123456\"");
        var request = TestFiles.Store(folder.Path).TakeRequest(out var problem);
        Assert.Null(request);
        Assert.NotNull(problem);
        Assert.DoesNotContain("123456", problem, StringComparison.Ordinal);
        Assert.False(File.Exists(folder.File(StateStore.RequestFile)));
    }

    [Fact]
    public void LeftoverTemporaryFilesAreRemoved()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("plan.json.tmp"), "half");
        TestFiles.Store(folder.Path).RemoveLeftovers();
        Assert.Empty(Directory.GetFiles(folder.Path));
    }

    /// <summary>The rule as on the PC, minus Administrators: files the tests make (elevated or not) then break it.</summary>
    private static StateStore SystemOnly(string folder) =>
        new(folder, new FileTrust([new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null)], FileTrust.FileSddl));

    [Fact]
    public void AFileNotOwnedBySystemOrAdministratorsIsIgnored()
    {
        using var folder = new TempFolder();
        TestFiles.Store(folder.Path).SavePairing(SamplePairing());
        var pairing = SystemOnly(folder.Path).LoadPairing(out var problem);
        Assert.Null(pairing);
        Assert.Equal("pairing.json was ignored: it isn't owned by SYSTEM or Administrators", problem);
    }

    [Fact]
    public void AFileWithASecondNameIsIgnored()
    {
        // A hard link to some other administrator-owned file the child can write to must not be read as the agent's.
        using var folder = new TempFolder();
        var store = TestFiles.Store(folder.Path);
        store.SavePairing(SamplePairing());
        TestFiles.Cmd($"mklink /H \"{folder.File("second-name.json")}\" \"{folder.File(StateStore.PairingFile)}\"");
        Assert.Null(store.LoadPairing(out var problem));
        Assert.Contains("more than one name", problem, StringComparison.Ordinal);
        Assert.False(store.IsTrusted(StateStore.PairingFile));
    }

    [Fact]
    public void ALinkInPlaceOfAFileIsNeverFollowed()
    {
        using var folder = new TempFolder();
        using var elsewhere = new TempFolder();
        TestFiles.Cmd($"mklink /J \"{folder.File(StateStore.PairingFile)}\" \"{elsewhere.Path}\"");
        var store = TestFiles.Store(folder.Path);
        Assert.Null(store.LoadPairing(out var problem));
        Assert.StartsWith("pairing.json was ignored", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void ARequestBreakingTheOwnerRuleIsDeletedUnused()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(StateStore.RequestFile),
            "{\"id\": \"r1\", \"action\": \"pair\", \"host\": \"hub\", \"port\": 8444, \"code\": \"123456\"}");
        Assert.Null(SystemOnly(folder.Path).TakeRequest(out var problem));
        Assert.Contains("isn't owned by SYSTEM or Administrators", problem, StringComparison.Ordinal);
        Assert.False(File.Exists(folder.File(StateStore.RequestFile)));
    }

    [Fact]
    public void SavedFilesGetTheLockedPermissionsNotTheFolders()
    {
        using var folder = new TempFolder();
        TestFiles.Store(folder.Path).SavePairing(SamplePairing());
        var sddl = new FileInfo(folder.File(StateStore.PairingFile)).GetAccessControl()
            .GetSecurityDescriptorSddlForm(System.Security.AccessControl.AccessControlSections.Access);
        Assert.StartsWith("D:P(A;;FA;;;SY)(A;;FA;;;BA)", sddl, StringComparison.Ordinal); // protected: nothing inherited
        Assert.DoesNotContain("ID;", sddl, StringComparison.Ordinal);
    }

    [Fact]
    public void TheAgentsOwnStateRoundTrips()
    {
        using var folder = new TempFolder();
        var store = TestFiles.Store(folder.Path);
        var time = new TimeState { Trusted = "2026-12-15T17:00:00Z", SetBack = true, ZoneName = "Europe/London", ZoneOffsetMinutes = 0 };
        store.Save(StateStore.TimeFile, time, AgentJson.Default.TimeState);
        Assert.Equal(time, store.Load(StateStore.TimeFile, AgentJson.Default.TimeState, out var problem));
        Assert.Null(problem);
        Assert.Null(store.Load(StateStore.ShownFile, AgentJson.Default.ShownFile, out problem)); // none yet
        Assert.Null(problem);
    }
}
