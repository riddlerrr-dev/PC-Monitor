using System.Security.AccessControl;
using System.Security.Principal;

namespace PCMonitor.Agent.Tests;

/// <summary>
/// The data folder's lockdown, on temporary folders. These use the backup and restore privileges, so they need an
/// elevated process: CI runs them, and fails if it can't (see <see cref="ElevatedFactAttribute"/>).
/// </summary>
public sealed class DataFolderTests : IDisposable
{
    private readonly TempFolder _temp = new();

    private string Root => _temp.File("PCMonitor");

    private string Outside => _temp.File("outside");

    public void Dispose() => _temp.Dispose();

    private static string Sddl(FileSystemInfo entry) => entry switch
    {
        DirectoryInfo d => d.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access),
        FileInfo f => f.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access),
        _ => throw new ArgumentException("unknown entry", nameof(entry)),
    };

    private static void AssertLocked(string folder)
    {
        var sddl = Sddl(new DirectoryInfo(folder));
        Assert.True(DataFolder.IsLocked(new RawSecurityDescriptor(sddl)), $"not locked down: {sddl}");
    }

    /// <summary>A folder outside the data folder that links will point to, with a canary file in it.</summary>
    private (string Canary, string Linked, string CanarySddl, string FolderSddl) MakeOutside()
    {
        Directory.CreateDirectory(Outside);
        var canary = Path.Combine(Outside, "canary.txt");
        var linked = Path.Combine(Outside, "linked.txt");
        File.WriteAllText(canary, "canary");
        File.WriteAllText(linked, "linked");
        return (canary, linked, Sddl(new FileInfo(canary)), Sddl(new DirectoryInfo(Outside)));
    }

    private const string Users = "S-1-5-32-545";
    private const string Administrators = "S-1-5-32-544";

    /// <summary>Sets who owns an entry, as if someone else had made it (needs the restore privilege).</summary>
    private static void SetOwner(string path, string sid)
    {
        using var privileges = PrivilegeScope.Enable("SeRestorePrivilege");
        FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
        switch (entry)
        {
            case DirectoryInfo d:
                var ds = d.GetAccessControl();
                ds.SetOwner(new SecurityIdentifier(sid));
                d.SetAccessControl(ds);
                break;
            case FileInfo f:
                var fs = f.GetAccessControl();
                fs.SetOwner(new SecurityIdentifier(sid));
                f.SetAccessControl(fs);
                break;
        }
    }

    [ElevatedFact]
    public void AnUntrustedFolderIsLockedAndCleanedWithoutFollowingLinks()
    {
        Elevation.Require();
        var outside = MakeOutside();
        // As if Child had made the folder before the install, with full control, and planted things in it. What a
        // standard user makes is owned by them (here: Users).
        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
        File.WriteAllText(Path.Combine(Root, StateStore.PairingFile), "{\"host\": \"childs-own-hub\"}");
        File.WriteAllText(Path.Combine(Root, StateStore.RequestFile), "{}");
        File.WriteAllText(Path.Combine(Root, "sub", "file.txt"), "x");
        File.WriteAllText(Path.Combine(Root, "logs", "planted.txt"), "x");
        File.SetAttributes(Path.Combine(Root, "sub", "file.txt"), FileAttributes.ReadOnly);
        foreach (var planted in new[] { StateStore.PairingFile, StateStore.RequestFile, "sub", Path.Combine("sub", "file.txt"), Path.Combine("logs", "planted.txt") })
        {
            SetOwner(Path.Combine(Root, planted), Users);
        }

        // And what the agent wrote itself (owned by Administrators), which may have taken on the loosened permissions.
        File.WriteAllText(Path.Combine(Root, StateStore.PlanFile), "plan");
        File.WriteAllText(Path.Combine(Root, "logs", "agent.log"), "log");
        foreach (var own in new[] { StateStore.PlanFile, "logs", Path.Combine("logs", "agent.log") })
        {
            SetOwner(Path.Combine(Root, own), Administrators);
        }

        TestFiles.Cmd($"mklink /J \"{Path.Combine(Root, "junction")}\" \"{Outside}\"");
        TestFiles.Cmd($"mklink /J \"{Path.Combine(Root, "sub", "deeper")}\" \"{Outside}\"");
        TestFiles.Cmd($"mklink /H \"{Path.Combine(Root, "hard.txt")}\" \"{outside.Linked}\""); // owned by Administrators, but two names
        SetOwner(outside.Linked, Administrators);

        var result = new DataFolder(Root).Secure();

        Assert.True(result.Ok, result.Problem);
        Assert.False(result.WasTrusted);
        // pairing, request, sub with its file and junction, junction, hard.txt, logs\planted.txt
        Assert.Equal(8, result.Removed);
        Assert.Equal(["logs", StateStore.PlanFile], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName).Order());
        Assert.Equal(["agent.log"], Directory.GetFileSystemEntries(Path.Combine(Root, "logs")).Select(Path.GetFileName));
        AssertLocked(Root);
        AssertLocked(Path.Combine(Root, "logs"));
        // What was kept now has the locked permissions, whatever it had before.
        var kept = Sddl(new FileInfo(Path.Combine(Root, StateStore.PlanFile)));
        Assert.EndsWith("D:P(A;;FA;;;SY)(A;;FA;;;BA)", kept, StringComparison.Ordinal);
        // Nothing the links pointed to was touched: not deleted, not changed.
        Assert.Equal("canary", File.ReadAllText(outside.Canary));
        Assert.Equal("linked", File.ReadAllText(outside.Linked));
        Assert.Equal(outside.CanarySddl, Sddl(new FileInfo(outside.Canary)));
        Assert.Equal(outside.FolderSddl, Sddl(new DirectoryInfo(Outside)));
        Assert.Equal(2, Directory.GetFiles(Outside).Length);
    }

    [ElevatedFact]
    public void ALockedFolderVerifiesAsLocked()
    {
        Elevation.Require();
        var folder = new DataFolder(Root);
        Assert.True(folder.Secure().Ok);
        Assert.Equal(FolderState.Locked, folder.Verify().State);
    }

    [ElevatedFact]
    public void ALoosenedFolderIsLockedAgainWithItsFilesKept()
    {
        Elevation.Require();
        var folder = new DataFolder(Root);
        Assert.True(folder.Secure().Ok);
        File.WriteAllText(Path.Combine(Root, "kept.txt"), "x");
        var info = new DirectoryInfo(Root);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(Users), FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);

        Assert.Equal(FolderState.Relocked, folder.Verify().State);
        AssertLocked(Root);
        Assert.True(File.Exists(Path.Combine(Root, "kept.txt"))); // permissions only: nothing is emptied
        Assert.Equal(FolderState.Locked, folder.Verify().State);
    }

    [ElevatedFact]
    public void AFolderGoneOrReplacedByALinkIsReported()
    {
        Elevation.Require();
        var folder = new DataFolder(Root);
        Assert.True(folder.Secure().Ok);
        Directory.Delete(Root);
        Assert.Equal(FolderState.Replaced, folder.Verify().State);

        Directory.CreateDirectory(Outside);
        TestFiles.Cmd($"mklink /J \"{Root}\" \"{Outside}\"");
        Assert.Equal(FolderState.Replaced, folder.Verify().State);
        Assert.True(folder.Secure().Ok); // the full lockdown puts it right
        Assert.Equal(FolderState.Locked, folder.Verify().State);
    }

    [ElevatedFact]
    public void AFolderThatIsAJunctionIsReplacedByARealOne()
    {
        Elevation.Require();
        var outside = MakeOutside();
        TestFiles.Cmd($"mklink /J \"{Root}\" \"{Outside}\"");

        var result = new DataFolder(Root).Secure();

        Assert.True(result.Ok, result.Problem);
        Assert.False(result.WasTrusted);
        Assert.False(new DirectoryInfo(Root).Attributes.HasFlag(FileAttributes.ReparsePoint));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
        AssertLocked(Root);
        Assert.Equal("canary", File.ReadAllText(outside.Canary));
        Assert.Equal(outside.FolderSddl, Sddl(new DirectoryInfo(Outside)));
        Assert.Equal(outside.CanarySddl, Sddl(new FileInfo(outside.Canary)));
    }

    [ElevatedFact]
    public void AFileInPlaceOfTheFolderIsReplaced()
    {
        Elevation.Require();
        File.WriteAllText(Root, "not a folder");
        var result = new DataFolder(Root).Secure();
        Assert.True(result.Ok, result.Problem);
        Assert.True(Directory.Exists(Root));
        AssertLocked(Root);
    }

    [ElevatedFact]
    public void AMissingFolderIsCreatedLockedDown()
    {
        Elevation.Require();
        var result = new DataFolder(Root).Secure();
        Assert.True(result.Ok, result.Problem);
        Assert.False(result.WasTrusted);
        Assert.Equal(0, result.Removed);
        AssertLocked(Root);
    }

    [ElevatedFact]
    public void ATrustedFolderKeepsItsFiles()
    {
        Elevation.Require();
        Assert.True(new DataFolder(Root).Secure().Ok);
        var store = TestFiles.Store(Root);
        store.SavePairing(StateStoreTests.SamplePairing());
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
        File.WriteAllText(Path.Combine(Root, "logs", "agent.log"), "log");

        var result = new DataFolder(Root).Secure();

        Assert.True(result.Ok, result.Problem);
        Assert.True(result.WasTrusted);
        Assert.Equal(StateStoreTests.SamplePairing(), store.LoadPairing(out _));
        Assert.True(File.Exists(Path.Combine(Root, "logs", "agent.log")));
        AssertLocked(Root);
    }

    [ElevatedFact]
    public void FilesSavedInTheLockedFolderGetTheLockedPermissions()
    {
        Elevation.Require();
        Assert.True(new DataFolder(Root).Secure().Ok);
        new StateStore(Root).SavePairing(StateStoreTests.SamplePairing());
        var acl = new FileInfo(Path.Combine(Root, StateStore.PairingFile)).GetAccessControl();
        var rules = acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.Equal(["S-1-5-18", "S-1-5-32-544"], rules.Select(r => r.IdentityReference.Value).Distinct().Order());
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.True(acl.AreAccessRulesProtected);
    }

    [Fact]
    public void OnlyTheExactLockedDescriptorIsTrusted()
    {
        Assert.True(DataFolder.IsLocked(new RawSecurityDescriptor(DataFolder.LockedSddl)));
        Assert.True(DataFolder.IsLocked(new RawSecurityDescriptor("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)")));
        string[] untrusted =
        [
            "O:SYD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", // owner not Administrators
            "O:BAD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", // not protected: inherits from ProgramData
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FA;;;BU)", // users can write
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BU)", // users instead of Administrators
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BA)", // read only
            "O:BAD:P(A;OICI;FA;;;SY)(D;OICI;FA;;;BA)", // deny
            "O:BAD:P(A;OICIID;FA;;;SY)(A;OICIID;FA;;;BA)", // inherited entries
            "O:BAD:P", // empty DACL
            "O:BA", // no DACL at all
        ];
        Assert.All(untrusted, sddl => Assert.False(DataFolder.IsLocked(new RawSecurityDescriptor(sddl)), sddl));
    }

    [Fact]
    public void WithoutPrivilegesItFailsWithoutThrowing()
    {
        if (Elevation.IsElevated)
        {
            return; // covered by the tests above
        }

        var result = new DataFolder(Root).Secure();
        Assert.False(result.Ok);
        Assert.NotNull(result.Problem);
        Assert.False(Directory.Exists(Root));
    }
}
