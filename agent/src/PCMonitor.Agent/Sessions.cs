namespace PCMonitor.Agent;

/// <summary>A Windows session's connection state (<c>WTS_CONNECTSTATE_CLASS</c>).</summary>
internal enum SessionState
{
    Active = 0,
    Connected = 1,
    ConnectQuery = 2,
    Shadow = 3,
    Disconnected = 4,
    Idle = 5,
    Listen = 6,
    Reset = 7,
    Down = 8,
    Init = 9,
}

/// <summary>One Windows session. <paramref name="UserName"/> is empty when nobody is signed in to it.</summary>
internal sealed record SessionInfo(uint Id, SessionState State, string UserName);

/// <summary>The Windows calls the agent needs for sessions, behind an interface so the rules can be tested.</summary>
internal interface ISessionApi
{
    /// <summary>The session attached to the physical screen, or <see cref="SessionPicker.NoConsoleSession"/>.</summary>
    uint ConsoleSessionId();

    IReadOnlyList<SessionInfo> ListSessions();

    /// <summary>Whether the session's screen is locked. False if Windows can't say.</summary>
    bool IsLocked(uint sessionId);

    /// <summary>
    /// Shows a message box in a session without waiting for it to be closed; it closes itself after
    /// <paramref name="timeoutSeconds"/>. Returns the Win32 error, or 0.
    /// </summary>
    int SendMessage(uint sessionId, string title, string message, int timeoutSeconds);
}

/// <summary>
/// Decides who sees a message (docs/decisions/0001-windows-agent.md, "Which session"): the person at the physical
/// screen, and only if someone is signed in there. Disconnected sessions (fast user switching) and Remote Desktop
/// sessions are left out.
/// </summary>
internal static class SessionPicker
{
    /// <summary>What <c>WTSGetActiveConsoleSessionId</c> returns while no session is attached to the screen.</summary>
    public const uint NoConsoleSession = 0xFFFFFFFF;

    public static SessionInfo? AtScreen(IEnumerable<SessionInfo> sessions, uint consoleSessionId)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        if (consoleSessionId == NoConsoleSession)
        {
            return null;
        }

        var session = sessions.FirstOrDefault(s => s.Id == consoleSessionId);
        return session is { State: SessionState.Active } && !string.IsNullOrWhiteSpace(session.UserName)
            ? session
            : null;
    }
}
