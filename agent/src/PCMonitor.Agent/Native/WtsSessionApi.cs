using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PCMonitor.Agent.Native;

/// <summary>Sessions and messages through the Windows Terminal Services API, which Windows Home has too.</summary>
internal sealed class WtsSessionApi : ISessionApi
{
    private static readonly IntPtr CurrentServer = IntPtr.Zero;

    public uint ConsoleSessionId() => NativeMethods.WTSGetActiveConsoleSessionId();

    public unsafe IReadOnlyList<SessionInfo> ListSessions()
    {
        if (!NativeMethods.WTSEnumerateSessionsW(CurrentServer, 0, 1, out var buffer, out var count))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        try
        {
            var items = (NativeMethods.WtsSessionInfo*)buffer;
            var sessions = new List<SessionInfo>((int)count);
            for (var i = 0; i < count; i++)
            {
                var id = items[i].SessionId;
                sessions.Add(new SessionInfo(id, (SessionState)items[i].State, UserName(id)));
            }

            return sessions;
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buffer);
        }
    }

    public int SendMessage(uint sessionId, string title, string message, int timeoutSeconds)
    {
        const uint style = NativeMethods.MbOk | NativeMethods.MbIconInformation
            | NativeMethods.MbSetForeground | NativeMethods.MbTopmost;
        var sent = NativeMethods.WTSSendMessageW(
            CurrentServer,
            sessionId,
            title,
            (uint)(title.Length * sizeof(char)),
            message,
            (uint)(message.Length * sizeof(char)),
            style,
            timeout: (uint)Math.Max(1, timeoutSeconds),
            out _,
            wait: false);
        return sent ? 0 : Marshal.GetLastPInvokeError();
    }

    private static string UserName(uint sessionId)
    {
        if (!NativeMethods.WTSQuerySessionInformationW(
                CurrentServer, sessionId, NativeMethods.WtsUserName, out var buffer, out _))
        {
            return "";
        }

        try
        {
            return Marshal.PtrToStringUni(buffer) ?? "";
        }
        finally
        {
            NativeMethods.WTSFreeMemory(buffer);
        }
    }
}
