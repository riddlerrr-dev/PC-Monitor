using System.ComponentModel;
using System.Globalization;

namespace PCMonitor.Agent;

/// <summary>
/// The hello-world: records when the service started, then shows one message to each person who signs in at the
/// screen. No network, settings or pairing; #16 replaces this with the real check-in loop.
/// </summary>
internal sealed partial class HelloWorker(
    ILogger<HelloWorker> logger,
    ISessionApi sessions,
    TimeProvider time,
    Func<TimeSpan> uptime) : BackgroundService
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);

    private readonly GreetingTracker _tracker = new();
    private string _message = "";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var startedAt = time.GetLocalNow();
        var sinceBoot = uptime();
        _message = MessageText(startedAt, sinceBoot);
        LogStarted(logger, startedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            (long)sinceBoot.TotalSeconds);

        using var timer = new PeriodicTimer(CheckEvery, time);
        try
        {
            do
            {
                Check();
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The service is stopping.
        }

        LogStopping(logger);
    }

    internal void Check()
    {
        IReadOnlyList<SessionInfo> list;
        try
        {
            list = sessions.ListSessions();
        }
        catch (Win32Exception e)
        {
            LogListFailed(logger, e.NativeErrorCode, e.Message);
            return;
        }

        _tracker.KeepOnly(list);
        var target = SessionPicker.AtScreen(list, sessions.ConsoleSessionId());
        if (target is null || !_tracker.IsNew(target))
        {
            return;
        }

        // Marked as done whether or not it worked, so a failure is logged once per sign-in, not every 5 seconds.
        _tracker.MarkDone(target);
        var error = sessions.SendMessage(target.Id, AgentInfo.MessageTitle, _message);
        if (error == 0)
        {
            LogShown(logger, target.UserName, target.Id);
        }
        else
        {
            LogNotShown(logger, target.UserName, target.Id, error, new Win32Exception(error).Message);
        }
    }

    internal static string MessageText(DateTimeOffset startedAt, TimeSpan sinceBoot)
    {
        var seconds = (long)Math.Round(sinceBoot.TotalSeconds);
        var after = seconds switch
        {
            1 => "1 second",
            < 120 => $"{seconds} seconds",
            < 7200 => $"{seconds / 60} minutes",
            _ => $"{seconds / 3600} hours",
        };
        var at = startedAt.ToString("HH:mm", CultureInfo.InvariantCulture);
        return $"The PC Monitor test service is running.\n\nIt started at {at}, {after} after Windows started.";
    }

    [LoggerMessage(1, LogLevel.Information, "PC Monitor test service started at {StartedAt}, {Seconds} seconds after Windows started")]
    private static partial void LogStarted(ILogger logger, string startedAt, long seconds);

    [LoggerMessage(2, LogLevel.Information, "Message shown to {User} in session {SessionId}")]
    private static partial void LogShown(ILogger logger, string user, uint sessionId);

    [LoggerMessage(3, LogLevel.Warning, "Couldn't show the message to {User} in session {SessionId}: error {Error} ({Reason})")]
    private static partial void LogNotShown(ILogger logger, string user, uint sessionId, int error, string reason);

    [LoggerMessage(4, LogLevel.Warning, "Couldn't list the sessions: error {Error} ({Reason})")]
    private static partial void LogListFailed(ILogger logger, int error, string reason);

    [LoggerMessage(5, LogLevel.Information, "PC Monitor test service stopping")]
    private static partial void LogStopping(ILogger logger);
}
