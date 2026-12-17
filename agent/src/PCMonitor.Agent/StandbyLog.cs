using System.Runtime.InteropServices;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>Whether Windows went into Modern Standby lately, from its own System log.</summary>
internal interface IStandbyLog
{
    /// <summary>
    /// True if Windows entered Modern Standby within the last <paramref name="within"/>; false if not; null if the log
    /// can't be read.
    /// </summary>
    bool? EnteredStandbyWithin(TimeSpan within);
}

/// <summary>
/// Reads Kernel-Power event 506 ("The system is entering Modern Standby") from the System log. Only Windows' power
/// events are read, nothing about what is done on the PC.
/// </summary>
internal sealed class KernelPowerLog : IStandbyLog
{
    /// <summary>The longest one look at the log may take.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(2);

    private const int ErrorNoMoreItems = 259;

    public bool? EnteredStandbyWithin(TimeSpan within)
    {
        var milliseconds = (long)Math.Ceiling(Math.Max(0, within.TotalMilliseconds));
        var query = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=506"
            + $" and TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]";
        var results = NativeMethods.EvtQuery(
            IntPtr.Zero, "System", query, NativeMethods.EvtQueryChannelPath | NativeMethods.EvtQueryReverseDirection);
        if (results == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (NativeMethods.EvtNext(results, 1, out var found, (uint)Limit.TotalMilliseconds, 0, out var returned))
            {
                NativeMethods.EvtClose(found);
                return returned > 0;
            }

            return Marshal.GetLastPInvokeError() == ErrorNoMoreItems ? false : null;
        }
        finally
        {
            NativeMethods.EvtClose(results);
        }
    }
}
