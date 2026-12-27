using System.Security.AccessControl;
using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.IntegrationTests.FileSystem;

/// <summary>F-003 AC-10 (FR-9): the protected directory of the quarantine — real ACLs, inside the S-17 sandbox only.</summary>
public sealed class WindowsFileSystemTests : SandboxTestBase
{
    [Fact]
    public void ReadChunks_StreamsTailAndStopsOnFalse()
    {
        var path = Path.Combine(Sandbox.Directory, "chunks.bin");
        var content = new byte[2 * 65536 + 17];
        new Random(42).NextBytes(content);
        File.WriteAllBytes(path, content);
        var lengths = new List<int>();
        Sandbox.FileSystem.ReadChunks(path, chunk =>
        {
            Assert.True(chunk.Span.SequenceEqual(content.AsSpan(lengths.Sum(), chunk.Length)));
            lengths.Add(chunk.Length);
            return true;
        });
        Assert.Equal([65536, 65536, 17], lengths);

        var calls = 0;
        Sandbox.FileSystem.ReadChunks(path, _ =>
        {
            calls++;
            return false;
        });
        Assert.Equal(1, calls);
    }

    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    [Fact]
    [Trait("Elevation", "Required")]
    public void CreateProtectedDirectory_DaclIsProtected_ExactlyThreeEntries()
    {
        SandboxEnvironment.RequireElevation();
        var path = Path.Combine(Sandbox.Directory, "Quarantine");

        Sandbox.FileSystem.CreateProtectedDirectory(path, grantUsersRead: true);

        AssertProtected(path, expectUsers: true);
    }

    [Fact]
    [Trait("Elevation", "Required")]
    public void CreateProtectedDirectory_Rewrites_ExistingDacl()
    {
        SandboxEnvironment.RequireElevation();
        var path = Path.Combine(Sandbox.Directory, "Existing");
        var child = Path.Combine(path, "Before");
        Directory.CreateDirectory(child);
        var original = Sddl(child);

        Sandbox.FileSystem.CreateProtectedDirectory(path, grantUsersRead: false);

        Assert.Equal(original, Sddl(child));

        AssertProtected(path, expectUsers: false);
    }

    [Fact]
    public void ApplyDaclByHandle_PreservesExistingChildrenAndProtectsNewOnes()
    {
        var path = Path.Combine(Sandbox.Directory, "Owned");
        var child = Path.Combine(path, "Before");
        Directory.CreateDirectory(child);
        var original = Sddl(child);
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!.Value;
        using var handle = Kernel32.CreateFile(path, Native.WriteDac | Native.WriteOwner, Native.FileShareAll,
            IntPtr.Zero, Native.OpenExisting, Native.FileFlagBackupSemantics, IntPtr.Zero);
        Assert.False(handle.IsInvalid);
        ProtectedDirectoryAcl.Apply(handle, $"O:{sid}D:P(A;OICI;FA;;;{sid})", path);
        Assert.Equal(original, Sddl(child));
        Assert.True(new DirectoryInfo(path).GetAccessControl().AreAccessRulesProtected);
        var future = Directory.CreateDirectory(Path.Combine(path, "After"));
        var inherited = future.GetAccessControl().GetAccessRules(false, true, typeof(SecurityIdentifier));
        Assert.Equal(identity.User, Assert.Single(inherited.Cast<FileSystemAccessRule>()).IdentityReference);
    }

    [Fact]
    public void CreateProtectedDirectory_NotElevated_AccessDenied_DaclUnchanged()
    {
        if (SandboxEnvironment.IsElevated)
        {
            Assert.Skip("Checks the non-elevated outcome; the process is elevated.");
        }

        var path = Path.Combine(Sandbox.Directory, "Existing");
        Directory.CreateDirectory(path);
        var before = Sddl(path);

        var e = Assert.Throws<SystemIoException>(() => Sandbox.FileSystem.CreateProtectedDirectory(path, grantUsersRead: true));

        Assert.Equal(IoErrorKind.AccessDenied, e.Kind);
        Assert.Equal(before, Sddl(path));
    }

    /// <summary>A failed replace leaves the target intact and removes the ".tmp" this call created (review R1-4).</summary>
    [Fact]
    public void WriteAllBytesAtomic_ReplaceFails_TargetIntact_CreatedTmpRemoved()
    {
        var path = Path.Combine(Sandbox.Directory, "journal.json");
        File.WriteAllBytes(path, [1, 2]);

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<SystemIoException>(() => Sandbox.FileSystem.WriteAllBytesAtomic(path, new byte[] { 3 }));
        }

        Assert.Equal([1, 2], File.ReadAllBytes(path));
        Assert.Null(RawSetup.GetAttributes(path + ".tmp"));
    }

    private static void AssertProtected(string path, bool expectUsers)
    {
        var security = new DirectoryInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        Assert.Equal(Administrators, security.GetOwner(typeof(SecurityIdentifier)));

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.All(rules, r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
        Assert.Equal(expectUsers ? 3 : 2, rules.Select(r => r.IdentityReference).Distinct().Count());
        Assert.Contains(rules, r => r.IdentityReference.Equals(System) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        Assert.Contains(rules, r => r.IdentityReference.Equals(Administrators) && r.FileSystemRights.HasFlag(FileSystemRights.FullControl));
        var users = rules.Where(r => r.IdentityReference.Equals(Users)).ToList();
        if (expectUsers)
        {
            Assert.NotEmpty(users);
            Assert.All(users, r => Assert.False(r.FileSystemRights.HasFlag(FileSystemRights.Write)));
            Assert.Contains(users, r => r.FileSystemRights.HasFlag(FileSystemRights.ReadAndExecute));
        }
        else
        {
            Assert.Empty(users);
        }
    }

    private static string Sddl(string path) =>
        new DirectoryInfo(path).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);
}
