using System.ComponentModel;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>Shutting the PC down, behind an interface so the enforcement rules can be tested.</summary>
internal interface IPower
{
    /// <summary>
    /// Replaces any pending shutdown with a full shutdown (never Fast Startup's hibernation) in
    /// <paramref name="seconds"/>, forcing programs to close. Returns null on success, or why it failed.
    /// </summary>
    string? Shutdown(int seconds, string reason);

    /// <summary>Cancels a pending shutdown. Returns null on success, also when nothing was pending.</summary>
    string? Cancel();
}

/// <summary>
/// <c>InitiateShutdownW</c> and <c>AbortSystemShutdownW</c> (docs/decisions/0001-windows-agent.md, "Shuts the PC
/// down"), with the shutdown privilege turned on only for the call. A shutdown already pending is cancelled first, as
/// the hub's <c>shutdown /a</c> then <c>shutdown /s</c> does, so the new time always applies.
/// </summary>
internal sealed class WindowsPower : IPower
{
    public string? Shutdown(int seconds, string reason)
    {
        try
        {
            using var privilege = PrivilegeScope.Enable("SeShutdownPrivilege");
            NativeMethods.AbortSystemShutdownW(null); // nothing pending is fine
            var grace = (uint)Math.Clamp(seconds, 0, (int)NativeMethods.MaxShutdownTimeout);
            var error = (int)NativeMethods.InitiateShutdownW(
                null,
                reason,
                grace,
                NativeMethods.ShutdownPowerOff | NativeMethods.ShutdownForceOthers | NativeMethods.ShutdownForceSelf,
                NativeMethods.ShutdownReasonPlanned);
            return error is 0 or NativeMethods.ErrorShutdownInProgress ? null : Describe(error);
        }
        catch (Win32Exception e)
        {
            return Describe(e.NativeErrorCode);
        }
    }

    public string? Cancel()
    {
        try
        {
            using var privilege = PrivilegeScope.Enable("SeShutdownPrivilege");
            if (NativeMethods.AbortSystemShutdownW(null))
            {
                return null;
            }

            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            return error == NativeMethods.ErrorNoShutdownInProgress ? null : Describe(error);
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
}

/// <summary>
/// Shows messages to the session at the physical screen (<see cref="SessionPicker"/>), with <c>WTSSendMessageW</c>,
/// which Windows Home has too, as 0001 decided.
/// </summary>
internal sealed partial class ScreenMessenger(ISessionApi sessions, ILogger logger) : IMessenger
{
    public const string Title = "PC Monitor";

    public MessageResult Show(string text, TimeSpan timeout)
    {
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

    [LoggerMessage(40, LogLevel.Warning, "Couldn't show a message on the screen: {Why}")]
    private static partial void LogFailed(ILogger logger, string why);
}
