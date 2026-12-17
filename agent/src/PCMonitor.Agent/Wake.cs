using System.Net.NetworkInformation;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace PCMonitor.Agent;

/// <summary>
/// Asks the main loop to check in soon, for example after a resume or when the network comes back, rather than at the
/// next scheduled time. Several requests before the loop wakes up become one, at the soonest time asked for.
/// </summary>
internal sealed partial class WakeSignal(TimeProvider time, IStandbyLog? standby = null, ILogger? logger = null) : IDisposable
{
    /// <summary>A resume and the screen coming on this close together are one wake.</summary>
    public static readonly TimeSpan SameWake = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The screen off for less than this isn't a sleep: Windows dips into standby for a few seconds on the way to
    /// shutting down, and the screen blinks.
    /// </summary>
    public static readonly TimeSpan ShortestSleep = TimeSpan.FromSeconds(30);

    /// <summary>How long after the screen comes on Windows' log is looked at again for the standby, which may be late.</summary>
    public static readonly TimeSpan StandbyLogWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan LogSlack = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Lock _lock = new();
    private (TimeSpan Delay, string Reason)? _pending;
    private bool _resumed;
    private bool _screenOff;
    private long _screenOffAt;
    private (long At, TimeSpan OffFor)? _screenOn;
    private long? _lastWake;
    private bool _logUnreadableLogged;

    public WakeSignal()
        : this(TimeProvider.System)
    {
    }

    /// <summary>
    /// The screen came on after a while off, and whether the PC was asleep is still being checked in Windows' log: until
    /// then, nothing is enforced, as a wake starts afresh.
    /// </summary>
    public bool Deciding
    {
        get
        {
            lock (_lock)
            {
                return _screenOn is not null;
            }
        }
    }

    /// <summary>
    /// Whether the screen is off (only known with Modern Standby): then nobody can read a box, and one shown would
    /// still be there, out of date, on waking.
    /// </summary>
    public bool ScreenOff
    {
        get
        {
            lock (_lock)
            {
                return _screenOff;
            }
        }
    }

    /// <summary>
    /// The PC has resumed from sleep or Fast Startup: enforcement starts a new session (#17), and it checks in at once.
    /// Kept apart from the check-in request, so a resume is never lost when several requests become one. While the
    /// screen is off (Modern Standby) a resume is ignored: Windows reports one a few seconds after the PC goes into
    /// standby, and the screen coming on is the real wake.
    /// </summary>
    public void Resumed()
    {
        lock (_lock)
        {
            if (_screenOff)
            {
                return;
            }
        }

        Woke();
    }

    /// <summary>
    /// The screen turned on or off. Only watched on PCs with Modern Standby (<see cref="ScreenWatch"/>), where it is how
    /// waking shows, as Windows' resume signal isn't reliable there. The screen coming on is a wake only if it was off for
    /// <see cref="ShortestSleep"/> or more and Windows went into standby meanwhile (checked by <see cref="TakeResumed"/>):
    /// not the blink of a shutdown, nor the screen going off on its own when the PC is idle.
    /// </summary>
    public void ScreenChanged(bool on)
    {
        TimeSpan offFor;
        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (!on)
            {
                if (!_screenOff)
                {
                    _screenOffAt = now;
                }

                _screenOff = true;
                return;
            }

            if (!_screenOff)
            {
                return; // on already (as Windows says when the agent starts listening), or dimmed and on again
            }

            _screenOff = false;
            offFor = time.GetElapsedTime(_screenOffAt, now);
            if (offFor >= ShortestSleep)
            {
                _screenOn = (now, offFor);
            }
        }

        if (offFor < ShortestSleep)
        {
            if (logger is not null)
            {
                LogTooShort(logger, (int)offFor.TotalSeconds);
            }

            return;
        }

        CheckInSoon(TimeSpan.Zero, "screen on");
    }

    private void Woke()
    {
        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (_lastWake is { } last && time.GetElapsedTime(last, now) < SameWake)
            {
                return; // the same wake, told twice
            }

            _lastWake = now;
            _resumed = true;
        }

        CheckInSoon(TimeSpan.Zero, "resume");
    }

    /// <summary>
    /// Whether the PC has resumed since the last call. A screen-on is checked against Windows' log here, on the main
    /// loop, not in Windows' callback; while the standby may still be on its way to the log, <see cref="Deciding"/>.
    /// </summary>
    public bool TakeResumed()
    {
        (long At, TimeSpan OffFor) screenOn;
        lock (_lock)
        {
            if (_resumed)
            {
                _resumed = false;
                _screenOn = null;
                return true;
            }

            if (_screenOn is not { } on)
            {
                return false;
            }

            screenOn = on;
        }

        var since = time.GetElapsedTime(screenOn.At);
        var entered = standby is null ? null : standby.EnteredStandbyWithin(screenOn.OffFor + since + LogSlack);
        var offSeconds = (int)screenOn.OffFor.TotalSeconds;
        if (entered == false && since < StandbyLogWait)
        {
            return false; // look again on the next pass
        }

        lock (_lock)
        {
            _screenOn = null;
        }

        if (entered == false)
        {
            if (logger is not null)
            {
                LogNoStandby(logger, offSeconds);
            }

            return false;
        }

        if (logger is not null)
        {
            if (entered == true)
            {
                LogStandby(logger, offSeconds);
            }
            else if (!_logUnreadableLogged)
            {
                LogUnreadable(logger);
                _logUnreadableLogged = true;
            }
        }

        lock (_lock)
        {
            var now = time.GetTimestamp();
            if (_lastWake is { } last && time.GetElapsedTime(last, now) < SameWake)
            {
                return false; // the same wake, told twice
            }

            _lastWake = now;
            return true;
        }
    }

    public void CheckInSoon(TimeSpan delay, string reason)
    {
        lock (_lock)
        {
            if (_pending is null || delay < _pending.Value.Delay)
            {
                _pending = (delay, reason);
            }
        }

        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    /// <summary>The request since the last call, if any.</summary>
    public (TimeSpan Delay, string Reason)? Take()
    {
        lock (_lock)
        {
            var pending = _pending;
            _pending = null;
            return pending;
        }
    }

    /// <summary>Waits until <paramref name="timeout"/> has passed or a request comes in.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout, cancellationToken);

    public void Dispose() => _signal.Dispose();

    [LoggerMessage(60, LogLevel.Debug, "Screen on after {Seconds} seconds off: too short to be a sleep")]
    private static partial void LogTooShort(ILogger logger, int seconds);

    [LoggerMessage(61, LogLevel.Debug, "Screen on after {Seconds} seconds off, but Windows didn't go into standby (the screen went off on its own): not a wake")]
    private static partial void LogNoStandby(ILogger logger, int seconds);

    [LoggerMessage(62, LogLevel.Debug, "Screen on after {Seconds} seconds off, and Windows was in standby: woke")]
    private static partial void LogStandby(ILogger logger, int seconds);

    [LoggerMessage(63, LogLevel.Warning, "Can't read Windows' log to tell sleep from the screen going off on its own: the screen on after 30 seconds off counts as waking")]
    private static partial void LogUnreadable(ILogger logger);
}

/// <summary>
/// The Windows service lifetime, plus power events. With Fast Startup on, "Shut down" hibernates the service and
/// switching on resumes it, so a resume is treated like a start-up: a new enforcement session, and a check-in
/// straight away (docs/decisions/0001-windows-agent.md, "Fast Startup").
/// </summary>
internal sealed class AgentServiceLifetime : WindowsServiceLifetime
{
    private readonly WakeSignal _wake;

    public AgentServiceLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor,
        WakeSignal wake)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    {
        _wake = wake;
        CanHandlePowerEvent = true;
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        if (powerStatus is PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend)
        {
            _wake.Resumed();
        }

        return base.OnPowerEvent(powerStatus);
    }
}

/// <summary>Whether Windows has a network connection at all, behind an interface for tests.</summary>
internal interface INetworkStatus
{
    bool IsAvailable { get; }
}

internal sealed class WindowsNetworkStatus : INetworkStatus
{
    public bool IsAvailable => NetworkInterface.GetIsNetworkAvailable();
}

/// <summary>The network-change events <see cref="NetworkWatch"/> listens to; separate so tests can make them fail.</summary>
internal interface INetworkEvents
{
    /// <summary>
    /// Calls <paramref name="onChange"/> whenever the network changes. Throws when Windows has no network at all, as in
    /// Safe Mode without networking, and then nothing is left subscribed.
    /// </summary>
    void Subscribe(Action onChange);

    void Unsubscribe();
}

/// <summary>Windows' own network-change events.</summary>
internal sealed class WindowsNetworkEvents : INetworkEvents
{
    private Action? _onChange;

    public void Subscribe(Action onChange)
    {
        _onChange = onChange;
        try
        {
            // Each opens a socket to be told about changes, which fails with "dead network" when there is no network.
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
            NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        }
        catch
        {
            Unsubscribe();
            throw;
        }
    }

    public void Unsubscribe()
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => _onChange?.Invoke();

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            _onChange?.Invoke();
        }
    }
}

/// <summary>
/// Checks in soon after the network changes, such as a cable plugged back in, rather than after a long wait. If Windows
/// has no network to listen to (Safe Mode without networking), the agent carries on without these events and tries
/// again every few minutes: a hosted service that fails to start would stop the whole service.
/// </summary>
internal sealed partial class NetworkWatch(WakeSignal wake, INetworkEvents events, ILogger<NetworkWatch> logger)
    : BackgroundService
{
    /// <summary>A moment for the address to settle before checking in.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    /// <summary>How often to try again to listen for network changes, if it failed.</summary>
    internal TimeSpan RetryEvery { get; init; } = TimeSpan.FromMinutes(5);

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        events.Unsubscribe();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failed = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                events.Subscribe(OnChange);
                if (failed)
                {
                    LogListening(logger);
                }

                return;
            }
#pragma warning disable CA1031 // Whatever the reason, the service must keep running: stopping would switch it off.
            catch (Exception e)
#pragma warning restore CA1031
            {
                if (!failed)
                {
                    LogCantListen(logger, e.GetType().Name, e.Message);
                    failed = true;
                }
            }

            try
            {
                await Task.Delay(RetryEvery, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void OnChange() => wake.CheckInSoon(Settle, "network change");

    [LoggerMessage(27, LogLevel.Warning, "Can't listen for network changes ({Type}: {Message}), which is normal in Safe Mode without networking. Carrying on without them and trying again every few minutes")]
    private static partial void LogCantListen(ILogger logger, string type, string message);

    [LoggerMessage(28, LogLevel.Information, "Listening for network changes now")]
    private static partial void LogListening(ILogger logger);
}
