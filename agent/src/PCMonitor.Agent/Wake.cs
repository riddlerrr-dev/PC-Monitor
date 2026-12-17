using System.Net.NetworkInformation;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace PCMonitor.Agent;

/// <summary>
/// Asks the main loop to check in soon, for example after a resume or when the network comes back, rather than at the
/// next scheduled time. Several requests before the loop wakes up become one, at the soonest time asked for.
/// </summary>
internal sealed class WakeSignal(TimeProvider time) : IDisposable
{
    /// <summary>A resume and the screen coming on this close together are one wake.</summary>
    public static readonly TimeSpan SameWake = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Lock _lock = new();
    private (TimeSpan Delay, string Reason)? _pending;
    private bool _resumed;
    private bool _screenOff;
    private long? _lastWake;

    public WakeSignal()
        : this(TimeProvider.System)
    {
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
    /// waking shows: the screen on after being off is a wake, as reliable as Windows' resume signal isn't there.
    /// </summary>
    public void ScreenChanged(bool on)
    {
        bool woke;
        lock (_lock)
        {
            woke = on && _screenOff;
            _screenOff = !on;
        }

        if (woke)
        {
            Woke();
        }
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

    /// <summary>Whether the PC has resumed since the last call.</summary>
    public bool TakeResumed()
    {
        lock (_lock)
        {
            var resumed = _resumed;
            _resumed = false;
            return resumed;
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
