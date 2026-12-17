using System.Globalization;
using System.Text.RegularExpressions;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>Everything the main loop works with, apart from what the host provides.</summary>
internal sealed record AgentParts(IPower Power, IMessenger Messenger, INetworkStatus Network, LoopWatchdog? Watchdog = null);

/// <summary>
/// The agent's one main loop. It locks the data folder down and loads what it saved. Then it pairs when an
/// administrator asks, checks in with the hub about every 30 seconds (saving each good plan, showing messages, sending
/// events), and enforces the allowed hours from the saved plan, online or not (docs/decisions/0004). One loop means
/// nothing it saves is ever written by two things at once.
/// <para>Its own timing uses a counter that changing the PC's clock doesn't affect (<see cref="AgentTime"/>), and the
/// rules use the trusted time (<see cref="TrustedClock"/>), never the PC's clock.</para>
/// </summary>
internal sealed partial class AgentWorker : BackgroundService
{
    /// <summary>How often to look for a request from an administrator, and to enforce.</summary>
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How often the agent checks in while a countdown runs or a deadline is under <see cref="ShutdownSoon"/> away, so
    /// an Unblock or extra time reaches it before the shutdown (every 30 seconds was found too slow on the test laptop).
    /// </summary>
    public static readonly TimeSpan CheckInWhenShutdownSoon = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ShutdownSoon = TimeSpan.FromMinutes(1);

    /// <summary>How soon to try again if the data folder couldn't be locked down.</summary>
    public static readonly TimeSpan LockdownRetry = TimeSpan.FromMinutes(3);

    /// <summary>After this long without reaching the hub, it goes in the event log.</summary>
    public static readonly TimeSpan LongOutage = TimeSpan.FromMinutes(15);

    /// <summary>How often a problem that keeps happening goes in the event log again.</summary>
    public static readonly TimeSpan RepeatProblemEvery = TimeSpan.FromHours(1);

    /// <summary>How often the data folder's lockdown is checked and missing files written back, online or not.</summary>
    public static readonly TimeSpan VerifyEvery = TimeSpan.FromSeconds(30);

    /// <summary>How often the trusted time is saved.</summary>
    public static readonly TimeSpan SaveTimeEvery = TimeSpan.FromMinutes(1);

    /// <summary>A service start after Windows has been up this long is a restart of the agent, not the PC switching on.</summary>
    public static readonly TimeSpan RestartedAfter = TimeSpan.FromMinutes(5);

    /// <summary>
    /// With the clock set back but the network up, how long to wait for the hub before the countdown, so that a PC
    /// with a flat clock battery isn't shut down at every start before its first check-in.
    /// </summary>
    public static readonly TimeSpan WaitForHub = TimeSpan.FromMinutes(3);

    /// <summary>
    /// At switch-on or waking, how long to wait for the hub before acting on the saved plan, which may be out of date
    /// (an Unblock while the PC was off): so the child isn't shown a countdown and then "cancelled".
    /// </summary>
    public static readonly TimeSpan FreshPlanWait = TimeSpan.FromSeconds(10);

    /// <summary>While a screen-on is being checked against Windows' log, the loop runs this often.</summary>
    public static readonly TimeSpan DecidingPoll = TimeSpan.FromSeconds(1);

    /// <summary>While waiting for the hub's answer, a failed check-in is tried again this soon.</summary>
    public static readonly TimeSpan FreshPlanRetry = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The hub hasn't answered for this long while the PC was awake: it is known to be offline, and nothing waits for it.
    /// </summary>
    public static readonly TimeSpan KnownOfflineAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// After this long in one pass, no new call to the hub is started (more events, acknowledgements): they wait for the
    /// next pass. With each call limited to 20 seconds, a pass stays well inside the watchdog's limit.
    /// </summary>
    public static readonly TimeSpan HubTimePerPass = TimeSpan.FromSeconds(60);

    /// <summary>At most this many batches of events go to the hub after one check-in.</summary>
    public const int MaxBatchesPerCheckin = 10;

    private readonly ILogger<AgentWorker> _logger;
    private readonly IDataFolder _folder;
    private readonly IHubApi _hub;
    private readonly FileLog _fileLog;
    private readonly WakeSignal _wake;
    private readonly TimeProvider _time;
    private readonly Backoff _backoff;
    private readonly AgentParts _parts;
    private readonly FileTrust? _trust;
    private readonly TrustedClock _clock;
    private readonly Enforcer _enforcer;
    private readonly HashSet<string> _unknownCommands = [];

    private StateStore? _store;
    private Pairing? _pairing;
    private SavedPlan? _plan;
    private AllowedTimes? _times;
    private TimeState? _timeState;
    private EventQueue? _events;
    private ShownCommands? _shown;

    // The loop's own timing, on the counter (AgentTime), never the PC's clock.
    private TimeSpan _nextLockdown;
    private TimeSpan _lockdownLogged;
    private TimeSpan _nextCheckin;
    private TimeSpan _hubTimeUntil;
    private TimeSpan _nextVerify;
    private TimeSpan _nextTimeSave;
    private TimeSpan? _verifyLogged;
    private TimeSpan? _unreachableSince;
    private TimeSpan? _waitForHubUntil;
    private TimeSpan? _freshPlanUntil;
    private TimeSpan? _failingSince;
    private TimeSpan _lastCheckin = TimeSpan.MinValue;

    private bool _lockdownFailed;
    private bool _longOutageLogged;
    private bool _wrongKeyLogged;
    private bool _refused;
    private bool _badPlanLogged;
    private bool _saveFailedLogged;
    private bool _timeSaveFailedLogged;
    private bool _noPlanLogged;
    private bool _zoneLogged;
    private bool _announce;
    private bool _powerOnPending;
    private bool _powerOnResumed;
    private string? _lastUnexpected;

    public AgentWorker(
        ILogger<AgentWorker> logger,
        IDataFolder folder,
        IHubApi hub,
        FileLog fileLog,
        WakeSignal wake,
        TimeProvider time,
        Backoff backoff,
        AgentParts parts,
        FileTrust? trust = null)
    {
        _logger = logger;
        _folder = folder;
        _hub = hub;
        _fileLog = fileLog;
        _wake = wake;
        _time = time;
        _backoff = backoff;
        _parts = parts;
        _trust = trust;
        _clock = new TrustedClock(time);
        _enforcer = new Enforcer(parts.Power, parts.Messenger, Report, logger);
    }

    /// <summary>Whether the data folder is locked down and in use.</summary>
    internal bool Ready => _store is not null;

    internal Pairing? CurrentPairing => _pairing;

    internal TrustedClock Clock => _clock;

    internal EventQueue? Events => _events;

    /// <summary>The counter: time since Windows started (sleep included), which setting the clock doesn't change.</summary>
    private TimeSpan Up => _time.GetElapsedTime(0);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, AgentInfo.Version, BootMode());
        var watchdog = _parts.Watchdog;
        watchdog?.Expect(TimeSpan.Zero);
        watchdog?.Start();
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
            watchdog?.Expect(TimeSpan.Zero);
            try
            {
                wait = await StepAsync(stoppingToken).ConfigureAwait(false);
                _lastUnexpected = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The service must keep running whatever goes wrong: stopping would switch it off.
            catch (Exception e)
#pragma warning restore CA1031
            {
                var what = $"{e.GetType().Name}: {e.Message}";
                if (what != _lastUnexpected)
                {
                    LogUnexpected(_logger, e.GetType().Name, e.Message);
                    _lastUnexpected = what;
                }

                wait = PollEvery;
            }

            watchdog?.Expect(wait);
            try
            {
                await _wake.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        watchdog?.Stop();
        LogStopping(_logger);
    }

    /// <summary>At a service stop (a full shutdown or restart, or an upgrade), the trusted time is saved.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        if (_store is not null)
        {
            SaveTime();
        }
    }

    /// <summary>One pass of the loop. Returns how long to wait before the next one, unless woken sooner.</summary>
    internal async Task<TimeSpan> StepAsync(CancellationToken cancellationToken)
    {
        var up = Up;
        _hubTimeUntil = up + HubTimePerPass;
        if (_store is null)
        {
            if (up < _nextLockdown)
            {
                return _nextLockdown - up;
            }

            if (!TryOpenStore(up))
            {
                _nextLockdown = up + LockdownRetry;
                return LockdownRetry;
            }
        }

        NoticeWake();

        if (Up >= _nextVerify)
        {
            VerifyFolder();
            _nextVerify = Up + VerifyEvery;
        }

        await HandleRequestAsync(cancellationToken).ConfigureAwait(false);

        var checkedIn = false;
        if (_pairing is not null && Up >= _nextCheckin)
        {
            checkedIn = await CheckInAsync(cancellationToken).ConfigureAwait(false);
        }

        // A wake during the check-in (the network comes back as the screen comes on) is taken before its plan is acted
        // on: otherwise a Block it brings starts a countdown first, and the wake carries on with it unreported.
        NoticeWake();

        if (_clock.Watch() is { } clockReport)
        {
            ReportClock(clockReport);
        }

        _enforcer.CanAskHub = _pairing is not null && !_refused && !KnownOffline;
        Enforce();
        CheckInSoonerIfShuttingDown();
        CheckInSoonerIfWaitingForHub();

        if (checkedIn)
        {
            await SendEventsAsync(cancellationToken).ConfigureAwait(false);
        }

        if (Up >= _nextTimeSave)
        {
            SaveTime();
        }

        var untilCheckin = _nextCheckin - Up;
        if (_wake.Deciding)
        {
            return DecidingPoll; // Windows' log is looked at again soon
        }

        return _pairing is null || untilCheckin > PollEvery ? PollEvery
            : untilCheckin < TimeSpan.Zero ? TimeSpan.Zero
            : untilCheckin;
    }

    // ---------- the data folder ----------

    /// <summary>
    /// Locks the folder down, then loads what was saved. If the lockdown fails, nothing in the folder is read or written
    /// and the service keeps running: exiting would use up its restarts and leave it off, a silent switch-off.
    /// </summary>
    private bool TryOpenStore(TimeSpan up)
    {
        var result = _folder.Secure();
        if (!result.Ok)
        {
            if (!_lockdownFailed || up - _lockdownLogged >= RepeatProblemEvery)
            {
                LogLockdownFailed(_logger, _folder.Path, result.Problem ?? "unknown", (int)LockdownRetry.TotalMinutes);
                _lockdownLogged = up;
            }

            _lockdownFailed = true;
            return false;
        }

        var store = new StateStore(_folder.Path, _trust);
        store.RemoveLeftovers();
        _fileLog.Start(Path.Combine(_folder.Path, "logs"));
        if (_lockdownFailed)
        {
            LogLockdownRecovered(_logger, _folder.Path);
            _lockdownFailed = false;
        }

        if (result.Removed > 0)
        {
            LogFolderCleaned(_logger, _folder.Path, result.Removed);
        }
        else if (!result.WasTrusted)
        {
            LogFolderLocked(_logger, _folder.Path);
        }

        _pairing = store.LoadPairing(out var pairingProblem);
        LogProblem(pairingProblem);

        var plan = store.LoadPlan(out var planProblems);
        foreach (var problem in planProblems)
        {
            LogProblem(problem);
        }

        if (plan is not null && plan.File != StateStore.PlanFile)
        {
            LogUsingPreviousPlan(_logger, plan.File);
        }

        _timeState = store.Load(StateStore.TimeFile, AgentJson.Default.TimeState, out var timeProblem);
        LogProblem(timeProblem);
        _events = EventQueue.Load(store, _logger, out var eventsProblem);
        LogProblem(eventsProblem);
        _shown = ShownCommands.Load(store, out var shownProblem);
        LogProblem(shownProblem);

        LogLoaded(
            _logger,
            _pairing is null ? "not paired" : $"paired with the hub at {_pairing.Address} as PC {_pairing.AgentId}",
            plan is null ? "no saved plan" : $"a saved plan from {plan.Plan.HubTime} with {plan.Plan.Windows.Count} allowed times until {plan.Plan.Horizon}");
        _store = store;
        _plan = plan;
        var clockReport = _clock.Start(_timeState); // before anything uses the trusted time
        if (plan is not null)
        {
            UsePlan(plan.Plan);
        }

        if (clockReport is not null)
        {
            ReportClock(clockReport);
        }

        // The agent's own files are there from the start, so one that later goes missing was deleted.
        SaveTime();
        _events.Save();
        TrySave(() => _shown.Save());

        StartSession(resumed: false);
        _nextCheckin = Up;
        _nextVerify = Up + VerifyEvery;
        _announce = true;
        return true;
    }

    /// <summary>
    /// Checks the folder is still locked down, and sets it back if not, without deleting anything. If it has been
    /// replaced (by a link) or removed, it is locked down afresh. Either way, any file that is missing or breaks the
    /// owner rule is written back from memory: with loosened permissions a child could delete files, though they can't
    /// plant their own. Runs on its own timer, as check-ins wait up to 4 minutes when offline.
    /// </summary>
    private void VerifyFolder()
    {
        var check = _folder.Verify();
        switch (check.State)
        {
            case FolderState.Locked:
                break;
            case FolderState.Relocked:
                LogFolderRelocked(_logger, _folder.Path);
                break;
            case FolderState.Replaced:
                LogFolderReplaced(_logger, _folder.Path, check.Problem ?? "");
                var result = _folder.Secure();
                if (!result.Ok)
                {
                    LogVerifyFailed(_logger, _folder.Path, result.Problem ?? "unknown");
                    return;
                }

                break;
            default:
                if (_verifyLogged is not { } logged || Up - logged >= RepeatProblemEvery)
                {
                    LogVerifyFailed(_logger, _folder.Path, check.Problem ?? "unknown");
                    _verifyLogged = Up;
                }

                break;
        }

        WriteBack();
    }

    private void WriteBack()
    {
        var store = _store!;
        WriteBackIfMissing(StateStore.PairingFile, _pairing is { } pairing ? () => store.SavePairing(pairing) : null);
        WriteBackIfMissing(StateStore.PlanFile, _plan is { } plan ? () => store.WriteAtomic(StateStore.PlanFile, plan.Bytes) : null);
        WriteBackIfMissing(StateStore.TimeFile, SaveTime);
        WriteBackIfMissing(StateStore.EventsFile, _events!.Save);
        WriteBackIfMissing(StateStore.ShownFile, _shown!.Save);
    }

    private void WriteBackIfMissing(string name, Action? save)
    {
        if (save is null || _store!.IsTrusted(name))
        {
            return;
        }

        if (TrySave(save))
        {
            LogWroteBack(_logger, name);
        }
    }

    private bool TrySave(Action save)
    {
        try
        {
            save();
            return true;
        }
        catch (IOException e)
        {
            LogSaveFailed(_logger, e.Message);
            return false;
        }
    }

    // ---------- requests from an administrator ----------

    private async Task HandleRequestAsync(CancellationToken cancellationToken)
    {
        var store = _store!;
        if (!store.HasRequest())
        {
            return;
        }

        // A child who opened the folder before it was locked can keep a handle that lets them loosen its permissions
        // and write a request. So the lockdown is checked again, on a handle, before anything is done with one.
        var check = _folder.Verify();
        if (check.State != FolderState.Locked)
        {
            store.DiscardRequest();
            LogRequestOnLooseFolder(_logger, check.Problem is { } why ? $"{check.State}: {why}" : check.State.ToString());
            if (check.State == FolderState.Replaced)
            {
                VerifyFolder();
            }
            else
            {
                WriteBack();
            }

            TrySave(() => store.WriteResult(Failed("", "The data folder's permissions had been changed, so the request wasn't used. They have been set back: run pair.ps1 again.")));
            return;
        }

        var request = store.TakeRequest(out var problem);
        if (request is null)
        {
            if (problem is not null)
            {
                LogBadRequest(_logger, problem);
                store.WriteResult(new PairResult { Id = "", Ok = false, Message = $"The request couldn't be used: {problem}." });
            }

            return;
        }

        var address = new HubAddress(request.Host, request.Port);
        PairResult result;
        if (!RequestIdPattern().IsMatch(request.Id))
        {
            result = Failed("", "The request has no valid id.");
        }
        else if (!address.IsValid)
        {
            result = Failed(request.Id, "The hub's address or port isn't valid.");
        }
        else
        {
            LogRequest(_logger, request.Action == "address" ? "change the hub's address to" : "pair with the hub at", address);
            try
            {
                result = request.Action switch
                {
                    "pair" => await PairAsync(request.Id, address, request.Code, cancellationToken).ConfigureAwait(false),
                    "address" => await ChangeAddressAsync(request.Id, address, cancellationToken).ConfigureAwait(false),
                    _ => Failed(request.Id, "Unknown request: use pair or address."),
                };
            }
            catch (IOException e)
            {
                result = Failed(request.Id, $"The agent couldn't save it ({e.Message}). Nothing was changed.");
            }
        }

        if (!result.Ok)
        {
            LogRequestFailed(_logger, request.Action, result.Message);
        }

        store.WriteResult(result);
    }

    private async Task<PairResult> PairAsync(string id, HubAddress address, string? code, CancellationToken cancellationToken)
    {
        if (code is null || !CodePattern().IsMatch(code))
        {
            return Failed(id, "The code must be the 6 digits shown in Settings, under Paired PC.");
        }

        var reply = await _hub.PairAsync(address, code, cancellationToken).ConfigureAwait(false);
        if (reply is { Status: HubStatus.Ok, Pin: { } pin, Token: { } token })
        {
            var pairing = new Pairing { Host = address.Host, Port = address.Port, Pin = pin, AgentId = reply.AgentId, Token = token };
            // The old pairing and plan are kept until this point, so a failed pairing changes nothing.
            _store!.SavePairing(pairing);
            _pairing = pairing;
            ResetConnectionState();
            var fingerprint = Pin.Display(pin);
            LogPaired(_logger, address, reply.AgentId, fingerprint);
            return new PairResult
            {
                Id = id,
                Ok = true,
                Message = $"Paired with the hub at {address} as PC {reply.AgentId}. Check that the hub's key below matches the one in Settings, under Paired PC.",
                Fingerprint = fingerprint,
            };
        }

        return Failed(id, reply.Status switch
        {
            HubStatus.Unauthorized => "Wrong or expired code. Make a new code in Settings, under Paired PC, and try again.",
            HubStatus.Conflict => "This hub already has a paired PC. Unpair the old PC in Settings first.",
            HubStatus.TooManyTries => "Too many wrong codes. Wait an hour, then make a new code in Settings and try again.",
            HubStatus.Unreachable => $"Couldn't reach a hub at {address} ({reply.Why}). Check the address and the agent port (8443 unless it was changed).",
            _ => $"The hub's answer wasn't understood ({reply.Why}). Nothing was changed.",
        });
    }

    /// <summary>
    /// Changes only where the hub is, for example when its IP address has changed. No new pairing is needed, because the
    /// pin, not the address, identifies the hub; so the new address is saved only if the hub there has the pinned key.
    /// </summary>
    private async Task<PairResult> ChangeAddressAsync(string id, HubAddress address, CancellationToken cancellationToken)
    {
        if (_pairing is not { } current)
        {
            return Failed(id, "This PC isn't paired yet. Pair it with a code first.");
        }

        var reply = await _hub.CheckinAsync(address, current.Pin, current.Token, Body(), cancellationToken).ConfigureAwait(false);
        switch (reply.Status)
        {
            case HubStatus.Ok or HubStatus.Unauthorized:
                var moved = current with { Host = address.Host, Port = address.Port };
                _store!.SavePairing(moved);
                _pairing = moved;
                ResetConnectionState();
                LogAddressChanged(_logger, current.Address, address);
                HandleCheckin(address, reply);
                return new PairResult
                {
                    Id = id,
                    Ok = true,
                    Message = reply.Status == HubStatus.Ok
                        ? $"The hub's address is now {address}."
                        : $"The hub's address is now {address}, but the hub no longer accepts this PC. Pair it again with a new code.",
                };
            case HubStatus.WrongKey:
                return Failed(id, $"The hub at {address} has a different key, so it isn't the hub this PC is paired with. The address wasn't changed.");
            case HubStatus.Unreachable:
                return Failed(id, $"Couldn't reach the hub at {address} ({reply.Why}). The address wasn't changed.");
            default:
                return Failed(id, $"The answer from {address} wasn't understood ({reply.Why}). The address wasn't changed.");
        }
    }

    private static PairResult Failed(string id, string message) => new() { Id = id, Ok = false, Message = message };

    /// <summary>After pairing or a new address: check in at once, and forget the old connection's problems.</summary>
    private void ResetConnectionState()
    {
        _backoff.Reset();
        _nextCheckin = Up;
        _refused = false;
        _unreachableSince = null;
        _longOutageLogged = false;
        _wrongKeyLogged = false;
        _announce = true;
    }

    // ---------- checking in ----------

    /// <summary>Checks in. Returns true if the hub answered with a plan (good or not).</summary>
    private async Task<bool> CheckInAsync(CancellationToken cancellationToken)
    {
        var pairing = _pairing!;
        _lastCheckin = Up;
        var reply = await _hub.CheckinAsync(pairing.Address, pairing.Pin, pairing.Token, Body(), cancellationToken)
            .ConfigureAwait(false);
        if (HandleCheckin(pairing.Address, reply) is { } plan)
        {
            await RunCommandsAsync(plan, pairing, cancellationToken).ConfigureAwait(false);
        }

        return reply.Status == HubStatus.Ok;
    }

    /// <summary>The PC's own clock goes to the hub as it is: the hub records it, and flags a wrong one.</summary>
    private CheckinBody Body() => new(AgentInfo.Version, TrustedClock.Iso(_time.GetUtcNow()));

    /// <summary>Handles the hub's answer. Returns the plan, if it sent a good one.</summary>
    private Plan? HandleCheckin(HubAddress address, CheckinReply reply)
    {
        var up = Up;
        switch (reply.Status)
        {
            case HubStatus.Ok:
                if (_refused)
                {
                    LogAcceptedAgain(_logger);
                }
                else if (_unreachableSince is { } since && _longOutageLogged)
                {
                    LogReachedAgain(_logger, address, (int)(up - since).TotalMinutes);
                }
                else if (_announce)
                {
                    LogCheckedIn(_logger, address);
                }

                _refused = false;
                _unreachableSince = null;
                _failingSince = null;
                _freshPlanUntil = null;
                _longOutageLogged = false;
                _wrongKeyLogged = false;
                _announce = false;
                _nextCheckin = up + _backoff.AfterSuccess();
                var taken = TakePlan(reply.Plan ?? []);
                _enforcer.HubAnsweredAt = _clock.Now; // after its hub_time
                return taken;

            case HubStatus.Unauthorized:
                if (!_refused)
                {
                    // Nothing is deleted: the saved plan stays in force, and only a new pairing replaces it.
                    LogRefused(_logger, address);
                    _refused = true;
                }

                _unreachableSince = null;
                _failingSince = null;
                _freshPlanUntil = null; // no answer is coming
                _longOutageLogged = false;
                _nextCheckin = up + _backoff.AfterRefused();
                return null;

            default:
                _unreachableSince ??= up;
                _failingSince ??= up;
                var wait = WaitingForHub ? FreshPlanRetry : _backoff.AfterFailure(); // a short wait doesn't grow the backoff
                _nextCheckin = up + wait;
                LogCheckinFailed(_logger, address, reply.Status, reply.Why ?? "", (int)wait.TotalSeconds);
                if (reply.Status == HubStatus.WrongKey && !_wrongKeyLogged)
                {
                    LogWrongKey(_logger, address);
                    _wrongKeyLogged = true;
                }

                if (!_longOutageLogged && up - _unreachableSince.Value >= LongOutage)
                {
                    LogLongOutage(_logger, address, (int)(up - _unreachableSince.Value).TotalMinutes, reply.Why ?? reply.Status.ToString());
                    _longOutageLogged = true;
                }

                return null;
        }
    }

    /// <summary>
    /// Uses a plan from the hub if it passes the check: its <c>hub_time</c> resets the trusted time, and it is saved
    /// exactly as received. A plan that fails is logged once, and the saved one kept.
    /// </summary>
    private Plan? TakePlan(byte[] bytes)
    {
        var check = PlanCheck.Validate(bytes);
        if (check.Plan is not { } plan)
        {
            if (!_badPlanLogged)
            {
                LogBadPlan(_logger, check.Problem ?? "unknown");
                _badPlanLogged = true;
            }

            return null;
        }

        _badPlanLogged = false;
        if (PlanCheck.TryUtc(plan.HubTime, out var hubTime))
        {
            var wasSetBack = _clock.SetBack;
            if (_clock.FromHub(hubTime) is { } clockReport)
            {
                ReportClock(clockReport);
            }

            _waitForHubUntil = null;
            if (wasSetBack)
            {
                LogClockTrustedAgain(_logger);
                SaveTime();
            }
        }

        var old = _plan;
        try
        {
            _store!.SavePlan(bytes);
            _saveFailedLogged = false;
        }
        catch (IOException e)
        {
            if (!_saveFailedLogged)
            {
                LogSaveFailed(_logger, e.Message);
                _saveFailedLogged = true;
            }
        }

        // Used even if it couldn't be saved: it passed the check.
        _plan = new SavedPlan(plan, bytes, StateStore.PlanFile);
        UsePlan(plan);
        if (old is null)
        {
            LogFirstPlan(_logger, plan.Windows.Count, plan.Horizon);
        }
        else if (PlanChanges.Describe(old.Plan, plan) is { } what)
        {
            LogPlanChanged(_logger, what);
        }

        return plan;
    }

    /// <summary>
    /// Reads the plan's backup in the hub's time zone. If Windows can't find it (perhaps in Safe Mode), a fixed offset
    /// is used: the zone's offset at the horizon, saved whenever it could be found. It only matters after the horizon.
    /// </summary>
    private void UsePlan(Plan plan)
    {
        var name = plan.Backup.TimeZone;
        var zone = BackupZone.Find(name);
        if (zone is not null)
        {
            var horizon = PlanCheck.TryUtc(plan.Horizon, out var h) ? h : _clock.Now;
            var minutes = (int)zone.OffsetAt(horizon).TotalMinutes;
            var state = _timeState ?? _clock.Save(null);
            if (state.ZoneName != name || state.ZoneOffsetMinutes != minutes)
            {
                _timeState = state with { ZoneName = name, ZoneOffsetMinutes = minutes };
                _nextTimeSave = Up;
            }

            _zoneLogged = false;
        }
        else
        {
            var saved = _timeState is { ZoneName: var savedName, ZoneOffsetMinutes: { } m } && savedName == name ? m : (int?)null;
            var known = saved is not null;
            var offset = TimeSpan.FromMinutes(saved ?? 0);
            zone = BackupZone.Fixed(name, offset);
            if (!_zoneLogged)
            {
                LogNoZone(_logger, name, known ? $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration():hh\\:mm}, saved when it was last found" : "UTC, as it has never been found");
                _zoneLogged = true;
            }
        }

        _times = new AllowedTimes(plan, zone);
    }

    // ---------- messages from the hub ----------

    /// <summary>
    /// Shows each message once, to whoever is at the screen, then acknowledges it. Which were shown is saved before the
    /// acknowledgement, so a lost one is sent again without showing the message twice.
    /// </summary>
    private async Task RunCommandsAsync(Plan plan, Pairing pairing, CancellationToken cancellationToken)
    {
        var shown = _shown!;
        var now = _clock.Now;
        TrySave(() => shown.Forget(now));
        foreach (var command in plan.Commands)
        {
            if (!PlanCheck.TryUtc(command.ExpiresAt, out var expires) || expires <= now)
            {
                continue;
            }

            if (command.Type != "message")
            {
                if (_unknownCommands.Add(command.Type))
                {
                    LogUnknownCommand(_logger, command.Type);
                }

                continue;
            }

            var result = shown.ResultFor(command.Id);
            if (result is null)
            {
                var text = command.Text ?? "";
                var outcome = text.Length == 0 ? MessageResult.NobodyThere : _parts.Messenger.Show(text, Enforcer.MessageTimeout);
                if (outcome == MessageResult.Failed)
                {
                    continue; // tried again at the next check-in
                }

                result = outcome == MessageResult.Shown ? "shown" : "not_shown";
                TrySave(() => shown.Add(command.Id, result, command.ExpiresAt));
                LogMessage(_logger, command.Id, result == "shown" ? "shown" : "not shown: nobody is signed in at the screen");
            }

            if (Up >= _hubTimeUntil)
            {
                return; // acknowledged at the next check-in: the hub sends it again until then
            }

            var status = await _hub.AckAsync(pairing.Address, pairing.Pin, pairing.Token, command.Id, result, cancellationToken)
                .ConfigureAwait(false);
            if (status is not (HubStatus.Ok or HubStatus.NotFound))
            {
                LogAckFailed(_logger, command.Id, status);
                return; // the hub sends it again until it is acknowledged
            }
        }
    }

    // ---------- events ----------

    private void Report(string type, string message)
    {
        _events?.Add(type, _clock.Now, message);
        LogEvent(_logger, type, message);
    }

    private void ReportClock(ClockReport report)
    {
        Report("clock_wrong", report.Message);
        _nextTimeSave = Up;
    }

    /// <summary>Sends what is waiting, in batches, after a check-in. A failure keeps them for next time.</summary>
    private async Task SendEventsAsync(CancellationToken cancellationToken)
    {
        if (_pairing is not { } pairing || _events is not { } events)
        {
            return;
        }

        for (var i = 0; i < MaxBatchesPerCheckin && events.Count > 0 && Up < _hubTimeUntil; i++)
        {
            var batch = events.NextBatch();
            var reply = await _hub.SendEventsAsync(pairing.Address, pairing.Pin, pairing.Token, batch, cancellationToken)
                .ConfigureAwait(false);
            if (reply is not { Status: HubStatus.Ok, Results: { } results })
            {
                LogEventsFailed(_logger, reply.Status, reply.Why ?? "", events.Count);
                return;
            }

            foreach (var rejected in results.Where(r => r.Status == "rejected"))
            {
                LogEventRejected(_logger, batch.FirstOrDefault(e => e.Id == rejected.Id)?.Type ?? "?");
            }

            if (events.Settle(results) == 0)
            {
                return; // the hub answered for none of them: try again next time rather than loop
            }
        }
    }

    // ---------- enforcement ----------

    /// <summary>
    /// A new enforcement session: the PC was switched on or woke up, or the agent started. A start long after Windows
    /// did is the agent restarting (an upgrade, or recovery from a crash), not the PC being switched on, so no power-on
    /// is reported; enforcement carries on as normal.
    /// </summary>
    private void StartSession(bool resumed)
    {
        _enforcer.NewSession();
        if (!resumed && Up >= RestartedAfter)
        {
            LogRestarted(_logger, (int)Up.TotalMinutes);
            _powerOnPending = false;
        }
        else
        {
            _powerOnPending = true;
            _powerOnResumed = resumed;

            // The saved plan may be out of date: ask the hub first, briefly, unless it is known to be offline.
            _freshPlanUntil = null;
            if (_pairing is not null && !_refused && !KnownOffline)
            {
                _freshPlanUntil = Up + FreshPlanWait;
                _nextCheckin = Up;
            }
        }

        // A clock set back, with nothing else wrong, may just be a flat clock battery: give the hub a moment to answer.
        _waitForHubUntil = null;
        if (_clock.SetBack && _times is not null && _parts.Network.IsAvailable && _times.At(_clock.Now).Allowed)
        {
            _waitForHubUntil = Up + WaitForHub;
            LogWaitingForHub(_logger, (int)WaitForHub.TotalMinutes);
        }
    }

    private void NoticeWake()
    {
        if (_wake.TakeResumed())
        {
            OnResume();
        }

        if (_wake.Take() is { } woke)
        {
            _backoff.Reset();
            var at = Up + woke.Delay;
            if (at < _nextCheckin)
            {
                _nextCheckin = at;
            }

            _announce |= woke.Reason == "resume";
            LogWoken(_logger, woke.Reason);
        }
    }

    /// <summary>Switch-on, waking or a box for someone who just arrived is waiting briefly for the hub's answer.</summary>
    private bool WaitingForHub => (_freshPlanUntil is { } until && Up < until) || _enforcer.WaitingForHub;

    /// <summary>The hub hasn't answered for a minute or more while the PC was awake (failures while asleep don't count).</summary>
    private bool KnownOffline => _failingSince is { } since && Up - since >= KnownOfflineAfter;

    private void OnResume()
    {
        _failingSince = null; // Modern Standby often has no network: that says nothing about now
        if (_clock.Resume() is { } clockReport)
        {
            ReportClock(clockReport);
        }

        // With Modern Standby, Windows says "resumed" a few seconds after the PC goes into standby, and may say it more
        // than once. A countdown under way carries on, so sleeping can't start it again or report another power-on;
        // if it ran out meanwhile, the shutdown is sent now.
        if (_enforcer.CountingDown)
        {
            LogResumedInCountdown(_logger);
            _enforcer.WokeDuringCountdown();
        }
        else
        {
            StartSession(resumed: true);
        }

        SaveTime();
    }

    /// <summary>
    /// Also after a failed check-in: one failure mustn't leave an Unblock waiting until after the shutdown. Offline,
    /// that is a dozen tries in the last minute, then the usual growing waits.
    /// </summary>
    private void CheckInSoonerIfShuttingDown()
    {
        if (_pairing is not null && !_refused
            && _enforcer.ShutdownWithin(_clock.Now, ShutdownSoon) && _nextCheckin > Up + CheckInWhenShutdownSoon)
        {
            _nextCheckin = Up + CheckInWhenShutdownSoon;
        }
    }

    /// <summary>While a box or the switch-on waits for the hub's answer, a failed check-in is tried again every 2 seconds.</summary>
    private void CheckInSoonerIfWaitingForHub()
    {
        if (_pairing is null || _refused || !WaitingForHub)
        {
            return;
        }

        var soon = _lastCheckin + FreshPlanRetry > Up ? _lastCheckin + FreshPlanRetry : Up;
        if (_nextCheckin > soon)
        {
            _nextCheckin = soon;
        }
    }

    private void Enforce()
    {
        if (_plan is not { } saved || _times is not { } times)
        {
            if (!_noPlanLogged)
            {
                LogNoPlan(_logger);
                _noPlanLogged = true;
            }

            return;
        }

        _noPlanLogged = false;
        if (_wake.Deciding)
        {
            return; // the screen came on: a wake starts afresh, so nothing is done until Windows' log says whether it was one
        }

        if (_freshPlanUntil is { } fresh)
        {
            if (Up < fresh)
            {
                return; // switched on or woke: waiting briefly for the hub, as the saved plan may be out of date
            }

            _freshPlanUntil = null;
        }

        var now = _clock.Now;
        var verdict = times.At(now);
        if (_clock.SetBack)
        {
            if (_waitForHubUntil is { } until && Up < until)
            {
                return; // waiting for the hub's time, which decides
            }

            if (verdict.Allowed)
            {
                verdict = new Verdict(false, Reason.ClockWrong, null);
            }
        }

        if (_powerOnPending)
        {
            ReportPowerOn(verdict, times.Clock(now));
            _powerOnPending = false;
        }

        _enforcer.Step(now, verdict, EnforcementSettings.Of(saved.Plan), times.Clock);
    }

    private void ReportPowerOn(Verdict verdict, string at)
    {
        var on = _powerOnResumed ? "PC turned on or woke from sleep" : "PC turned on";
        switch (verdict.Reason)
        {
            case Reason.Allowed:
                Report("power_on", on);
                break;
            case Reason.Blocked:
                Report("power_on_outside", $"{on} while blocked ({at})");
                break;
            case Reason.ClockWrong:
                Report("power_on_outside", $"{on}, but its clock looked wrong");
                break;
            default:
                Report("power_on_outside", $"{on} outside allowed hours ({at})");
                break;
        }
    }

    private void SaveTime()
    {
        _nextTimeSave = Up + SaveTimeEvery;
        if (_store is not { } store)
        {
            return;
        }

        _timeState = _clock.Save(_timeState);
        try
        {
            store.Save(StateStore.TimeFile, _timeState, AgentJson.Default.TimeState);
            _timeSaveFailedLogged = false;
        }
        catch (IOException e)
        {
            if (!_timeSaveFailedLogged)
            {
                LogSaveFailed(_logger, e.Message);
                _timeSaveFailedLogged = true;
            }
        }
    }

    private void LogProblem(string? problem)
    {
        if (problem is not null)
        {
            LogStateProblem(_logger, problem);
        }
    }

    private static string BootMode() => NativeMethods.GetSystemMetrics(NativeMethods.SmCleanBoot) switch
    {
        1 => "in Safe Mode",
        2 => "in Safe Mode with Networking",
        _ => "normally",
    };

    [GeneratedRegex(@"^\d{6}\z")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"^[A-Za-z0-9-]{1,64}\z")]
    private static partial Regex RequestIdPattern();

    // ---------- log messages: never the token, the code or a reply ----------

    [LoggerMessage(1, LogLevel.Information, "PC Monitor agent {Version} started ({Mode})")]
    private static partial void LogStarted(ILogger logger, string version, string mode);

    [LoggerMessage(2, LogLevel.Information, "PC Monitor agent stopping")]
    private static partial void LogStopping(ILogger logger);

    [LoggerMessage(3, LogLevel.Error, "Couldn't lock down the data folder {Folder}: {Problem}. Nothing in it is read or written until it is. Trying again every {Minutes} minutes")]
    private static partial void LogLockdownFailed(ILogger logger, string folder, string problem, int minutes);

    [LoggerMessage(4, LogLevel.Information, "The data folder {Folder} is locked down now")]
    private static partial void LogLockdownRecovered(ILogger logger, string folder);

    [LoggerMessage(5, LogLevel.Warning, "The data folder {Folder} wasn't secure, so it was locked down and everything in it not owned by SYSTEM or Administrators was deleted ({Count} items)")]
    private static partial void LogFolderCleaned(ILogger logger, string folder, int count);

    [LoggerMessage(6, LogLevel.Information, "Locked down the data folder {Folder}")]
    private static partial void LogFolderLocked(ILogger logger, string folder);

    [LoggerMessage(7, LogLevel.Warning, "A saved file couldn't be used: {Problem}")]
    private static partial void LogStateProblem(ILogger logger, string problem);

    [LoggerMessage(8, LogLevel.Warning, "Using the previous good copy of the plan ({File})")]
    private static partial void LogUsingPreviousPlan(ILogger logger, string file);

    [LoggerMessage(9, LogLevel.Information, "Loaded: {Pairing}; {Plan}")]
    private static partial void LogLoaded(ILogger logger, string pairing, string plan);

    [LoggerMessage(10, LogLevel.Debug, "Checking in soon: {Reason}")]
    private static partial void LogWoken(ILogger logger, string reason);

    [LoggerMessage(11, LogLevel.Warning, "An administrator's request was refused: {Problem}")]
    private static partial void LogBadRequest(ILogger logger, string problem);

    [LoggerMessage(12, LogLevel.Information, "An administrator asked to {What} {Address}")]
    private static partial void LogRequest(ILogger logger, string what, HubAddress address);

    [LoggerMessage(13, LogLevel.Warning, "The administrator's {Action} request failed: {Message}")]
    private static partial void LogRequestFailed(ILogger logger, string action, string message);

    [LoggerMessage(14, LogLevel.Information, "Paired with the hub at {Address} as PC {AgentId}; the hub's key is {Fingerprint}")]
    private static partial void LogPaired(ILogger logger, HubAddress address, long agentId, string fingerprint);

    [LoggerMessage(15, LogLevel.Information, "The hub's address changed from {Old} to {New}")]
    private static partial void LogAddressChanged(ILogger logger, HubAddress old, HubAddress @new);

    [LoggerMessage(16, LogLevel.Information, "Checked in with the hub at {Address}")]
    private static partial void LogCheckedIn(ILogger logger, HubAddress address);

    [LoggerMessage(17, LogLevel.Information, "Reached the hub at {Address} again after {Minutes} minutes")]
    private static partial void LogReachedAgain(ILogger logger, HubAddress address, int minutes);

    [LoggerMessage(18, LogLevel.Information, "The hub accepts this PC again")]
    private static partial void LogAcceptedAgain(ILogger logger);

    [LoggerMessage(19, LogLevel.Warning, "The hub at {Address} no longer accepts this PC (unpaired in Settings?). Keeping the saved plan; an administrator can pair it again to replace it")]
    private static partial void LogRefused(ILogger logger, HubAddress address);

    [LoggerMessage(20, LogLevel.Debug, "Couldn't check in with {Address}: {Status} {Why}. Trying again in {Seconds} seconds")]
    private static partial void LogCheckinFailed(ILogger logger, HubAddress address, HubStatus status, string why, int seconds);

    [LoggerMessage(21, LogLevel.Warning, "The server at {Address} doesn't have the key of the hub this PC paired with, so nothing was sent to it")]
    private static partial void LogWrongKey(ILogger logger, HubAddress address);

    [LoggerMessage(22, LogLevel.Warning, "Haven't reached the hub at {Address} for {Minutes} minutes ({Why}). Keeping the saved plan and still trying")]
    private static partial void LogLongOutage(ILogger logger, HubAddress address, int minutes, string why);

    [LoggerMessage(23, LogLevel.Warning, "The hub sent a plan that failed the check ({Problem}), so the saved plan was kept")]
    private static partial void LogBadPlan(ILogger logger, string problem);

    [LoggerMessage(24, LogLevel.Information, "The plan changed: {What}")]
    private static partial void LogPlanChanged(ILogger logger, string what);

    [LoggerMessage(25, LogLevel.Warning, "Couldn't save: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string reason);

    [LoggerMessage(26, LogLevel.Error, "Something went wrong in the agent ({Type}: {Message}); it carries on")]
    private static partial void LogUnexpected(ILogger logger, string type, string message);

    // 27 and 28 are NetworkWatch's; 40 to 45 are Enforcer's, ScreenMessenger's and EventQueue's.

    [LoggerMessage(29, LogLevel.Information, "Got a plan from the hub: {Windows} allowed times until {Horizon}")]
    private static partial void LogFirstPlan(ILogger logger, int windows, string horizon);

    [LoggerMessage(30, LogLevel.Warning, "The data folder {Folder}'s owner or permissions had been changed; they have been set back")]
    private static partial void LogFolderRelocked(ILogger logger, string folder);

    [LoggerMessage(31, LogLevel.Warning, "The data folder {Folder} had been replaced or removed ({Problem}); locking it down again and saving everything again")]
    private static partial void LogFolderReplaced(ILogger logger, string folder, string problem);

    [LoggerMessage(32, LogLevel.Error, "Couldn't check the data folder {Folder}'s lockdown: {Problem}")]
    private static partial void LogVerifyFailed(ILogger logger, string folder, string problem);

    [LoggerMessage(33, LogLevel.Warning, "{File} was missing or not the agent's own, so it was written again from memory")]
    private static partial void LogWroteBack(ILogger logger, string file);

    [LoggerMessage(34, LogLevel.Warning, "A pairing request was found while the data folder wasn't locked down ({Found}); it was deleted unread and nothing was done")]
    private static partial void LogRequestOnLooseFolder(ILogger logger, string found);

    [LoggerMessage(35, LogLevel.Information, "Reached the hub: its time is trusted again, after the PC's clock was found set back")]
    private static partial void LogClockTrustedAgain(ILogger logger);

    [LoggerMessage(36, LogLevel.Warning, "Windows can't find the time zone {Zone}; after the plan's list of times runs out, the weekly backup uses {Offset}")]
    private static partial void LogNoZone(ILogger logger, string zone, string offset);

    [LoggerMessage(37, LogLevel.Information, "Message {Id} from the hub: {Result}")]
    private static partial void LogMessage(ILogger logger, long id, string result);

    [LoggerMessage(38, LogLevel.Debug, "Couldn't acknowledge message {Id}: {Status}. The hub will send it again")]
    private static partial void LogAckFailed(ILogger logger, long id, HubStatus status);

    [LoggerMessage(39, LogLevel.Warning, "The hub sent a command of a type this agent doesn't know ({Type}); it is ignored")]
    private static partial void LogUnknownCommand(ILogger logger, string type);

    [LoggerMessage(46, LogLevel.Information, "Event {Type}: {Message}")]
    private static partial void LogEvent(ILogger logger, string type, string message);

    [LoggerMessage(47, LogLevel.Debug, "Couldn't send events to the hub: {Status} {Why}. {Count} waiting")]
    private static partial void LogEventsFailed(ILogger logger, HubStatus status, string why, int count);

    [LoggerMessage(48, LogLevel.Warning, "The hub refused an event of type {Type} (an older hub?); it was dropped")]
    private static partial void LogEventRejected(ILogger logger, string type);

    [LoggerMessage(49, LogLevel.Information, "The agent restarted while the PC was on (Windows has been up {Minutes} minutes): not a power-on. Carrying on")]
    private static partial void LogRestarted(ILogger logger, int minutes);

    [LoggerMessage(50, LogLevel.Warning, "The PC's clock looks set back. The network is up, so waiting up to {Minutes} minutes for the hub's time before the countdown")]
    private static partial void LogWaitingForHub(ILogger logger, int minutes);

    [LoggerMessage(51, LogLevel.Warning, "No saved plan: nothing is enforced until the hub sends one")]
    private static partial void LogNoPlan(ILogger logger);

    [LoggerMessage(55, LogLevel.Information, "Woke during the countdown: carrying on with it")]
    private static partial void LogResumedInCountdown(ILogger logger);
}
