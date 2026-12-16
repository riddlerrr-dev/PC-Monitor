using System.Net.NetworkInformation;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;

namespace PCMonitor.Agent;

/// <summary>
/// Asks the main loop to check in soon, for example after a resume or when the network comes back, rather than at the
/// next scheduled time. Several requests before the loop wakes up become one, at the soonest time asked for.
/// </summary>
internal sealed class WakeSignal : IDisposable
{
    private readonly SemaphoreSlim _signal = new(0, 1);
    private readonly Lock _lock = new();
    private (TimeSpan Delay, string Reason)? _pending;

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
/// switching on resumes it, so a resume is treated like a start-up: check in straight away
/// (docs/decisions/0001-windows-agent.md, "Fast Startup").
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
            _wake.CheckInSoon(TimeSpan.Zero, "resume");
        }

        return base.OnPowerEvent(powerStatus);
    }
}

/// <summary>Checks in soon after the network changes, such as a cable plugged back in, rather than after a long wait.</summary>
internal sealed class NetworkWatch(WakeSignal wake) : IHostedService
{
    /// <summary>A moment for the address to settle before checking in.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        return Task.CompletedTask;
    }

    private void OnAddressChanged(object? sender, EventArgs e) => wake.CheckInSoon(Settle, "network change");

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable)
        {
            wake.CheckInSoon(Settle, "network change");
        }
    }
}
