using System.Runtime.InteropServices;

namespace PCMonitor.Agent.Native;

/// <summary>Win32 declarations. <c>LibraryImport</c> generates the marshalling at build time, so it works with Native AOT.</summary>
internal static partial class NativeMethods
{
    public const int WtsUserName = 5; // WTS_INFO_CLASS.WTSUserName
    public const int WtsSessionInfoEx = 25; // WTS_INFO_CLASS.WTSSessionInfoEx: a WTSINFOEXW

    // WTSINFOEXW: DWORD Level, then the union of WTSINFOEX_LEVEL1_W, 8-byte aligned (it holds LARGE_INTEGERs):
    // ULONG SessionId (8), WTS_CONNECTSTATE_CLASS SessionState (12), LONG SessionFlags (16).
    public const int WtsInfoExSessionFlagsOffset = 16;
    public const int WtsSessionStateLock = 0; // WTS_SESSIONSTATE_LOCK (on Windows 7 the values were swapped)

    public const uint MbOk = 0x0;
    public const uint MbIconInformation = 0x40;
    public const uint MbSetForeground = 0x10000;
    public const uint MbTopmost = 0x40000;

    [StructLayout(LayoutKind.Sequential)]
    public struct WtsSessionInfo
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [LibraryImport("kernel32.dll")]
    public static partial uint WTSGetActiveConsoleSessionId();

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSEnumerateSessionsW(
        IntPtr server, uint reserved, uint version, out IntPtr sessions, out uint count);

    [LibraryImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSQuerySessionInformationW(
        IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out uint bytesReturned);

    [LibraryImport("wtsapi32.dll")]
    public static partial void WTSFreeMemory(IntPtr memory);

    // Title and message lengths are in bytes. With wait = false the call returns at once (response = IDASYNC).
    [LibraryImport("wtsapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WTSSendMessageW(
        IntPtr server,
        uint sessionId,
        string title,
        uint titleLength,
        string message,
        uint messageLength,
        uint style,
        uint timeout,
        out int response,
        [MarshalAs(UnmanagedType.Bool)] bool wait);
}
