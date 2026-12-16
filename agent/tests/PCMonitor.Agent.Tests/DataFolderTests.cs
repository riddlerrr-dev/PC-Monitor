using System.Security.AccessControl;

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

    [ElevatedFact]
    public void AnUntrustedFolderIsLockedAndEmptiedWithoutFollowingLinks()
    {
        Elevation.Require();
        var outside = MakeOutside();
        // As if Child had made the folder before the install, with full control, and planted things in it.
        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        File.WriteAllText(Path.Combine(Root, StateStore.PairingFile), "{\"host\": \"childs-own-hub\"}");
        File.WriteAllText(Path.Combine(Root, StateStore.RequestFile), "{}");
        File.WriteAllText(Path.Combine(Root, "sub", "file.txt"), "x");
        File.SetAttributes(Path.Combine(Root, "sub", "file.txt"), FileAttributes.ReadOnly);
        TestFiles.Cmd($"mklink /J \"{Path.Combine(Root, "junction")}\" \"{Outside}\"");
        TestFiles.Cmd($"mklink /J \"{Path.Combine(Root, "sub", "deeper")}\" \"{Outside}\"");
        TestFiles.Cmd($"mklink /H \"{Path.Combine(Root, "hard.txt")}\" \"{outside.Linked}\"");

        var result = new DataFolder(Root).Secure();

        Assert.True(result.Ok, result.Problem);
        Assert.False(result.WasTrusted);
        Assert.Empty(Directory.GetFileSystemEntries(Root));
        AssertLocked(Root);
        // Nothing the links pointed to was touched: not deleted, not changed, and its permissions kept.
        Assert.Equal("canary", File.ReadAllText(outside.Canary));
        Assert.Equal("linked", File.ReadAllText(outside.Linked));
        Assert.Equal(outside.CanarySddl, Sddl(new FileInfo(outside.Canary)));
        Assert.Equal(outside.FolderSddl, Sddl(new DirectoryInfo(Outside)));
        Assert.Equal(2, Directory.GetFiles(Outside).Length);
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
        var store = new StateStore(Root);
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
    public void FilesSavedInTheLockedFolderInheritItsPermissions()
    {
        Elevation.Require();
        Assert.True(new DataFolder(Root).Secure().Ok);
        new StateStore(Root).SavePairing(StateStoreTests.SamplePairing());
        var acl = new FileInfo(Path.Combine(Root, StateStore.PairingFile)).GetAccessControl();
        var sids = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Select(r => r.IdentityReference.Value).Distinct().Order().ToList();
        Assert.Equal(["S-1-5-18", "S-1-5-32-544"], sids);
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
