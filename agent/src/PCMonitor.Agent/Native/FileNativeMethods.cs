using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PCMonitor.Agent.Native;

/// <summary>Win32 declarations for files, security descriptors and privileges, used by the data folder's lockdown.</summary>
internal static partial class NativeMethods
{
    // Access rights
    public const uint FileListDirectory = 0x0001;
    public const uint FileReadAttributes = 0x0080;
    public const uint Delete = 0x0001_0000;
    public const uint ReadControl = 0x0002_0000;
    public const uint WriteDac = 0x0004_0000;
    public const uint WriteOwner = 0x0008_0000;
    public const uint Synchronize = 0x0010_0000;

    // Share modes and creation
    public const uint FileShareRead = 0x1;
    public const uint FileShareWrite = 0x2;
    public const uint FileShareDelete = 0x4;
    public const uint CreateNew = 1;
    public const uint OpenExisting = 3;
    public const uint GenericRead = 0x8000_0000;
    public const uint GenericWrite = 0x4000_0000;
    public const uint FileAttributeNormal = 0x80;
    public const uint FileFlagWriteThrough = 0x8000_0000;

    // Flags: open the link itself rather than what it points to; allow folders, and use backup and restore rights.
    public const uint FileFlagOpenReparsePoint = 0x0020_0000;
    public const uint FileFlagBackupSemantics = 0x0200_0000;

    // Attributes
    public const uint FileAttributeDirectory = 0x10;
    public const uint FileAttributeReparsePoint = 0x400;

    // SECURITY_INFORMATION
    public const uint OwnerSecurityInformation = 0x1;
    public const uint DaclSecurityInformation = 0x4;

    // FILE_INFO_BY_HANDLE_CLASS and FILE_DISPOSITION_INFO_EX flags
    public const int FileDispositionInfoClass = 4;
    public const int FileDispositionInfoExClass = 21;
    public const uint FileDispositionFlagDelete = 0x1;
    public const uint FileDispositionFlagPosixSemantics = 0x2;
    public const uint FileDispositionFlagIgnoreReadonlyAttribute = 0x10;

    // MoveFileEx
    public const uint MoveFileReplaceExisting = 0x1;
    public const uint MoveFileWriteThrough = 0x8;

    // Tokens and privileges
    public const uint TokenAdjustPrivileges = 0x20;
    public const uint TokenQuery = 0x8;
    public const uint SePrivilegeEnabled = 0x2;

    // Errors
    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorAccessDenied = 5;
    public const int ErrorAlreadyExists = 183;
    public const int ErrorInsufficientBuffer = 122;
    public const int ErrorNotAllAssigned = 1300;

    // GetSystemMetrics: 0 normal start, 1 Safe Mode, 2 Safe Mode with Networking.
    public const int SmCleanBoot = 67;

    [StructLayout(LayoutKind.Sequential)]
    public struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SecurityAttributes
    {
        public uint Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Luid
    {
        public uint LowPart;
        public int HighPart;
    }

    /// <summary>TOKEN_PRIVILEGES with room for one privilege.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TokenPrivilege
    {
        public uint PrivilegeCount;
        public Luid Luid;
        public uint Attributes;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition,
        uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateDirectoryW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool CreateDirectory(string pathName, SecurityAttributes* securityAttributes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool SetFileInformationByHandle(
        SafeFileHandle file, int informationClass, void* information, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool MoveFileExW(string existingFileName, string newFileName, uint flags);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetKernelObjectSecurity(
        SafeFileHandle handle, uint requestedInformation, byte[]? securityDescriptor, uint length, out uint lengthNeeded);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetKernelObjectSecurity(
        SafeFileHandle handle, uint securityInformation, byte[] securityDescriptor);

    [LibraryImport("kernel32.dll")]
    public static partial IntPtr GetCurrentProcess();

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool LookupPrivilegeValue(string? systemName, string name, out Luid luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static unsafe partial bool AdjustTokenPrivileges(
        IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, TokenPrivilege* newState, uint bufferLength,
        TokenPrivilege* previousState, out uint returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CloseHandle(IntPtr handle);

    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetrics(int index);
}
