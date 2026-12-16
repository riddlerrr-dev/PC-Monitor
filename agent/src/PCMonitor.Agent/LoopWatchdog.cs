using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>
/// Ends the service if the main loop stalls (docs/decisions/0004-agent-enforcement.md, "The loop watchdog"), so that
/// Windows restarts it (the service's recovery actions). The agent times shutdowns itself, so a loop stuck for good
/// would mean no enforcement at all; a fresh process starts the loop again. Every call the loop makes has a time limit,
/// so a stall means something unexpected, such as a deadlock.
/// <para>The loop says, before each pass and before each wait, by when it will be back. The deadline is that plus
/// <see cref="StallLimit"/>. Time is measured by a clock that doesn't count sleep or hibernation, so waking up from
/// sleep doesn't look like a stall.</para>
/// </summary>
internal sealed partial class LoopWatchdog(Func<TimeSpan> awakeTime, Action<string> onStall) : IDisposable
{
    public static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(15);

    private long _dueByTicks = long.MaxValue;
    private Timer? _timer;
    private int _fired;

    /// <summary>Windows' time since start, not counting sleep or hibernation.</summary>
    public static TimeSpan AwakeTime() =>
        NativeMethods.QueryUnbiasedInterruptTime(out var units) ? TimeSpan.FromTicks((long)units) : TimeSpan.Zero;

    /// <summary>The loop expects to be back within <paramref name="within"/> (zero while it runs a pass).</summary>
    public void Expect(TimeSpan within) =>
        Interlocked.Exchange(ref _dueByTicks, (awakeTime() + within + StallLimit).Ticks);

    /// <summary>The loop has stopped (the service is stopping): nothing to watch.</summary>
    public void Stop() => Interlocked.Exchange(ref _dueByTicks, long.MaxValue);

    public void Start() => _timer ??= new Timer(_ => Check(), null, CheckEvery, CheckEvery);

    /// <summary>Whether the loop is overdue; if so, <c>onStall</c> is called (once).</summary>
    public bool Check()
    {
        var overdue = awakeTime().Ticks - Interlocked.Read(ref _dueByTicks);
        if (overdue <= 0)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _fired, 1) == 0)
        {
            onStall($"The agent's main loop has stalled for more than {(int)StallLimit.TotalMinutes} minutes, so the service is ending for Windows to restart it");
        }

        return true;
    }

    public void Dispose() => _timer?.Dispose();

    /// <summary>
    /// What the service does on a stall: logs it (event log and local log), then ends the process at once. A normal
    /// exit could wait for the stuck loop; FailFast doesn't, and Windows counts it as a failure, so it restarts the
    /// service.
    /// </summary>
    public static void EndService(ILogger logger, string message)
    {
        LogStalled(logger, message);
        Environment.FailFast(message);
    }

    [LoggerMessage(53, LogLevel.Critical, "{Message}")]
    private static partial void LogStalled(ILogger logger, string message);
}
