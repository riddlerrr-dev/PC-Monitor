using System.Runtime.InteropServices;

namespace PCMonitor.Agent.Native;

/// <summary>Win32 declarations for noticing the screen turning on and off (Modern Standby).</summary>
internal static partial class NativeMethods
{
    /// <summary>GUID_CONSOLE_DISPLAY_STATE: the console screen is off (0), on (1) or dimmed (2).</summary>
    public static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    public const uint DeviceNotifyCallback = 2; // DEVICE_NOTIFY_CALLBACK
    public const uint PbtPowerSettingChange = 0x8013; // PBT_POWERSETTINGCHANGE

    // SYSTEM_POWER_CAPABILITIES is 76 bytes; AoAc ("always on, always connected", Modern Standby) is at byte 20.
    public const int PowerCapabilitiesSize = 76;
    public const int PowerCapabilitiesAoAcOffset = 20;

    // POWERBROADCAST_SETTING: GUID PowerSetting (16 bytes), DWORD DataLength, then the data.
    public const int PowerSettingDataLengthOffset = 16;
    public const int PowerSettingDataOffset = 20;

    [LibraryImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    public static unsafe partial bool GetPwrCapabilities(byte* capabilities);

    /// <summary>
    /// With <see cref="DeviceNotifyCallback"/>, <paramref name="recipient"/> is a DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    /// (the callback, then its context). Returns a Win32 error code: 0 on success. Windows calls the callback once
    /// straight away with the current value.
    /// </summary>
    [LibraryImport("powrprof.dll")]
    public static unsafe partial uint PowerSettingRegisterNotification(
        Guid* settingGuid, uint flags, void* recipient, out IntPtr registrationHandle);

    [LibraryImport("powrprof.dll")]
    public static partial uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    public const uint EvtQueryChannelPath = 0x1;
    public const uint EvtQueryReverseDirection = 0x200;

    /// <summary>Queries a Windows event log. Returns a handle to close with <see cref="EvtClose"/>, or zero.</summary>
    [LibraryImport("wevtapi.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr EvtQuery(IntPtr session, string path, string query, uint flags);

    /// <summary>The next event (one asked for), waiting at most <paramref name="timeout"/> milliseconds.</summary>
    [LibraryImport("wevtapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EvtNext(IntPtr resultSet, uint eventsSize, out IntPtr events, uint timeout, uint flags, out uint returned);

    [LibraryImport("wevtapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EvtClose(IntPtr handle);
}
