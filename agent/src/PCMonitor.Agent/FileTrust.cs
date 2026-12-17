using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using PCMonitor.Agent.Native;

namespace PCMonitor.Agent;

/// <summary>A file in the data folder that broke the owner rule, so it wasn't read.</summary>
internal sealed class UntrustedFileException(string reason) : IOException(reason);

/// <summary>
/// The owner rule for every file the agent reads from its data folder (docs/decisions/0004-agent-enforcement.md). A
/// file is read only if, checked on the handle it is read through, it is a regular file (not a link of any kind, not a
/// folder) with exactly one name, owned by SYSTEM or Administrators. A standard user can't make a file owned by either,
/// so even if they could write to the folder (for example through a handle kept from before it was locked), anything
/// they put there is ignored. The one-name check stops a hard link to some other administrator-owned file that the
/// user can write to.
/// <para>Every file the agent writes gets the locked permissions explicitly rather than inheriting the folder's, so a
/// file written while the folder's permissions were loosened doesn't let anyone else change it.</para>
/// </summary>
internal sealed class FileTrust
{
    /// <summary>SYSTEM and Administrators full control, protected: never inherited from the folder.</summary>
    public const string FileSddl = "D:P(A;;FA;;;SY)(A;;FA;;;BA)";

    private readonly byte[] _newFileDescriptor;

    public FileTrust(IEnumerable<SecurityIdentifier> owners, string newFileSddl)
    {
        Owners = owners.ToHashSet();
        var sd = new RawSecurityDescriptor(newFileSddl);
        _newFileDescriptor = new byte[sd.BinaryLength];
        sd.GetBinaryForm(_newFileDescriptor, 0);
    }

    public static FileTrust Default { get; } = new(
        [new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)],
        FileSddl);

    public IReadOnlySet<SecurityIdentifier> Owners { get; }

    /// <summary>Opens a file to read it, if it passes the rule. Null if there is no file; throws if it breaks the rule.</summary>
    public SafeFileHandle? OpenForReading(string path)
    {
        // Without FILE_FLAG_BACKUP_SEMANTICS a folder can't be opened, and with OPEN_REPARSE_POINT a link is opened as
        // itself, never followed.
        var handle = NativeMethods.CreateFile(path, NativeMethods.GenericRead | NativeMethods.ReadControl,
            NativeMethods.FileShareRead, IntPtr.Zero, NativeMethods.OpenExisting, NativeMethods.FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return error switch
            {
                NativeMethods.ErrorFileNotFound or NativeMethods.ErrorPathNotFound => null,
                NativeMethods.ErrorAccessDenied => throw new UntrustedFileException("it can't be opened as a file (a folder, or no access)"),
                _ => throw new IOException($"Windows error {error}", new Win32Exception(error)),
            };
        }

        try
        {
            if (Problem(handle) is { } problem)
            {
                throw new UntrustedFileException(problem);
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Why the open file breaks the rule, or null if it doesn't.</summary>
    public string? Problem(SafeFileHandle handle)
    {
        if (!NativeMethods.GetFileInformationByHandle(handle, out var info))
        {
            throw new IOException("Couldn't read the file's details", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        if ((info.FileAttributes & NativeMethods.FileAttributeReparsePoint) != 0)
        {
            return "it is a link";
        }

        if ((info.FileAttributes & NativeMethods.FileAttributeDirectory) != 0)
        {
            return "it is a folder";
        }

        if (info.NumberOfLinks != 1)
        {
            return "it has more than one name (a hard link)";
        }

        var owner = DataFolder.ReadSecurity(handle).Owner;
        return owner is not null && Owners.Contains(owner) ? null : "it isn't owned by SYSTEM or Administrators";
    }

    /// <summary>
    /// Gives an open file the locked permissions (the handle needs WRITE_DAC). Used for the files kept when an untrusted
    /// folder is locked down: one written while the folder was loosened may have taken on permissions that let others
    /// change it.
    /// </summary>
    public void Relock(SafeFileHandle handle)
    {
        if (!NativeMethods.SetKernelObjectSecurity(handle, NativeMethods.DaclSecurityInformation, _newFileDescriptor))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    /// <summary>Creates a new file with the locked permissions; fails if anything already has that name.</summary>
    public unsafe SafeFileHandle CreateNew(string path)
    {
        fixed (byte* sd = _newFileDescriptor)
        {
            var attributes = new NativeMethods.SecurityAttributes
            {
                Length = (uint)sizeof(NativeMethods.SecurityAttributes),
                SecurityDescriptor = (IntPtr)sd,
            };
            var handle = NativeMethods.CreateFile(path, NativeMethods.GenericWrite, 0, (IntPtr)(&attributes),
                NativeMethods.CreateNew, NativeMethods.FileAttributeNormal | NativeMethods.FileFlagWriteThrough, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new IOException($"Couldn't create {System.IO.Path.GetFileName(path)}", new Win32Exception(error));
            }

            return handle;
        }
    }
}
