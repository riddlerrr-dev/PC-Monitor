using System.Runtime.InteropServices;

namespace PCMonitor.Agent.Native;

/// <summary>Win32 declarations for shutting the PC down (docs/decisions/0001-windows-agent.md, "Shuts the PC down").</summary>
internal static partial class NativeMethods
{
    // InitiateShutdownW flags. Without SHUTDOWN_HYBRID it is a full shutdown, never Fast Startup's hibernation.
    public const uint ShutdownForceOthers = 0x1;
    public const uint ShutdownForceSelf = 0x2;
    public const uint ShutdownPowerOff = 0x8;

    // SHTDN_REASON_MAJOR_OTHER | SHTDN_REASON_MINOR_OTHER | SHTDN_REASON_FLAG_PLANNED
    public const uint ShutdownReasonPlanned = 0x8000_0000;

    /// <summary>MAX_SHUTDOWN_TIMEOUT: the longest grace period Windows accepts (10 years).</summary>
    public const uint MaxShutdownTimeout = 10 * 365 * 24 * 60 * 60;

    public const int ErrorShutdownInProgress = 1115;
    public const int ErrorNoShutdownInProgress = 1116;
    public const int ErrorShutdownIsScheduled = 1190;

    /// <summary>Returns a Win32 error code: 0 on success. Not SetLastError: the result is the error.</summary>
    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint InitiateShutdownW(
        string? machineName, string? message, uint gracePeriod, uint shutdownFlags, uint reason);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AbortSystemShutdownW(string? machineName);
}
