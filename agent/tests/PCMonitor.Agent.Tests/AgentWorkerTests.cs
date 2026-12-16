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
    private readonly WakeSignal _wake = new();
    private readonly FileLog _fileLog;

    public AgentWorkerTests()
    {
        _data = new FakeFolder(_folder.Path);
        _fileLog = new FileLog(_time);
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

    private AgentWorker Worker() => new(_log, _data, _hub, _fileLog, _wake, _time, new Backoff(new FixedRandom(0.5)));

    private StateStore Store => new(_folder.Path);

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
        Assert.Equal([15, 30, 60, 120, 240, 240], gaps.Take(6));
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

    // ---------- fakes ----------

    private sealed class FakeFolder(string path) : IDataFolder
    {
        public string Path { get; } = path;
        public string? Problem { get; set; }
        public int Attempts { get; private set; }

        public LockdownResult Secure()
        {
            Attempts++;
            return Problem is null ? new LockdownResult(true, true, 0, null) : LockdownResult.Failed(Problem);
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
    }
}
