using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>
/// On a PC with Modern Standby, notices waking by the screen turning on (docs/decisions/0004-agent-enforcement.md,
/// "Modern Standby"). There, Windows' resume signal to services is unreliable: on the test laptop it came a few seconds
/// after the PC went into standby, or not at all. Other PCs keep using the resume signal alone. A failure to listen is
/// logged and the service carries on, using the resume signal.
/// </summary>
internal sealed partial class ScreenWatch(WakeSignal wake, ILogger<ScreenWatch> logger) : IHostedService, IDisposable
{
    private GCHandle _self;
    private IntPtr _registration;
    private unsafe void* _subscription;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!HasModernStandby())
            {
                LogNotModernStandby(logger);
                return Task.CompletedTask;
            }

            Listen();
        }
#pragma warning disable CA1031 // Whatever the reason, the service must keep running: stopping would switch it off.
        catch (Exception e)
#pragma warning restore CA1031
        {
            LogCantListen(logger, e.Message);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public unsafe void Dispose()
    {
        if (_registration != IntPtr.Zero)
        {
            _ = NativeMethods.PowerSettingUnregisterNotification(_registration);
            _registration = IntPtr.Zero;
        }

        if (_subscription is not null)
        {
            NativeMemory.Free(_subscription);
            _subscription = null;
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    private static unsafe bool HasModernStandby()
    {
        var capabilities = stackalloc byte[NativeMethods.PowerCapabilitiesSize];
        return NativeMethods.GetPwrCapabilities(capabilities) && capabilities[NativeMethods.PowerCapabilitiesAoAcOffset] != 0;
    }

    private unsafe void Listen()
    {
        _self = GCHandle.Alloc(this);
        // DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS: the callback, then its context. Kept until unregistered.
        var subscription = (IntPtr*)NativeMemory.Alloc((nuint)(2 * IntPtr.Size));
        subscription[0] = (IntPtr)(delegate* unmanaged[Stdcall]<void*, uint, void*, uint>)&OnSetting;
        subscription[1] = GCHandle.ToIntPtr(_self);
        _subscription = subscription;
        var guid = NativeMethods.ConsoleDisplayState;
        var error = NativeMethods.PowerSettingRegisterNotification(
            &guid, NativeMethods.DeviceNotifyCallback, subscription, out _registration);
        if (error != 0)
        {
            _registration = IntPtr.Zero;
            Dispose();
            LogCantListen(logger, $"Windows error {error}");
            return;
        }

        LogListening(logger);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint OnSetting(void* context, uint type, void* setting)
    {
        try
        {
            var bytes = (byte*)setting;
            if (type == NativeMethods.PbtPowerSettingChange && bytes is not null
                && *(Guid*)bytes == NativeMethods.ConsoleDisplayState
                && *(uint*)(bytes + NativeMethods.PowerSettingDataLengthOffset) >= sizeof(uint)
                && GCHandle.FromIntPtr((IntPtr)context).Target is ScreenWatch watch)
            {
                watch.OnScreen(*(uint*)(bytes + NativeMethods.PowerSettingDataOffset) != 0); // dimmed counts as on
            }
        }
#pragma warning disable CA1031 // Nothing may be thrown back into Windows.
        catch (Exception)
#pragma warning restore CA1031
        {
        }

        return 0;
    }

    private void OnScreen(bool on)
    {
        LogScreen(logger, on ? "on" : "off");
        wake.ScreenChanged(on);
    }

    [LoggerMessage(56, LogLevel.Information, "Modern Standby: waking is noticed by the screen turning on")]
    private static partial void LogListening(ILogger logger);

    [LoggerMessage(57, LogLevel.Debug, "No Modern Standby: waking is noticed by Windows' resume signal")]
    private static partial void LogNotModernStandby(ILogger logger);

    [LoggerMessage(58, LogLevel.Warning, "Can't watch the screen to notice waking from Modern Standby ({Why}); using Windows' resume signal")]
    private static partial void LogCantListen(ILogger logger, string why);

    [LoggerMessage(59, LogLevel.Debug, "Screen {State}")]
    private static partial void LogScreen(ILogger logger, string state);
}
