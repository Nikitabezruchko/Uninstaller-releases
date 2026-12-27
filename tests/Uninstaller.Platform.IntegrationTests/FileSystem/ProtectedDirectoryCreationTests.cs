using System.Security.AccessControl;
using System.Security.Principal;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.FileSystem;

/// <summary>P-02 design §1: CreateNewProtectedDirectory creates the directory with the protected owner/DACL from the first
/// moment; GetEntrySecurity reads it back. Only inside the S-17 sandbox.</summary>
public sealed class ProtectedDirectoryCreationTests : SandboxTestBase
{
    private static readonly SecurityIdentifier Users = new(WellKnownSidType.BuiltinUsersSid, null);

    [Fact]
    [Trait("Elevation", "Required")]
    public void Elevated_CreatedWithProtectedAcl_OwnerAdministrators_OnlyAdministratorsCanWrite()
    {
        SandboxEnvironment.RequireElevation();
        var path = Path.Combine(Sandbox.Directory, "Data");

        Sandbox.FileSystem.CreateNewProtectedDirectory(path, grantUsersRead: true);

        var security = Sandbox.FileSystem.GetEntrySecurity(path)!;
        Assert.Equal("S-1-5-32-544", security.OwnerSid);
        Assert.True(security.OnlyAdministratorsCanWrite);
        Assert.True(security.DaclProtected);
        var acl = new DirectoryInfo(path).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, r => Assert.False(r.IsInherited));
        Assert.Contains(rules, r => r.IdentityReference.Equals(Users) && (r.FileSystemRights & FileSystemRights.Write) == 0);
    }

    [Fact]
    public void NotElevated_OwnerCannotBeSet_AccessDenied_NothingCreated()
    {
        if (SandboxEnvironment.IsElevated)
        {
            Assert.Skip("Runs only without elevation.");
        }

        var path = Path.Combine(Sandbox.Directory, "Data");

        var error = Assert.Throws<SystemIoException>(() => Sandbox.FileSystem.CreateNewProtectedDirectory(path, grantUsersRead: true));

        Assert.Equal(IoErrorKind.AccessDenied, error.Kind);
        Assert.False(Directory.Exists(path));
    }
}
