using System.Globalization;
using System.Text.RegularExpressions;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>
/// The agent's one main loop. It locks the data folder down and loads what it saved. Then it pairs when an
/// administrator asks, and checks in with the hub about every 30 seconds, saving each good plan it gets back. One loop
/// means pairing and checking in never write at the same time. It enforces nothing yet (#17).
/// </summary>
internal sealed partial class AgentWorker(
    ILogger<AgentWorker> logger,
    IDataFolder folder,
    IHubApi hub,
    FileLog fileLog,
    WakeSignal wake,
    TimeProvider time,
    Backoff backoff) : BackgroundService
{
    /// <summary>How often to look for a request from an administrator.</summary>
    public static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);

    /// <summary>How soon to try again if the data folder couldn't be locked down.</summary>
    public static readonly TimeSpan LockdownRetry = TimeSpan.FromMinutes(3);

    /// <summary>After this long without reaching the hub, it goes in the event log.</summary>
    public static readonly TimeSpan LongOutage = TimeSpan.FromMinutes(15);

    /// <summary>How often a problem that keeps happening goes in the event log again.</summary>
    public static readonly TimeSpan RepeatProblemEvery = TimeSpan.FromHours(1);

    private StateStore? _store;
    private Pairing? _pairing;
    private DateTimeOffset _nextLockdown = DateTimeOffset.MinValue;
    private DateTimeOffset _lockdownLogged = DateTimeOffset.MinValue;
    private bool _lockdownFailed;
    private DateTimeOffset _nextCheckin = DateTimeOffset.MinValue;
    private DateTimeOffset? _unreachableSince;
    private bool _longOutageLogged;
    private bool _wrongKeyLogged;
    private bool _refused;
    private bool _badPlanLogged;
    private bool _saveFailedLogged;
    private bool _announce;
    private string? _lastUnexpected;

    /// <summary>Whether the data folder is locked down and in use.</summary>
    internal bool Ready => _store is not null;

    internal Pairing? CurrentPairing => _pairing;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(logger, AgentInfo.Version, BootMode());
        while (!stoppingToken.IsCancellationRequested)
        {
            TimeSpan wait;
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
                    LogUnexpected(logger, e.GetType().Name, e.Message);
                    _lastUnexpected = what;
                }

                wait = Backoff.Normal;
            }

            try
            {
                await wake.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        LogStopping(logger);
    }

    /// <summary>One pass of the loop. Returns how long to wait before the next one, unless woken sooner.</summary>
    internal async Task<TimeSpan> StepAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_store is null)
        {
            if (now < _nextLockdown)
            {
                return _nextLockdown - now;
            }

            if (!TryOpenStore(now))
            {
                _nextLockdown = now + LockdownRetry;
                return LockdownRetry;
            }
        }

        if (wake.Take() is { } woke)
        {
            backoff.Reset();
            var at = now + woke.Delay;
            if (at < _nextCheckin)
            {
                _nextCheckin = at;
            }

            _announce |= woke.Reason == "resume";
            LogWoken(logger, woke.Reason);
        }

        await HandleRequestAsync(cancellationToken).ConfigureAwait(false);

        if (_pairing is not null && time.GetUtcNow() >= _nextCheckin)
        {
            await CheckInAsync(cancellationToken).ConfigureAwait(false);
        }

        var untilCheckin = _nextCheckin - time.GetUtcNow();
        return _pairing is null || untilCheckin > PollEvery ? PollEvery
            : untilCheckin < TimeSpan.Zero ? TimeSpan.Zero
            : untilCheckin;
    }

    // ---------- the data folder ----------

    /// <summary>
    /// Locks the folder down, then loads what was saved. If the lockdown fails, nothing in the folder is read or written
    /// and the service keeps running: exiting would use up its restarts and leave it off, a silent switch-off.
    /// </summary>
    private bool TryOpenStore(DateTimeOffset now)
    {
        var result = folder.Secure();
        if (!result.Ok)
        {
            if (!_lockdownFailed || now - _lockdownLogged >= RepeatProblemEvery)
            {
                LogLockdownFailed(logger, folder.Path, result.Problem ?? "unknown", (int)LockdownRetry.TotalMinutes);
                _lockdownLogged = now;
            }

            _lockdownFailed = true;
            return false;
        }

        var store = new StateStore(folder.Path);
        store.RemoveLeftovers();
        fileLog.Start(Path.Combine(folder.Path, "logs"));
        if (_lockdownFailed)
        {
            LogLockdownRecovered(logger, folder.Path);
            _lockdownFailed = false;
        }

        if (result.Removed > 0)
        {
            LogFolderEmptied(logger, folder.Path, result.Removed);
        }
        else if (!result.WasTrusted)
        {
            LogFolderLocked(logger, folder.Path);
        }

        _pairing = store.LoadPairing(out var pairingProblem);
        if (pairingProblem is not null)
        {
            LogStateProblem(logger, pairingProblem);
        }

        var plan = store.LoadPlan(out var planProblems);
        foreach (var problem in planProblems)
        {
            LogStateProblem(logger, problem);
        }

        if (plan is not null && plan.File != StateStore.PlanFile)
        {
            LogUsingPreviousPlan(logger, plan.File);
        }

        LogLoaded(
            logger,
            _pairing is null ? "not paired" : $"paired with the hub at {_pairing.Address} as PC {_pairing.AgentId}",
            plan is null ? "no saved plan" : $"a saved plan from {plan.Plan.HubTime} with {plan.Plan.Windows.Count} allowed times until {plan.Plan.Horizon}");
        _store = store;
        _nextCheckin = now;
        _announce = true;
        return true;
    }

    // ---------- requests from an administrator ----------

    private async Task HandleRequestAsync(CancellationToken cancellationToken)
    {
        var store = _store!;
        var request = store.TakeRequest(out var problem);
        if (request is null)
        {
            if (problem is not null)
            {
                LogBadRequest(logger, problem);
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
            LogRequest(logger, request.Action == "address" ? "change the hub's address to" : "pair with the hub at", address);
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
            LogRequestFailed(logger, request.Action, result.Message);
        }

        store.WriteResult(result);
    }

    private async Task<PairResult> PairAsync(string id, HubAddress address, string? code, CancellationToken cancellationToken)
    {
        if (code is null || !CodePattern().IsMatch(code))
        {
            return Failed(id, "The code must be the 6 digits shown in Settings, under Paired PC.");
        }

        var reply = await hub.PairAsync(address, code, cancellationToken).ConfigureAwait(false);
        if (reply is { Status: HubStatus.Ok, Pin: { } pin, Token: { } token })
        {
            var pairing = new Pairing { Host = address.Host, Port = address.Port, Pin = pin, AgentId = reply.AgentId, Token = token };
            // The old pairing and plan are kept until this point, so a failed pairing changes nothing.
            _store!.SavePairing(pairing);
            _pairing = pairing;
            ResetConnectionState();
            var fingerprint = Pin.Display(pin);
            LogPaired(logger, address, reply.AgentId, fingerprint);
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

        var reply = await hub.CheckinAsync(address, current.Pin, current.Token, Body(), cancellationToken).ConfigureAwait(false);
        switch (reply.Status)
        {
            case HubStatus.Ok or HubStatus.Unauthorized:
                var moved = current with { Host = address.Host, Port = address.Port };
                _store!.SavePairing(moved);
                _pairing = moved;
                ResetConnectionState();
                LogAddressChanged(logger, current.Address, address);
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
        backoff.Reset();
        _nextCheckin = time.GetUtcNow();
        _refused = false;
        _unreachableSince = null;
        _longOutageLogged = false;
        _wrongKeyLogged = false;
        _announce = true;
    }

    // ---------- checking in ----------

    private async Task CheckInAsync(CancellationToken cancellationToken)
    {
        var pairing = _pairing!;
        var reply = await hub.CheckinAsync(pairing.Address, pairing.Pin, pairing.Token, Body(), cancellationToken)
            .ConfigureAwait(false);
        HandleCheckin(pairing.Address, reply);
    }

    private CheckinBody Body() => new(
        AgentInfo.Version,
        time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));

    private void HandleCheckin(HubAddress address, CheckinReply reply)
    {
        var now = time.GetUtcNow();
        switch (reply.Status)
        {
            case HubStatus.Ok:
                if (_refused)
                {
                    LogAcceptedAgain(logger);
                }
                else if (_unreachableSince is { } since && _longOutageLogged)
                {
                    LogReachedAgain(logger, address, (int)(now - since).TotalMinutes);
                }
                else if (_announce)
                {
                    LogCheckedIn(logger, address);
                }

                _refused = false;
                _unreachableSince = null;
                _longOutageLogged = false;
                _wrongKeyLogged = false;
                _announce = false;
                SavePlan(reply.Plan ?? []);
                _nextCheckin = now + backoff.AfterSuccess();
                break;

            case HubStatus.Unauthorized:
                if (!_refused)
                {
                    // Nothing is deleted: the saved plan stays in force (#17), and only a new pairing replaces it.
                    LogRefused(logger, address);
                    _refused = true;
                }

                _unreachableSince = null;
                _longOutageLogged = false;
                _nextCheckin = now + backoff.AfterRefused();
                break;

            default:
                _unreachableSince ??= now;
                var wait = backoff.AfterFailure();
                _nextCheckin = now + wait;
                LogCheckinFailed(logger, address, reply.Status, reply.Why ?? "", (int)wait.TotalSeconds);
                if (reply.Status == HubStatus.WrongKey && !_wrongKeyLogged)
                {
                    LogWrongKey(logger, address);
                    _wrongKeyLogged = true;
                }

                if (!_longOutageLogged && now - _unreachableSince.Value >= LongOutage)
                {
                    LogLongOutage(logger, address, (int)(now - _unreachableSince.Value).TotalMinutes, reply.Why ?? reply.Status.ToString());
                    _longOutageLogged = true;
                }

                break;
        }
    }

    /// <summary>Saves the plan exactly as received if it passes the check; otherwise keeps the saved one.</summary>
    private void SavePlan(byte[] bytes)
    {
        var check = PlanCheck.Validate(bytes);
        if (check.Plan is not { } plan)
        {
            if (!_badPlanLogged)
            {
                LogBadPlan(logger, check.Problem ?? "unknown");
                _badPlanLogged = true;
            }

            return;
        }

        _badPlanLogged = false;
        try
        {
            _store!.SavePlan(bytes);
            _saveFailedLogged = false;
            LogPlanSaved(logger, plan.Windows.Count, plan.Horizon);
        }
        catch (IOException e)
        {
            if (!_saveFailedLogged)
            {
                LogSaveFailed(logger, e.Message);
                _saveFailedLogged = true;
            }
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

    [LoggerMessage(5, LogLevel.Warning, "The data folder {Folder} wasn't secure, so everything in it was deleted ({Count} items) and it was locked down")]
    private static partial void LogFolderEmptied(ILogger logger, string folder, int count);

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

    [LoggerMessage(24, LogLevel.Debug, "Plan saved: {Windows} allowed times until {Horizon}")]
    private static partial void LogPlanSaved(ILogger logger, int windows, string horizon);

    [LoggerMessage(25, LogLevel.Warning, "Couldn't save the plan: {Reason}")]
    private static partial void LogSaveFailed(ILogger logger, string reason);

    [LoggerMessage(26, LogLevel.Error, "Something went wrong in the agent ({Type}: {Message}); it carries on")]
    private static partial void LogUnexpected(ILogger logger, string type, string message);
}
