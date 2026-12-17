using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>How a lockdown of the data folder went.</summary>
/// <param name="WasTrusted">It was already locked down, so its files were kept.</param>
/// <param name="Removed">How many entries were deleted from an untrusted folder.</param>
internal sealed record LockdownResult(bool Ok, bool WasTrusted, int Removed, string? Problem)
{
    public static LockdownResult Failed(string problem) => new(false, false, 0, problem);
}

/// <summary>What <see cref="IDataFolder.Verify"/> found.</summary>
internal enum FolderState
{
    /// <summary>Still locked down exactly as it should be.</summary>
    Locked,

    /// <summary>Its owner or permissions had changed, and have been set back. Its files were kept.</summary>
    Relocked,

    /// <summary>It is gone, or no longer a real folder (a link): it needs the full lockdown, and everything saving again.</summary>
    Replaced,

    /// <summary>It couldn't be checked or locked; see the problem.</summary>
    Failed,
}

internal sealed record FolderCheck(FolderState State, string? Problem = null);

/// <summary>The agent's data folder, behind an interface so the worker can be tested without changing permissions.</summary>
internal interface IDataFolder
{
    string Path { get; }

    /// <summary>Locks the folder down. Never throws: a failure is returned, and the caller tries again later.</summary>
    LockdownResult Secure();

    /// <summary>
    /// Checks, on a handle, that the folder is still a real folder locked down exactly as it should be, and sets its
    /// owner and permissions back if they have changed. Never deletes anything, and never throws.
    /// </summary>
    FolderCheck Verify();
}

/// <summary>
/// Locks down <c>C:\ProgramData\PCMonitor</c> before anything in it is read (docs/decisions/0003-agent-local-state.md).
/// Standard users can create folders in ProgramData, so the folder is never trusted just because it exists.
/// <list type="number">
/// <item>It is opened without following links, and checked on that handle to be a real folder. A link is deleted (the
/// link only) and a real folder created, then opened and checked again, since the link could be put back in between.
/// Security is only ever set through a handle that passed the check, so it can't land on whatever a link points to.
/// The handle doesn't share delete access, so the folder can't be renamed or swapped while it is held.</item>
/// <item>It is trusted only if it is already owned by Administrators with the protected SYSTEM and Administrators
/// only DACL.</item>
/// <item>The owner and DACL are set anyway, then read back.</item>
/// <item>If it wasn't trusted, everything in it that breaks the owner rule (<see cref="FileTrust"/>) is deleted: a
/// standard user can't make a file owned by SYSTEM or Administrators, so anything else was put there by someone else,
/// and a planted <c>pairing.json</c> would point the agent at another hub. The agent's own files are kept, so loosening
/// the folder's permissions before a restart can't make it forget its pairing and plan (#17). Only the <c>logs</c>
/// folder is kept as a folder. Links are deleted as links and files as names (a hard link's other names are
/// untouched), without following anything.</item>
/// </list>
/// </summary>
internal sealed class DataFolder(string path, FileTrust? trust = null) : IDataFolder
{
    /// <summary>Owner Administrators; a protected DACL giving SYSTEM and Administrators full control, inherited.</summary>
    public const string LockedSddl = "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)";

    private const int FileAll = 0x1F01FF;
    private const int MaxDepth = 32;

    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public static string DefaultPath { get; } = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "PCMonitor");

    public string Path { get; } = path;

    private FileTrust Trust { get; } = trust ?? FileTrust.Default;

    public LockdownResult Secure()
    {
        try
        {
            using var privileges = PrivilegeScope.Enable("SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege");
            using var root = OpenRealFolder(out var created);
            if (root is null)
            {
                return LockdownResult.Failed("it is still a link after being replaced");
            }

            var trusted = !created && IsLocked(ReadSecurity(root));
            WriteSecurity(root);
            if (!IsLocked(ReadSecurity(root)))
            {
                return LockdownResult.Failed("its permissions weren't what was set");
            }

            if (trusted)
            {
                return new LockdownResult(true, true, 0, null);
            }

            var removed = Prune(Path, 0);
            return Prune(Path, 0) > 0
                ? LockdownResult.Failed("something was added while it was being cleaned")
                : new LockdownResult(true, false, removed, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return LockdownResult.Failed(Describe(e));
        }
    }

    public FolderCheck Verify()
    {
        try
        {
            using var privileges = PrivilegeScope.Enable("SeBackupPrivilege", "SeRestorePrivilege", "SeTakeOwnershipPrivilege");
            using var root = Open(Path, NativeMethods.ReadControl | NativeMethods.WriteDac | NativeMethods.WriteOwner
                | NativeMethods.FileReadAttributes, NativeMethods.FileShareRead | NativeMethods.FileShareWrite);
            if (root is null || !IsRealFolder(Info(root)))
            {
                return new FolderCheck(FolderState.Replaced, root is null ? "it is gone" : "it isn't a real folder any more");
            }

            if (IsLocked(ReadSecurity(root)))
            {
                return new FolderCheck(FolderState.Locked);
            }

            WriteSecurity(root);
            return IsLocked(ReadSecurity(root))
                ? new FolderCheck(FolderState.Relocked)
                : new FolderCheck(FolderState.Failed, "its permissions weren't what was set");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return new FolderCheck(FolderState.Failed, Describe(e));
        }
    }

    /// <summary>
    /// Deletes everything in an untrusted folder that breaks the owner rule, without following links, and returns how
    /// many entries. Kept: files that pass the rule, and at the top the <c>logs</c> folder (itself owned by SYSTEM or
    /// Administrators), whose contents get the same treatment.
    /// </summary>
    private int Prune(string folder, int depth)
    {
        var removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            using var handle = Open(entry, NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.ReadControl
                | NativeMethods.WriteDac | NativeMethods.WriteOwner | NativeMethods.Synchronize,
                NativeMethods.FileShareRead | NativeMethods.FileShareWrite);
            if (handle is null)
            {
                continue; // already gone
            }

            if (IsRealFolder(Info(handle)))
            {
                var owner = ReadSecurity(handle).Owner;
                if (depth == 0 && System.IO.Path.GetFileName(entry) == "logs" && owner is not null && Trust.Owners.Contains(owner))
                {
                    WriteSecurity(handle); // it may still have the loosened folder's permissions
                    removed += Prune(entry, depth + 1);
                    continue;
                }

                removed += Empty(entry, depth + 1);
            }
            else if (Trust.Problem(handle) is null)
            {
                Trust.Relock(handle);
                continue;
            }

            DeleteByHandle(handle);
            removed++;
        }

        return removed;
    }

    /// <summary>
    /// Opens the folder itself, never what a link points to, and returns it only if it is a real folder. A link or a
    /// file in its place is deleted and a folder created, already locked, then checked again on a new handle. Returns
    /// null if it is still not a real folder.
    /// </summary>
    private SafeFileHandle? OpenRealFolder(out bool created)
    {
        created = false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var handle = Open(Path, NativeMethods.ReadControl | NativeMethods.WriteDac | NativeMethods.WriteOwner
                | NativeMethods.FileReadAttributes, NativeMethods.FileShareRead | NativeMethods.FileShareWrite);
            if (handle is null)
            {
                CreateLocked(Path);
                created = true;
                continue;
            }

            if (IsRealFolder(Info(handle)))
            {
                return handle;
            }

            handle.Dispose();
            if (attempt > 0)
            {
                return null;
            }

            DeleteEntry(Path);
            CreateLocked(Path);
            created = true;
        }

        return null;
    }

    /// <summary>Deletes everything inside <paramref name="folder"/>, without following links. Returns how many.</summary>
    private static int Empty(string folder, int depth)
    {
        if (depth > MaxDepth)
        {
            throw new IOException("The folder is nested too deeply");
        }

        var removed = 0;
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder).ToList())
        {
            using var handle = Open(entry, NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.Synchronize,
                NativeMethods.FileShareRead | NativeMethods.FileShareWrite);
            if (handle is null)
            {
                continue; // already gone
            }

            if (IsRealFolder(Info(handle)))
            {
                removed += Empty(entry, depth + 1);
            }

            DeleteByHandle(handle);
            removed++;
        }

        return removed;
    }

    private static void DeleteEntry(string entry)
    {
        using var handle = Open(entry, NativeMethods.Delete | NativeMethods.FileReadAttributes | NativeMethods.Synchronize,
            NativeMethods.FileShareRead | NativeMethods.FileShareWrite | NativeMethods.FileShareDelete);
        if (handle is not null)
        {
            DeleteByHandle(handle);
        }
    }

    /// <summary>
    /// Deletes the open entry itself: the link, not its target, or this one name of a file. POSIX semantics take the
    /// name away at once, even if something else still has the file open.
    /// </summary>
    private static unsafe void DeleteByHandle(SafeFileHandle handle)
    {
        var flags = NativeMethods.FileDispositionFlagDelete | NativeMethods.FileDispositionFlagPosixSemantics
            | NativeMethods.FileDispositionFlagIgnoreReadonlyAttribute;
        if (NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileDispositionInfoExClass, &flags, sizeof(uint)))
        {
            return;
        }

        byte delete = 1; // FILE_DISPOSITION_INFO, for file systems without the newer call
        if (!NativeMethods.SetFileInformationByHandle(handle, NativeMethods.FileDispositionInfoClass, &delete, sizeof(byte)))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Opens an entry itself (never what a link points to), or returns null if it doesn't exist.</summary>
    private static SafeFileHandle? Open(string entry, uint access, uint share)
    {
        var handle = NativeMethods.CreateFile(entry, access, share, IntPtr.Zero, NativeMethods.OpenExisting,
            NativeMethods.FileFlagOpenReparsePoint | NativeMethods.FileFlagBackupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        return error is NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound
            ? null
            : throw new Win32Exception(error);
    }

    private static NativeMethods.ByHandleFileInformation Info(SafeFileHandle handle) =>
        NativeMethods.GetFileInformationByHandle(handle, out var info)
            ? info
            : throw new Win32Exception(Marshal.GetLastPInvokeError());

    private static bool IsRealFolder(NativeMethods.ByHandleFileInformation info) =>
        (info.FileAttributes & NativeMethods.FileAttributeDirectory) != 0
        && (info.FileAttributes & NativeMethods.FileAttributeReparsePoint) == 0;

    /// <summary>Creates the folder already locked down, so there is no moment when others can add to it.</summary>
    private static unsafe void CreateLocked(string folder)
    {
        var descriptor = Locked();
        fixed (byte* sd = descriptor)
        {
            var attributes = new NativeMethods.SecurityAttributes
            {
                Length = (uint)sizeof(NativeMethods.SecurityAttributes),
                SecurityDescriptor = (IntPtr)sd,
            };
            if (!NativeMethods.CreateDirectory(folder, &attributes)
                && Marshal.GetLastPInvokeError() is var error and not NativeMethods.ErrorAlreadyExists)
            {
                throw new Win32Exception(error);
            }
        }
    }

    private static byte[] Locked()
    {
        var sd = new RawSecurityDescriptor(LockedSddl);
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static void WriteSecurity(SafeFileHandle handle)
    {
        // The DACL's "protected" flag comes from the descriptor, so inherited entries from ProgramData are dropped.
        if (!NativeMethods.SetKernelObjectSecurity(
                handle, NativeMethods.OwnerSecurityInformation | NativeMethods.DaclSecurityInformation, Locked()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    internal static RawSecurityDescriptor ReadSecurity(SafeFileHandle handle)
    {
        const uint what = NativeMethods.OwnerSecurityInformation | NativeMethods.DaclSecurityInformation;
        NativeMethods.GetKernelObjectSecurity(handle, what, null, 0, out var needed);
        var buffer = new byte[needed];
        return NativeMethods.GetKernelObjectSecurity(handle, what, buffer, needed, out _)
            ? new RawSecurityDescriptor(buffer, 0)
            : throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    /// <summary>
    /// Whether a descriptor is exactly the locked one: owner Administrators, and a protected DACL with only the two
    /// full-control entries for SYSTEM and Administrators (in either order), set here rather than inherited.
    /// </summary>
    internal static bool IsLocked(RawSecurityDescriptor sd)
    {
        ArgumentNullException.ThrowIfNull(sd);
        if (sd.Owner != AdministratorsSid
            || (sd.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0
            || (sd.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0
            || sd.DiscretionaryAcl is not { Count: 2 } acl)
        {
            return false;
        }

        var sids = new HashSet<SecurityIdentifier>();
        foreach (var ace in acl)
        {
            if (ace is not CommonAce { AceQualifier: AceQualifier.AccessAllowed, AccessMask: FileAll } allowed
                || allowed.AceFlags != (AceFlags.ObjectInherit | AceFlags.ContainerInherit))
            {
                return false;
            }

            sids.Add(allowed.SecurityIdentifier);
        }

        return sids.SetEquals([SystemSid, AdministratorsSid]);
    }

    private static string Describe(Exception e) => e switch
    {
        Win32Exception w => $"Windows error {w.NativeErrorCode} ({w.Message})",
        _ => $"{e.GetType().Name} ({e.Message})",
    };
}

/// <summary>Turns privileges on in the service's token for a while, and back to how they were afterwards.</summary>
internal sealed unsafe class PrivilegeScope : IDisposable
{
    private readonly IntPtr _token;
    private readonly List<NativeMethods.TokenPrivilege> _previous = [];

    private PrivilegeScope(IntPtr token) => _token = token;

    public static PrivilegeScope Enable(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                NativeMethods.TokenAdjustPrivileges | NativeMethods.TokenQuery, out var token))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        var scope = new PrivilegeScope(token);
        try
        {
            foreach (var name in names)
            {
                if (!NativeMethods.LookupPrivilegeValue(null, name, out var luid))
                {
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
                }

                var wanted = new NativeMethods.TokenPrivilege
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = NativeMethods.SePrivilegeEnabled,
                };
                NativeMethods.TokenPrivilege previous;
                var ok = NativeMethods.AdjustTokenPrivileges(
                    token, false, &wanted, (uint)sizeof(NativeMethods.TokenPrivilege), &previous, out _);
                var error = Marshal.GetLastPInvokeError();
                if (!ok || error == NativeMethods.ErrorNotAllAssigned)
                {
                    throw new Win32Exception(error, $"{name} isn't held (the agent must run as SYSTEM)");
                }

                scope._previous.Add(previous);
            }

            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (var previous in _previous)
        {
            var state = previous;
            if (state.PrivilegeCount > 0)
            {
                NativeMethods.AdjustTokenPrivileges(_token, false, &state, (uint)sizeof(NativeMethods.TokenPrivilege), null, out _);
            }
        }

        _previous.Clear();
        NativeMethods.CloseHandle(_token);
    }
}
