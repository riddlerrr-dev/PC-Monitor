using System.ComponentModel;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>Shutting the PC down, behind an interface so the enforcement rules can be tested.</summary>
internal interface IPower
{
    /// <summary>
    /// A full shutdown (never Fast Startup's hibernation) straight away, forcing programs to close. Returns null on
    /// success, or why it failed.
    /// </summary>
    string? Shutdown(string reason);
}

/// <summary>
/// <c>InitiateShutdownW</c> (docs/decisions/0001-windows-agent.md, "Shuts the PC down"), with the shutdown privilege
/// turned on only for the call. The agent times shutdowns itself (0004), so it is always sent with no delay: Windows
/// then shows no notices of its own, and there is nothing pending to cancel with <c>shutdown /a</c>. A shutdown someone
/// else scheduled is cancelled first, or Windows would keep to its time instead.
/// </summary>
internal sealed class WindowsPower : IPower
{
    public string? Shutdown(string reason)
    {
        try
        {
            using var privilege = PrivilegeScope.Enable("SeShutdownPrivilege");
            NativeMethods.AbortSystemShutdownW(null); // nothing pending is fine
            var error = (int)NativeMethods.InitiateShutdownW(
                null,
                reason,
                0,
                NativeMethods.ShutdownPowerOff | NativeMethods.ShutdownForceOthers | NativeMethods.ShutdownForceSelf,
                NativeMethods.ShutdownReasonPlanned);
            return error is 0 or NativeMethods.ErrorShutdownInProgress ? null : Describe(error);
        }
        catch (Win32Exception e)
        {
            return Describe(e.NativeErrorCode);
        }
    }

    private static string Describe(int error) => $"Windows error {error} ({new Win32Exception(error).Message})";
}

/// <summary>What happened to a message.</summary>
internal enum MessageResult
{
    Shown,

    /// <summary>Nobody is signed in at the screen: nothing could be shown.</summary>
    NobodyThere,

    /// <summary>Windows refused to show it.</summary>
    Failed,
}

/// <summary>Shows messages to whoever is at the PC.</summary>
internal interface IMessenger
{
    /// <summary>Shows a message box, never waiting for it to be closed. It closes itself after <paramref name="timeout"/>.</summary>
    MessageResult Show(string text, TimeSpan timeout);

    /// <summary>
    /// Who is at the screen, signed in and unlocked, as a key that changes when someone else is; null if nobody is (no
    /// session at the screen, nobody signed in, or locked). Asked every pass, to notice someone signing in or unlocking.
    /// </summary>
    string? WhoIsAtScreen();
}

/// <summary>
/// Shows messages to the session at the physical screen (<see cref="SessionPicker"/>), with <c>WTSSendMessageW</c>,
/// which Windows Home has too, as 0001 decided.
/// </summary>
internal sealed partial class ScreenMessenger(ISessionApi sessions, ILogger logger, Func<bool>? screenOff = null) : IMessenger
{
    public const string Title = "PC Monitor";

    public MessageResult Show(string text, TimeSpan timeout)
    {
        if (screenOff?.Invoke() == true)
        {
            return MessageResult.NobodyThere; // asleep (Modern Standby): the screen coming on shows what is due then
        }

        try
        {
            var session = SessionPicker.AtScreen(sessions.ListSessions(), sessions.ConsoleSessionId());
            if (session is null)
            {
                return MessageResult.NobodyThere;
            }

            var seconds = (int)Math.Clamp(timeout.TotalSeconds, 1, int.MaxValue);
            var error = sessions.SendMessage(session.Id, Title, text, seconds);
            if (error == 0)
            {
                return MessageResult.Shown;
            }

            LogFailed(logger, $"Windows error {error}");
            return MessageResult.Failed;
        }
        catch (Win32Exception e)
        {
            LogFailed(logger, $"Windows error {e.NativeErrorCode}");
            return MessageResult.Failed;
        }
    }

    public string? WhoIsAtScreen()
    {
        if (screenOff?.Invoke() == true)
        {
            return null;
        }

        try
        {
            var session = SessionPicker.AtScreen(sessions.ListSessions(), sessions.ConsoleSessionId());
            return session is null || sessions.IsLocked(session.Id) ? null : $"{session.Id}:{session.UserName}";
        }
        catch (Win32Exception)
        {
            return null; // as if nobody: at worst, the box is shown again when Windows answers
        }
    }

    [LoggerMessage(40, LogLevel.Warning, "Couldn't show a message on the screen: {Why}")]
    private static partial void LogFailed(ILogger logger, string why);
}
