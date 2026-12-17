using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace PCMonitor.Agent.Tests;

public sealed class AgentWorkerTests : IDisposable
{
    private const string Code = "482913";
    private static readonly string NewToken = new('N', 43);
    private static readonly string HubPin = new('b', 64);
    private static readonly DateTimeOffset Start = new(2026, 12, 15, 17, 0, 0, TimeSpan.Zero);

    private readonly TempFolder _folder = new();
    private readonly FakeFolder _data;
    private readonly FakeHub _hub = new();
    private readonly CapturedLog _log = new();
    private readonly ManualTime _time = new(Start);
    private readonly FakeStandbyLog _standby = new();
    private readonly WakeSignal _wake;
    private readonly FileLog _fileLog;
    private readonly FakePower _power = new();
    private readonly FakeScreen _screen = new();
    private readonly FakeNetwork _network = new();

    public AgentWorkerTests()
    {
        _data = new FakeFolder(_folder.Path);
        _fileLog = new FileLog(_time);
        _wake = new WakeSignal(_time, _standby);
    }

    public void Dispose()
    {
        // Nothing logged in any test may hold the token or the code: neither the old token, the new one, nor the code.
        foreach (var secret in new[] { StateStoreTests.Token, NewToken, Code })
        {
            Assert.DoesNotContain(secret, _log.All, StringComparison.Ordinal);
            foreach (var file in Directory.Exists(Path.Combine(_folder.Path, "logs"))
                         ? Directory.GetFiles(Path.Combine(_folder.Path, "logs")) : [])
            {
                Assert.DoesNotContain(secret, File.ReadAllText(file), StringComparison.Ordinal);
            }
        }

        _wake.Dispose();
        _fileLog.Dispose();
        _folder.Dispose();
    }

    private AgentWorker Worker() =>
        new(_log, _data, _hub, _fileLog, _wake, _time, new Backoff(new FixedRandom(0.5)), new AgentParts(_power, _screen, _network), TestFiles.Trust);

    private StateStore Store => TestFiles.Store(_folder.Path);

    private void Request(string action, string host = "hub.lan", int port = 8444, string? code = Code) =>
        File.WriteAllText(_folder.File(StateStore.RequestFile), new JsonObject
        {
            ["id"] = "req-1",
            ["action"] = action,
            ["host"] = host,
            ["port"] = port,
            ["code"] = code,
        }.ToJsonString());

    private PairResult Result()
    {
        var text = File.ReadAllText(_folder.File(StateStore.ResultFile));
        return System.Text.Json.JsonSerializer.Deserialize(text, AgentJson.Default.PairResult)!;
    }

    private static byte[] Plan(string hubTime = "2026-12-15T17:00:00Z")
    {
        var plan = JsonNode.Parse(TestFiles.SamplePlan())!.AsObject();
        plan["hub_time"] = hubTime;
        return Encoding.UTF8.GetBytes(plan.ToJsonString());
    }

    /// <summary>The sample plan, unblocked, and allowed from <paramref name="hubTime"/> to 12:00 the next day.</summary>
    private static byte[] AllDayPlan(string hubTime)
    {
        var plan = JsonNode.Parse(Plan(hubTime))!.AsObject();
        plan["windows"]!.AsArray().Insert(0, new JsonObject { ["start"] = hubTime, ["end"] = "2026-12-16T12:00:00Z" });
        plan["backup"]!["block"]!["active"] = false;
        return Encoding.UTF8.GetBytes(plan.ToJsonString());
    }

    /// <summary>The sample plan with an open-ended Block from <paramref name="hubTime"/>: no windows at all.</summary>
    private static byte[] BlockedPlan(string hubTime)
    {
        var plan = JsonNode.Parse(Plan(hubTime))!.AsObject();
        plan["windows"] = new JsonArray();
        plan["backup"]!["block"]!["until"] = null;
        return Encoding.UTF8.GetBytes(plan.ToJsonString());
    }

    // ---------- the data folder ----------

    [Fact]
    public async Task AFailedLockdownKeepsRunningTouchesNothingAndTriesAgain()
    {
        _data.Problem = "Windows error 32";
        File.WriteAllText(_folder.File(StateStore.PairingFile), "planted by someone else");
        Request("pair");
        var worker = Worker();

        var wait = await worker.StepAsync(CancellationToken.None);
        Assert.False(worker.Ready);
        Assert.Equal(AgentWorker.LockdownRetry, wait);
        Assert.Empty(_hub.Calls); // nothing read: no pairing, no check-in
        Assert.True(File.Exists(_folder.File(StateStore.RequestFile)));
        Assert.False(Directory.Exists(Path.Combine(_folder.Path, "logs")));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Windows error 32", StringComparison.Ordinal));

        // Not again until the retry time.
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(1, _data.Attempts);

        _time.Advance(TimeSpan.FromMinutes(2));
        _data.Problem = null;
        _data.Empty(); // the real folder empties an untrusted folder; the fake does it here
        await worker.StepAsync(CancellationToken.None);
        Assert.True(worker.Ready);
        Assert.Equal(2, _data.Attempts);
    }

    [Fact]
    public async Task ARepeatedLockdownFailureIsLoggedOnceAnHour()
    {
        _data.Problem = "still failing";
        var worker = Worker();
        for (var i = 0; i < 10; i++)
        {
            await worker.StepAsync(CancellationToken.None);
            _time.Advance(AgentWorker.LockdownRetry);
        }

        Assert.Single(_log.Entries, e => e.Level == LogLevel.Error);
        _time.Advance(TimeSpan.FromHours(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(2, _log.Entries.Count(e => e.Level == LogLevel.Error));
    }

    // ---------- pairing ----------

    [Fact]
    public async Task PairingSavesTheTokenAndPinAndChecksInAtOnce()
    {
        Request("pair");
        _hub.OnPair = (_, _) => new PairReply(HubStatus.Ok, null, 7, NewToken, HubPin);
        var worker = Worker();

        await worker.StepAsync(CancellationToken.None);

        var pairing = Store.LoadPairing(out _);
        Assert.Equal(new Pairing { Host = "hub.lan", Port = 8444, Pin = HubPin, AgentId = 7, Token = NewToken }, pairing);
        var result = Result();
        Assert.True(result.Ok);
        Assert.Equal("req-1", result.Id);
        Assert.Equal(Pin.Display(HubPin), result.Fingerprint);
        Assert.Equal(["pair hub.lan:8444", "checkin hub.lan:8444"], _hub.Calls);
        Assert.Equal(Code, _hub.CodesSeen.Single());
        Assert.DoesNotContain(NewToken, File.ReadAllText(_folder.File(StateStore.ResultFile)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRequestIsDeletedBeforePairingStarts()
    {
        Request("pair");
        bool? stillThere = null;
        _hub.OnPair = (_, _) =>
        {
            stillThere = File.Exists(_folder.File(StateStore.RequestFile));
            return new PairReply(HubStatus.Unreachable, "the connection was refused");
        };
        await Worker().StepAsync(CancellationToken.None);
        Assert.False(stillThere);
        Assert.False(File.Exists(_folder.File(StateStore.RequestFile)));
    }

    [Fact]
    public async Task AFailedRePairingKeepsTheOldPairingAndPlan()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var plan = Plan();
        Store.SavePlan(plan);
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None); // loads and checks in

        Request("pair", host: "new-hub.lan");
        _hub.OnPair = (_, _) => new PairReply(HubStatus.Conflict, "HTTP 409");
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(StateStoreTests.SamplePairing(), Store.LoadPairing(out _));
        Assert.Equal(plan, File.ReadAllBytes(_folder.File(StateStore.PlanFile)));
        var result = Result();
        Assert.False(result.Ok);
        Assert.Contains("Unpair the old PC in Settings first", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASuccessfulRePairingReplacesTheTokenAndKeepsThePlanUntilTheNewHubSendsOne()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var plan = Plan();
        Store.SavePlan(plan);
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        Request("pair", host: "new-hub.lan");
        _hub.OnPair = (_, _) => new PairReply(HubStatus.Ok, null, 8, NewToken, HubPin);
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unreachable, "no network");
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(NewToken, Store.LoadPairing(out _)?.Token);
        Assert.Equal(plan, File.ReadAllBytes(_folder.File(StateStore.PlanFile)));
    }

    [Theory]
    [InlineData((int)HubStatus.Unauthorized, "Wrong or expired code")]
    [InlineData((int)HubStatus.TooManyTries, "Too many wrong codes")]
    [InlineData((int)HubStatus.Unreachable, "Couldn't reach a hub at hub.lan:8444")]
    [InlineData((int)HubStatus.BadReply, "wasn't understood")]
    public async Task PairingFailuresAreExplainedInPlainWords(int statusValue, string message)
    {
        var status = (HubStatus)statusValue;
        Request("pair");
        _hub.OnPair = (_, _) => new PairReply(status, "why");
        await Worker().StepAsync(CancellationToken.None);
        var result = Result();
        Assert.False(result.Ok);
        Assert.Contains(message, result.Message, StringComparison.Ordinal);
        Assert.Null(Store.LoadPairing(out _));
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("1234567")]
    [InlineData("abcdef")]
    [InlineData(null)]
    public async Task ABadCodeIsRefusedWithoutAskingTheHub(string? code)
    {
        Request("pair", code: code);
        await Worker().StepAsync(CancellationToken.None);
        Assert.False(Result().Ok);
        Assert.Empty(_hub.Calls);
    }

    [Fact]
    public async Task ABadAddressIsRefused()
    {
        Request("pair", host: "not a host");
        await Worker().StepAsync(CancellationToken.None);
        Assert.False(Result().Ok);
        Assert.Empty(_hub.Calls);
    }

    // ---------- changing the hub's address ----------

    [Fact]
    public async Task TheAddressChangesWithoutPairingWhenTheHubThereHasThePinnedKey()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        Request("address", host: "192.0.2.77", port: 8443, code: null);
        await worker.StepAsync(CancellationToken.None);

        var pairing = Store.LoadPairing(out _)!;
        Assert.Equal(("192.0.2.77", 8443), (pairing.Host, pairing.Port));
        Assert.Equal(StateStoreTests.SamplePairing().Token, pairing.Token);
        Assert.Equal(StateStoreTests.SamplePairing().Pin, pairing.Pin);
        Assert.True(Result().Ok);
        Assert.DoesNotContain(_hub.Calls, c => c.StartsWith("pair", StringComparison.Ordinal));
        Assert.Equal(StateStoreTests.SamplePairing().Pin, _hub.PinsSeen.Last());
    }

    [Theory]
    [InlineData((int)HubStatus.WrongKey, "different key")]
    [InlineData((int)HubStatus.Unreachable, "Couldn't reach")]
    public async Task TheAddressIsKeptIfTheNewOneIsntTheSameHub(int statusValue, string message)
    {
        var status = (HubStatus)statusValue;
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        Request("address", host: "192.0.2.66", code: null);
        _hub.OnCheckin = (hub, _, _) => hub.Host == "192.0.2.66" ? new CheckinReply(status, "why") : new CheckinReply(HubStatus.Ok, null, Plan());
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(StateStoreTests.SamplePairing(), Store.LoadPairing(out _));
        var result = Result();
        Assert.False(result.Ok);
        Assert.Contains(message, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ChangingTheAddressNeedsAPairing()
    {
        Request("address", code: null);
        await Worker().StepAsync(CancellationToken.None);
        Assert.Contains("isn't paired", Result().Message, StringComparison.Ordinal);
    }

    // ---------- checking in ----------

    [Fact]
    public async Task AGoodPlanIsSavedAsReceived()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var plan = Plan("2026-12-15T17:00:30Z");
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, plan);
        var wait = await Worker().StepAsync(CancellationToken.None);

        Assert.Equal(plan, File.ReadAllBytes(_folder.File(StateStore.PlanFile)));
        Assert.Equal(AgentWorker.PollEvery, wait);
        Assert.Equal(AgentInfo.Version, _hub.Bodies.Single().Version);
        Assert.Equal("2026-12-15T17:00:00Z", _hub.Bodies.Single().Clock);
    }

    [Fact]
    public async Task ABadPlanIsNotSavedAndThePreviousOneIsKept()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var good = Plan();
        Store.SavePlan(good);
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, Encoding.UTF8.GetBytes("{\"hub_time\": 1}"));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(31));
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(good, File.ReadAllBytes(_folder.File(StateStore.PlanFile)));
        Assert.Single(_log.Entries, e => e.Message.Contains("failed the check", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AfterUnpairingTheDataIsKeptAndItKeepsTryingSlowly()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var plan = Plan();
        Store.SavePlan(plan);
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unauthorized, "HTTP 401");
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(StateStoreTests.SamplePairing(), Store.LoadPairing(out _));
        Assert.Equal(plan, File.ReadAllBytes(_folder.File(StateStore.PlanFile)));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("no longer accepts", StringComparison.Ordinal));

        // Nothing more until about 5 minutes later, and the warning isn't repeated.
        _time.Advance(TimeSpan.FromMinutes(4));
        await worker.StepAsync(CancellationToken.None);
        Assert.Single(_hub.Calls);
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(2, _hub.Calls.Count);
        Assert.Single(_log.Entries, e => e.Message.Contains("no longer accepts", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenTheHubCantBeReachedTheWaitsGrowAndALongOutageIsLoggedOnce()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unreachable, "no network");
        var worker = Worker();
        var times = new List<DateTimeOffset>();
        for (var i = 0; i < 2000 && _time.Now < Start.AddMinutes(30); i++)
        {
            var before = _hub.Calls.Count;
            await worker.StepAsync(CancellationToken.None);
            if (_hub.Calls.Count > before)
            {
                times.Add(_time.Now);
            }

            _time.Advance(TimeSpan.FromSeconds(1));
        }

        var gaps = times.Zip(times.Skip(1), (a, b) => (int)Math.Round((b - a).TotalSeconds)).ToList();
        // Every 2 seconds for the first 10 (switched on: the saved plan may be out of date), then the usual growing waits.
        Assert.Equal([2, 2, 2, 2, 2, 15, 30, 60, 120, 240, 240], gaps.Take(11));
        Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Haven't reached", StringComparison.Ordinal));

        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, Plan());
        _wake.CheckInSoon(TimeSpan.Zero, "network change");
        await worker.StepAsync(CancellationToken.None);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("again after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANetworkChangeChecksInSoonInsteadOfAfterTheLongWait()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unreachable, "no network");
        var worker = Worker();
        for (var i = 0; i < 6; i++)
        {
            await StepUntilCheckinAsync(worker); // the waits grow to 4 minutes
        }

        var calls = _hub.Calls.Count;
        _time.Advance(TimeSpan.FromSeconds(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(calls, _hub.Calls.Count); // the next try is minutes away

        _wake.CheckInSoon(NetworkWatch.Settle, "network change");
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(calls, _hub.Calls.Count); // a moment to settle first
        _time.Advance(NetworkWatch.Settle);
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(calls + 1, _hub.Calls.Count);
    }

    private async Task StepUntilCheckinAsync(AgentWorker worker)
    {
        var before = _hub.Calls.Count;
        for (var i = 0; i < 1000 && _hub.Calls.Count == before; i++)
        {
            await worker.StepAsync(CancellationToken.None);
            if (_hub.Calls.Count == before)
            {
                _time.Advance(TimeSpan.FromSeconds(1));
            }
        }

        Assert.True(_hub.Calls.Count > before, "it never checked in");
    }

    [Fact]
    public async Task AWrongKeyIsLoggedAsSuchOnce()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.WrongKey, "the hub's key isn't the one this PC paired with");
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Single(_log.Entries, e => e.Message.Contains("nothing was sent", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NotPairedMeansNoCheckIns()
    {
        var wait = await Worker().StepAsync(CancellationToken.None);
        Assert.Empty(_hub.Calls);
        Assert.Equal(AgentWorker.PollEvery, wait);
    }

    [Fact]
    public async Task TheLocalLogIsWrittenOnceTheFolderIsLocked()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        var logger = _fileLog.CreateLogger("PCMonitor.Agent.AgentWorker");
        logger.Write(LogLevel.Information, "before");
        await worker.StepAsync(CancellationToken.None);
        logger.Write(LogLevel.Information, "after");
        var text = File.ReadAllText(Path.Combine(_folder.Path, "logs", FileLog.FileName));
        Assert.DoesNotContain("before", text, StringComparison.Ordinal);
        Assert.Contains("after", text, StringComparison.Ordinal);
    }

    // ---------- enforcement ----------

    /// <summary>Inside an allowed window of the sample plan (16 December, 13:00 to 22:00 UTC).</summary>
    private static readonly DateTimeOffset Allowed = new(2026, 12, 16, 15, 0, 0, TimeSpan.Zero);

    private static byte[] PlanWith(string hubTime, Action<JsonObject> change)
    {
        var plan = JsonNode.Parse(Plan(hubTime))!.AsObject();
        change(plan);
        return Encoding.UTF8.GetBytes(plan.ToJsonString());
    }

    private void HubSends(Func<byte[]> plan) =>
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, plan());

    private void HubUnreachable() =>
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unreachable, "no network", null);

    private void SaveTimeState(DateTimeOffset trusted, bool setBack = false) =>
        Store.Save(StateStore.TimeFile, new TimeState { Trusted = TrustedClock.Iso(trusted), SetBack = setBack }, AgentJson.Default.TimeState);

    private List<string> EventTypes => _hub.Events.Select(e => e.Type).ToList();

    /// <summary>Countdowns shown (the shutdown itself is sent when one runs out).</summary>
    private int Countdowns => _screen.Shown.Count(m => m.Text.Contains("Shutting down in", StringComparison.Ordinal));

    /// <summary>Steps for a while, as the service loop would, moving time on by each wait.</summary>
    private async Task RunFor(AgentWorker worker, TimeSpan span)
    {
        var end = _time.Counter + span;
        while (_time.Counter < end)
        {
            var wait = await worker.StepAsync(CancellationToken.None);
            _time.Advance(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task SwitchingOnInAllowedTimeIsReportedAfterTheFirstCheckIn()
    {
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));

        await Worker().StepAsync(CancellationToken.None);

        var e = Assert.Single(_hub.Events);
        Assert.Equal(("power_on", "PC turned on", "2026-12-16T15:00:00Z"), (e.Type, e.Message, e.Time));
        Assert.Empty(_power.Shutdowns);
        Assert.Empty(Store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out _)!.Events); // sent, so removed
    }

    [Fact]
    public async Task SwitchingOnWhileBlockedGivesTheCountdown()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());

        await Worker().StepAsync(CancellationToken.None);

        Assert.Equal(["power_on_outside", "shutdown_sent"], EventTypes);
        Assert.Equal("PC turned on while blocked (17:00)", _hub.Events[0].Message);
        Assert.Equal(1, Countdowns);
        Assert.Contains(_screen.Shown, m => m.Text.Contains("blocked", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OfflineTheSavedPlanIsEnforcedAndEventsWaitForTheHub()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan());
        SaveTimeState(Start);
        HubUnreachable();
        var worker = Worker();

        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(0, Countdowns); // the hub may have news: it is given 10 seconds
        _time.Advance(AgentWorker.FreshPlanWait);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(1, Countdowns);
        Assert.Empty(_hub.Events);
        var waiting = Store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out _)!.Events;
        Assert.Equal(["power_on_outside", "shutdown_sent"], waiting.Select(e => e.Type));

        // Back online: they go to the hub with the times they happened.
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        _wake.CheckInSoon(TimeSpan.Zero, "network");
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(["power_on_outside", "shutdown_sent"], EventTypes);
        Assert.All(_hub.Events, e => Assert.Equal("2026-12-15T17:00:10Z", e.Time));
    }

    [Fact]
    public async Task WakingFromSleepIsANewSession()
    {
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        _time.Advance(TimeSpan.FromHours(8)); // asleep until 23:00, after the window ended at 22:00
        _wake.Resumed();
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["power_on", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.Equal("PC turned on or woke from sleep outside allowed hours (23:00)", _hub.Events[1].Message);
        Assert.Equal(1, Countdowns);
    }

    [Fact]
    public async Task DuringTheCountdownItChecksInEveryFewSecondsSoAnUnblockArrivesInTime()
    {
        // Found on the test laptop: an Unblock 25 seconds before the end of the countdown reached the agent too late,
        // as it checked in every 30 seconds.
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        var wait = await worker.StepAsync(CancellationToken.None); // blocked: the countdown
        Assert.Equal(1, Countdowns);
        var checkins = new List<TimeSpan>();
        for (var t = TimeSpan.Zero; t < TimeSpan.FromSeconds(40); t += wait)
        {
            _time.Advance(wait);
            var before = _hub.Calls.Count;
            wait = await worker.StepAsync(CancellationToken.None);
            if (_hub.Calls.Count > before)
            {
                checkins.Add(t + wait);
            }
        }

        Assert.InRange(checkins.Count, 7, 9); // every 5 seconds, not every 30

        // Unblocked with 15 seconds left: cancelled within 5 seconds, and the child is told.
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, AllDayPlan(TrustedClock.Iso(_time.Now)));
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(wait);
            wait = await worker.StepAsync(CancellationToken.None);
        }

        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
        Assert.StartsWith("Shutdown cancelled.", _screen.Shown[^1].Text, StringComparison.Ordinal);
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Empty(_power.Shutdowns);
        // And back to every 30 seconds, as nothing is pending.
        var after = _hub.Calls.Count;
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            await worker.StepAsync(CancellationToken.None);
        }

        Assert.InRange(_hub.Calls.Count - after, 0, 1);
    }

    [Fact]
    public async Task AFailedCheckInDuringTheCountdownIsTriedAgainInFiveSeconds()
    {
        // Found on the test laptop: one failed check-in ("ResponseEnded") put the agent back on its 12 to 17 second
        // retries, and the Unblock arrived after the shutdown.
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None); // blocked: the countdown
        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Unreachable, "connection error ResponseEnded", null);
        _time.Advance(TimeSpan.FromSeconds(5));
        await worker.StepAsync(CancellationToken.None);
        var failedAt = _hub.Calls.Count;

        _hub.OnCheckin = (_, _, _) => new CheckinReply(HubStatus.Ok, null, AllDayPlan(TrustedClock.Iso(_time.Now)));
        for (var i = 0; i < 5; i++) // 5 seconds
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await worker.StepAsync(CancellationToken.None);
        }

        Assert.Equal(failedAt + 1, _hub.Calls.Count);
        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);
        Assert.Empty(_power.Shutdowns);
    }

    [Fact]
    public void AConnectionIsntReusedOnceTheHubMayHaveClosedIt() =>
        Assert.True(HubClient.ReuseWithin < TimeSpan.FromSeconds(5)); // uvicorn closes idle connections after 5 seconds

    [Fact]
    public async Task AResumeDuringTheCountdownCarriesOnWithIt()
    {
        // Found on the test laptop: going to sleep during the countdown started it again, and reported another
        // power-on each time. Now it carries on, and the box shows the time left.
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromHours(8));
        _wake.Resumed();
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(1, Countdowns);

        _time.Advance(TimeSpan.FromSeconds(20));
        _wake.Resumed();
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["power_on", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.Equal("It's outside the allowed hours. Shutting down in 40 seconds. Save your work.", _screen.Shown[^1].Text);
        Assert.Contains("Woke during the countdown: carrying on with it", _log.All, StringComparison.Ordinal);
        _time.Advance(TimeSpan.FromSeconds(38));
        await worker.StepAsync(CancellationToken.None);
        Assert.Empty(_power.Shutdowns);
        _time.Advance(TimeSpan.FromSeconds(2)); // 60 seconds after the countdown began
        await worker.StepAsync(CancellationToken.None);
        Assert.Single(_power.Shutdowns);
    }

    [Fact]
    public async Task WakingFromModernStandbyOutsideTheHoursGivesTheCountdownAndAPowerOn()
    {
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        _wake.ScreenChanged(on: false); // into standby while allowed
        _time.Advance(TimeSpan.FromSeconds(6));
        _wake.Resumed(); // what Windows says a few seconds into standby: not a wake
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(["power_on"], EventTypes);

        _time.Advance(TimeSpan.FromHours(8)); // until 23:00, after the end at 22:00
        _wake.ScreenChanged(on: true);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["power_on", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.Equal("PC turned on or woke from sleep outside allowed hours (23:00)", _hub.Events[1].Message);
        Assert.Equal(1, Countdowns);
    }

    [Fact]
    public async Task WakingFromModernStandbyDuringTheCountdownShowsTheTimeLeft()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None); // blocked: the countdown
        _wake.ScreenChanged(on: false);
        _time.Advance(TimeSpan.FromSeconds(15));
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(TimeSpan.FromSeconds(16)); // asleep for 31 seconds
        await worker.StepAsync(CancellationToken.None);

        _wake.ScreenChanged(on: true);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal("This PC is blocked right now. Shutting down in 30 seconds. Save your work.", _screen.Shown[^1].Text); // 29 left: put back to 30
        Assert.Equal(["power_on_outside", "shutdown_sent"], EventTypes); // no second power-on
    }

    [Fact]
    public async Task ABlockWhileAsleepDoesntHoldBackTheWake()
    {
        // Found on the test laptop: a Block that arrived during Modern Standby started a countdown nobody saw, and
        // waking carried on with it, so no power-on was reported and the child had less than a minute.
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now))); // allowed until 22:00
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _wake.ScreenChanged(on: false);
        _screen.Result = MessageResult.NobodyThere;

        HubSends(() => BlockedPlan(TrustedClock.Iso(_time.Now))); // Block, while asleep
        _time.Advance(TimeSpan.FromSeconds(30));
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(["power_on", "shutdown_sent"], EventTypes);
        _time.Advance(TimeSpan.FromSeconds(20));
        await worker.StepAsync(CancellationToken.None);

        _screen.Result = MessageResult.Shown;
        _wake.ScreenChanged(on: true);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["power_on", "shutdown_sent", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.StartsWith("PC turned on or woke from sleep while blocked", _hub.Events[2].Message, StringComparison.Ordinal);
        Assert.Equal("This PC is blocked right now. Shutting down in 60 seconds. Save your work.", _screen.Shown[^1].Text);
        Assert.DoesNotContain("Woke during the countdown", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AWakeDuringTheCheckInIsTakenBeforeTheBlockItBrings()
    {
        // Found on the test laptop: offline in standby, the check-in that brought a Block was under way as the screen
        // came on. The countdown started first, so the wake carried on with it: no power-on, and two boxes.
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now))); // allowed until 22:00
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _wake.ScreenChanged(on: false);
        _screen.Result = MessageResult.NobodyThere;
        HubUnreachable(); // no network in standby
        _time.Advance(TimeSpan.FromMinutes(1));
        await worker.StepAsync(CancellationToken.None);

        _hub.OnCheckin = (_, _, _) =>
        {
            _screen.Result = MessageResult.Shown;
            _wake.ScreenChanged(on: true); // the screen comes on during the check-in
            return new CheckinReply(HubStatus.Ok, null, BlockedPlan(TrustedClock.Iso(_time.Now)));
        };
        _time.Advance(TimeSpan.FromMinutes(5));
        await worker.StepAsync(CancellationToken.None);
        HubSends(() => BlockedPlan(TrustedClock.Iso(_time.Now)));
        _time.Advance(TimeSpan.FromSeconds(1));
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["power_on", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.StartsWith("PC turned on or woke from sleep while blocked", _hub.Events[1].Message, StringComparison.Ordinal);
        Assert.Equal(["This PC is blocked right now. Shutting down in 60 seconds. Save your work."], _screen.Shown.Select(m => m.Text));
        Assert.DoesNotContain("Woke during the countdown", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SwitchedOnAfterAnUnblockWhileOffShowsNothing()
    {
        // Found on the test laptop: the saved plan still said blocked, so the countdown came before the first check-in
        // (no network yet), then "Shutdown cancelled". Now the hub is given 10 seconds first.
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan()); // blocked
        SaveTimeState(Start);
        var tries = 0;
        _hub.OnCheckin = (_, _, _) => ++tries == 1
            ? new CheckinReply(HubStatus.Unreachable, "no network yet")
            : new CheckinReply(HubStatus.Ok, null, AllDayPlan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();

        var wait = await worker.StepAsync(CancellationToken.None);
        Assert.Equal(AgentWorker.FreshPlanRetry, wait);
        _time.Advance(wait);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(["Dinner in 10 minutes"], _screen.Shown.Select(m => m.Text)); // the plan's message, and nothing else
        Assert.Equal(["power_on"], EventTypes);
    }

    [Fact]
    public async Task SigningInDuringTheCountdownChecksInFirst()
    {
        // The countdown started with the hub offline (shown to nobody); by the time the child signs in, the hub is back
        // and has unblocked the PC: nothing is shown.
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan()); // blocked
        SaveTimeState(Start);
        HubUnreachable();
        _screen.Result = MessageResult.NobodyThere;
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(AgentWorker.FreshPlanWait);
        await worker.StepAsync(CancellationToken.None);
        Assert.Equal(["power_on_outside", "shutdown_sent"], Store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out _)!.Events.Select(e => e.Type));

        HubSends(() => AllDayPlan(TrustedClock.Iso(_time.Now)));
        _screen.Result = MessageResult.Shown; // Child signs in
        _time.Advance(TimeSpan.FromSeconds(1));
        var wait = await worker.StepAsync(CancellationToken.None);
        Assert.InRange(wait, TimeSpan.Zero, AgentWorker.FreshPlanRetry); // checks in straight away (2 seconds apart at most)
        _time.Advance(wait);
        await worker.StepAsync(CancellationToken.None);

        Assert.DoesNotContain(_screen.Shown, m => m.Text.Contains("Shut", StringComparison.Ordinal));
        Assert.Contains("Cancelled the pending shutdown: now allowed", _log.All, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScreenGoingOffOnItsOwnIsntAPowerOn()
    {
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _standby.Entered = false; // idle: the screen goes off, Windows stays awake

        _wake.ScreenChanged(on: false);
        _time.Advance(TimeSpan.FromMinutes(5));
        await worker.StepAsync(CancellationToken.None);
        _wake.ScreenChanged(on: true); // the child moves the mouse
        for (var i = 0; i < 12; i++)
        {
            await worker.StepAsync(CancellationToken.None);
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(["power_on"], EventTypes);
        Assert.False(_wake.Deciding);
    }

    [Fact]
    public async Task NothingIsEnforcedWhileTheLogIsCheckedSoAWakeStartsAfresh()
    {
        // Asleep while allowed, woken after the end: the old deadline mustn't be acted on (a shutdown with no notice)
        // before the standby reaches Windows' log and the wake starts afresh, with the countdown.
        _time.Now = Allowed;
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => Plan(TrustedClock.Iso(_time.Now)));
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _wake.ScreenChanged(on: false);
        _standby.Entered = false; // not in the log yet
        _time.Advance(TimeSpan.FromHours(8)); // until 23:00, after the end at 22:00
        _wake.ScreenChanged(on: true);

        await worker.StepAsync(CancellationToken.None);
        Assert.Empty(_power.Shutdowns);
        Assert.Equal(0, Countdowns);
        _time.Advance(TimeSpan.FromSeconds(1));
        _standby.Entered = true;
        await worker.StepAsync(CancellationToken.None);

        Assert.Empty(_power.Shutdowns);
        Assert.Equal(["power_on", "power_on_outside", "shutdown_sent"], EventTypes);
        Assert.Equal(1, Countdowns);
    }

    [Fact]
    public async Task ARestartWhileThePCIsOnIsNotAPowerOnButStillEnforces()
    {
        _time.Counter = TimeSpan.FromHours(2); // Windows has been up for two hours: an upgrade or a crash recovery
        Store.SavePairing(StateStoreTests.SamplePairing());

        await Worker().StepAsync(CancellationToken.None);

        Assert.DoesNotContain(_hub.Events, e => e.Type.StartsWith("power_on", StringComparison.Ordinal));
        Assert.Contains("The agent restarted while the PC was on", _log.All, StringComparison.Ordinal);
        Assert.Equal(1, Countdowns); // blocked: the countdown, as normal
    }

    [Fact]
    public async Task NoPlanMeansNothingIsEnforcedAndThatIsLoggedOnce()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubUnreachable();
        var worker = Worker();
        await RunFor(worker, TimeSpan.FromMinutes(2));
        Assert.Empty(_power.Shutdowns);
        Assert.Single(_log.Entries, e => e.Message.StartsWith("No saved plan", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnforcementPausedOnlyMonitors()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => PlanWith(TrustedClock.Iso(_time.Now), p => p["enforcement_enabled"] = false));
        await RunFor(Worker(), TimeSpan.FromMinutes(5));
        Assert.Empty(_power.Shutdowns);
        Assert.Equal(["power_on_outside"], EventTypes);
    }

    [Fact]
    public async Task ASlowHubCantHoldThePassBeyondItsTimeLimit()
    {
        // Events wait offline, then the hub is slow: each batch takes 25 seconds to answer.
        Store.SavePairing(StateStoreTests.SamplePairing());
        var queue = EventQueue.Load(Store, _log, out _);
        for (var i = 0; i < 1000; i++)
        {
            queue.Add("warning", Start, $"event {i}");
        }

        _hub.OnEvents = events =>
        {
            _time.Advance(TimeSpan.FromSeconds(25));
            return new EventsReply(HubStatus.Ok, null, events.Select(e => new EventResult { Id = e.Id, Status = "stored" }).ToList());
        };
        await Worker().StepAsync(CancellationToken.None);

        Assert.Equal(3, _hub.EventCalls); // started at 0, 25 and 50 seconds; none after AgentWorker.HubTimePerPass
        Assert.True(Store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out _)!.Events.Count > 0); // the rest wait
    }

    // ---------- the clock ----------

    [Fact]
    public async Task AClockSetBackOfflineGivesTheCountdown()
    {
        // Saved at 15:00 on the 16th, which is allowed; the PC's clock now says 2009, and there's no network.
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan(TrustedClock.Iso(Allowed)));
        SaveTimeState(Allowed);
        _time.Now = new DateTimeOffset(2009, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _network.IsAvailable = false;
        HubUnreachable();

        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _time.Advance(AgentWorker.FreshPlanWait);
        await worker.StepAsync(CancellationToken.None);

        Assert.Equal(1, Countdowns);
        var waiting = Store.Load(StateStore.EventsFile, AgentJson.Default.EventFile, out _)!.Events;
        Assert.Equal(["clock_wrong", "power_on_outside", "shutdown_sent"], waiting.Select(e => e.Type));
        Assert.Equal("PC turned on, but its clock looked wrong", waiting[1].Message);
        Assert.True(Store.Load(StateStore.TimeFile, AgentJson.Default.TimeState, out _)!.SetBack); // a restart won't clear it
    }

    [Fact]
    public async Task AFlatClockBatteryWithANetworkWaitsForTheHubThenGivesTheCountdown()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan(TrustedClock.Iso(Allowed)));
        SaveTimeState(Allowed);
        _time.Now = new DateTimeOffset(2009, 1, 1, 0, 0, 0, TimeSpan.Zero);
        HubUnreachable();
        var worker = Worker();

        await RunFor(worker, AgentWorker.WaitForHub - TimeSpan.FromSeconds(10));
        Assert.Equal(0, Countdowns);
        Assert.Contains("waiting up to 3 minutes for the hub's time", _log.All, StringComparison.Ordinal);

        await RunFor(worker, TimeSpan.FromSeconds(20));
        Assert.Equal(1, Countdowns);
    }

    [Fact]
    public async Task AFlatClockBatteryIsPutRightByTheHub()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        Store.SavePlan(Plan(TrustedClock.Iso(Allowed)));
        SaveTimeState(Allowed);
        _time.Now = new DateTimeOffset(2009, 1, 1, 0, 0, 0, TimeSpan.Zero);
        HubUnreachable();
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);

        // The hub answers within the wait: its time decides, and the PC is allowed.
        HubSends(() => Plan(TrustedClock.Iso(Allowed.AddMinutes(1))));
        await RunFor(worker, AgentWorker.WaitForHub);

        Assert.Empty(_power.Shutdowns);
        Assert.Equal(["clock_wrong", "power_on"], EventTypes);
        Assert.Contains("its time is trusted again", _log.All, StringComparison.Ordinal);
        Assert.False(Store.Load(StateStore.TimeFile, AgentJson.Default.TimeState, out _)!.SetBack);
    }

    // ---------- the folder and its files while running ----------

    [Fact]
    public async Task DeletedFilesAreWrittenBackOnTheirOwnTimerEvenOffline()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        HubUnreachable(); // check-ins now back off, up to 4 minutes

        string[] files = [StateStore.PairingFile, StateStore.PlanFile, StateStore.TimeFile, StateStore.EventsFile, StateStore.ShownFile];
        foreach (var file in files)
        {
            Assert.True(File.Exists(_folder.File(file)), file);
            File.Delete(_folder.File(file));
        }

        var checks = _data.Verified;
        await RunFor(worker, AgentWorker.VerifyEvery + TimeSpan.FromSeconds(2));

        Assert.True(_data.Verified > checks);
        Assert.All(files, file => Assert.True(File.Exists(_folder.File(file)), file));
        Assert.Equal(StateStoreTests.SamplePairing(), Store.LoadPairing(out _));
        Assert.Equal(5, _log.Entries.Count(e => e.Message.Contains("written again from memory", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ALoosenedFolderIsReportedAndItsFilesWrittenBack()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        File.Delete(_folder.File(StateStore.PairingFile));
        _data.NextCheck = FolderState.Relocked;

        await RunFor(worker, AgentWorker.VerifyEvery + TimeSpan.FromSeconds(2));

        Assert.Contains("had been changed; they have been set back", _log.All, StringComparison.Ordinal);
        Assert.True(File.Exists(_folder.File(StateStore.PairingFile)));
    }

    [Fact]
    public async Task ARequestFoundWhileTheFolderIsLooseIsDeletedUnread()
    {
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        Request("pair");
        _data.NextCheck = FolderState.Relocked;

        await worker.StepAsync(CancellationToken.None);

        Assert.Empty(_hub.Calls);
        Assert.False(File.Exists(_folder.File(StateStore.RequestFile)));
        Assert.False(Result().Ok);
        Assert.Contains("deleted unread", _log.All, StringComparison.Ordinal);
    }

    // ---------- messages and the plan log ----------

    [Fact]
    public async Task AMessageIsShownOnceAndAcknowledgedEvenIfTheAckIsLost()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        _hub.AckStatus = HubStatus.Unreachable; // the first acknowledgement is lost
        var worker = Worker();
        await worker.StepAsync(CancellationToken.None);
        _hub.AckStatus = HubStatus.Ok;
        await RunFor(worker, TimeSpan.FromMinutes(2)); // more check-ins, each with the same command

        Assert.Single(_screen.Shown, m => m.Text == "Dinner in 10 minutes");
        Assert.All(_hub.Acks, a => Assert.Equal((1L, "shown"), a));
        Assert.True(_hub.Acks.Count >= 2);

        // A restart doesn't show it again either.
        var again = Worker();
        await again.StepAsync(CancellationToken.None);
        Assert.Single(_screen.Shown, m => m.Text == "Dinner in 10 minutes");
    }

    [Fact]
    public async Task AMessageWithNobodyAtTheScreenIsAcknowledgedAsNotShown()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        _screen.Result = MessageResult.NobodyThere;
        await Worker().StepAsync(CancellationToken.None);
        Assert.Equal([(1L, "not_shown")], _hub.Acks);
    }

    [Fact]
    public async Task ExpiredAndUnknownCommandsAreIgnored()
    {
        _time.Now = Start.AddHours(1); // the sample message expired at 17:30
        Store.SavePairing(StateStoreTests.SamplePairing());
        HubSends(() => PlanWith(TrustedClock.Iso(_time.Now), p => p["commands"]!.AsArray().Add(new JsonObject
        {
            ["id"] = 2,
            ["type"] = "a_future_command",
            ["expires_at"] = "2026-12-15T19:00:00Z",
        })));
        var worker = Worker();
        await RunFor(worker, TimeSpan.FromMinutes(2));
        Assert.Empty(_hub.Acks);
        Assert.DoesNotContain(_screen.Shown, m => m.Text == "Dinner in 10 minutes");
        Assert.Single(_log.Entries, e => e.Message.Contains("a_future_command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePlanIsLoggedOnlyWhenItReallyChanges()
    {
        Store.SavePairing(StateStoreTests.SamplePairing());
        var warnings = new JsonArray(15, 5, 1);
        HubSends(() => PlanWith(TrustedClock.Iso(_time.Now), p => p["warnings"] = warnings.DeepClone()));
        var worker = Worker();
        await RunFor(worker, TimeSpan.FromMinutes(3));
        Assert.Single(_log.Entries, e => e.Message.StartsWith("Got a plan from the hub", StringComparison.Ordinal));
        Assert.DoesNotContain("The plan changed", _log.All, StringComparison.Ordinal);

        warnings = new JsonArray(10, 1);
        await RunFor(worker, TimeSpan.FromMinutes(1));
        Assert.Single(_log.Entries, e => e.Message == "The plan changed: the warnings");
    }

    // ---------- fakes ----------

    private sealed class FakeFolder(string path) : IDataFolder
    {
        public string Path { get; } = path;
        public string? Problem { get; set; }
        public int Attempts { get; private set; }

        /// <summary>What the next <see cref="Verify"/> finds; after it the folder is locked again.</summary>
        public FolderState NextCheck { get; set; } = FolderState.Locked;

        public int Verified { get; private set; }

        public LockdownResult Secure()
        {
            Attempts++;
            return Problem is null ? new LockdownResult(true, true, 0, null) : LockdownResult.Failed(Problem);
        }

        public FolderCheck Verify()
        {
            Verified++;
            var state = NextCheck;
            NextCheck = FolderState.Locked;
            return new FolderCheck(state, state == FolderState.Locked ? null : "changed by a test");
        }

        public void Empty()
        {
            foreach (var file in Directory.GetFiles(Path))
            {
                File.Delete(file);
            }
        }
    }

    private sealed class FakeHub : IHubApi
    {
        public List<string> Calls { get; } = [];
        public List<string> CodesSeen { get; } = [];
        public List<string> PinsSeen { get; } = [];
        public List<CheckinBody> Bodies { get; } = [];
        public Func<HubAddress, string, PairReply> OnPair { get; set; } = (_, _) => new PairReply(HubStatus.Unreachable, "no network");
        public Func<HubAddress, string, string, CheckinReply> OnCheckin { get; set; } = (_, _, _) => new CheckinReply(HubStatus.Ok, null, Plan());

        public Task<PairReply> PairAsync(HubAddress hub, string code, CancellationToken cancellationToken)
        {
            Calls.Add($"pair {hub}");
            CodesSeen.Add(code);
            return Task.FromResult(OnPair(hub, code));
        }

        public Task<CheckinReply> CheckinAsync(
            HubAddress hub, string pin, string token, CheckinBody body, CancellationToken cancellationToken)
        {
            Calls.Add($"checkin {hub}");
            PinsSeen.Add(pin);
            Bodies.Add(body);
            return Task.FromResult(OnCheckin(hub, pin, token));
        }

        /// <summary>Every event the hub stored, in order.</summary>
        public List<AgentEvent> Events { get; } = [];

        public int EventCalls { get; private set; }

        public Func<IReadOnlyList<AgentEvent>, EventsReply>? OnEvents { get; set; }

        public List<(long Id, string Result)> Acks { get; } = [];

        public HubStatus AckStatus { get; set; } = HubStatus.Ok;

        public Task<EventsReply> SendEventsAsync(
            HubAddress hub, string pin, string token, IReadOnlyList<AgentEvent> events, CancellationToken cancellationToken)
        {
            EventCalls++;
            if (OnEvents is not null)
            {
                return Task.FromResult(OnEvents(events));
            }

            var results = new List<EventResult>();
            foreach (var e in events)
            {
                var known = Events.Any(x => x.Id == e.Id);
                if (!known)
                {
                    Events.Add(e);
                }

                results.Add(new EventResult { Id = e.Id, Status = known ? "duplicate" : "stored" });
            }

            return Task.FromResult(new EventsReply(HubStatus.Ok, null, results));
        }

        public Task<HubStatus> AckAsync(
            HubAddress hub, string pin, string token, long commandId, string result, CancellationToken cancellationToken)
        {
            Acks.Add((commandId, result));
            return Task.FromResult(AckStatus);
        }
    }
}
