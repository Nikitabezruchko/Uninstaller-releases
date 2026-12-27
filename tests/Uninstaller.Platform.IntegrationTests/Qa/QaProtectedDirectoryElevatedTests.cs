using System.Security.AccessControl;
using System.Security.Principal;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-17: updating the directory DACL must preserve existing children and external names of their hard links.
/// Requires elevation (owner = Administrators): skipped otherwise; run manually from an elevated terminal (see test-report-1).
/// </summary>
public sealed class QaProtectedDirectoryElevatedTests : SandboxTestBase
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private string P(string relative) => Path.Combine(Sandbox.Directory, relative);

    [Fact]
    [Trait("Elevation", "Required")]
    public void CreateProtectedDirectory_RewriteExisting_LinkTargetsUntouched()
    {
        SandboxEnvironment.RequireElevation();
        var dir = P("Existing");
        var victim = P("victim");
        var victimFile = P("victimfile.txt");
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(victim, "sub"));
        File.WriteAllBytes(Path.Combine(victim, "keep.txt"), [1]);
        File.WriteAllBytes(Path.Combine(victim, @"sub\deep.txt"), [1]);
        File.WriteAllBytes(victimFile, [2]);
        File.WriteAllBytes(Path.Combine(dir, "plain.txt"), [3]);
        RawSetup.CreateJunction(Path.Combine(dir, "j"), victim);
        Directory.CreateSymbolicLink(RawSetup.Extended(Path.Combine(dir, "s")), victim);
        File.CreateSymbolicLink(RawSetup.Extended(Path.Combine(dir, "fs.txt")), victimFile);
        string[] watched = [Path.Combine(dir, "plain.txt"), victim, Path.Combine(victim, "sub"), Path.Combine(victim, "keep.txt"), Path.Combine(victim, @"sub\deep.txt"), victimFile];
        var before = watched.ToDictionary(p => p, Sddl);

        Sandbox.FileSystem.CreateProtectedDirectory(dir, grantUsersRead: true);

        foreach (var path in watched)
        {
            Assert.True(before[path] == Sddl(path), $"The DACL of the link target '{path}' changed:{System.Environment.NewLine}{before[path]}{System.Environment.NewLine}{Sddl(path)}");
        }

        // Future children still inherit the protected DACL.
        var future = Path.Combine(dir, "future.txt");
        File.WriteAllBytes(future, [4]);
        var plain = InheritedIdentities(future);
        Assert.Subset(new HashSet<IdentityReference> { SystemSid, AdministratorsSid, new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null) }, plain);
        Assert.Contains(SystemSid, plain);
    }

    /// <summary>A hard link shares its ACL with the other name. Neither may change.</summary>
    [Fact]
    [Trait("Elevation", "Required")]
    public void CreateProtectedDirectory_RewriteExisting_HardLinkedFile_InheritedEntriesUnchanged()
    {
        SandboxEnvironment.RequireElevation();
        var dir = P("Existing");
        var foreign = P("other-program.dat");
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(foreign, [5]);
        QaRaw.CreateHardLink(Path.Combine(dir, "h.dat"), foreign);
        var user = WindowsIdentity.GetCurrent().User!;
        var before = Sddl(foreign);
        var explicitBefore = ExplicitSddlRules(foreign);
        Assert.Contains(user, InheritedIdentities(foreign));

        Sandbox.FileSystem.CreateProtectedDirectory(dir, grantUsersRead: false);

        var inheritedAfter = InheritedIdentities(foreign);
        Assert.Contains(user, inheritedAfter);
        Assert.Equal(before, Sddl(foreign));
        Assert.Equal(explicitBefore, ExplicitSddlRules(foreign));
        Assert.Equal([5], File.ReadAllBytes(foreign));
    }

    private static string Sddl(string path) =>
        (Directory.Exists(path) ? (FileSystemSecurity)new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl())
        .GetSecurityDescriptorSddlForm(AccessControlSections.Access | AccessControlSections.Owner);

    private static HashSet<IdentityReference> InheritedIdentities(string path) =>
        new FileInfo(path).GetAccessControl()
            .GetAccessRules(includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => r.IdentityReference)
            .ToHashSet();

    private static List<string> ExplicitSddlRules(string path) =>
        new FileInfo(path).GetAccessControl()
            .GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Select(r => $"{r.IdentityReference}|{r.AccessControlType}|{r.FileSystemRights}")
            .Order(StringComparer.Ordinal)
            .ToList();
}
