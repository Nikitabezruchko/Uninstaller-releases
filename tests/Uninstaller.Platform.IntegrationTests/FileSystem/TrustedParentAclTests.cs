using System.Security.AccessControl;
using System.Security.Principal;
using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests.FileSystem;

/// <summary>
/// F-053 R2-1: the "only trusted can change" flag of a parent folder. Built on in-memory ACLs (S-17: no real object is changed); the real
/// Program Files / AppData ACLs are checked by the operator (T-8).
/// </summary>
public sealed class TrustedParentAclTests
{
    private const int FullControl = 0x1F01FF;
    private const int ReadOnly = 0x1200A9;
    private static readonly SecurityIdentifier System = new("S-1-5-18");
    private static readonly SecurityIdentifier Admins = new("S-1-5-32-544");
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
    private static readonly SecurityIdentifier Users = new("S-1-5-32-545");
    private static readonly SecurityIdentifier CreatorOwner = new("S-1-3-0");

    private static RawAcl Acl(params (SecurityIdentifier Sid, int Mask, AceFlags Flags)[] entries)
    {
        var acl = new RawAcl(2, entries.Length);
        for (var i = 0; i < entries.Length; i++)
        {
            acl.InsertAce(i, new CommonAce(entries[i].Flags, AceQualifier.AccessAllowed, entries[i].Mask, entries[i].Sid, false, null));
        }

        return acl;
    }

    [Fact]
    public void ProgramFilesShape_TrustedInstallerAndInheritOnlyCreatorOwner_IsTrusted()
    {
        var acl = Acl((System, FullControl, AceFlags.None), (Admins, FullControl, AceFlags.None), (TrustedInstaller, FullControl, AceFlags.None),
            (Users, ReadOnly, AceFlags.None), (CreatorOwner, FullControl, AceFlags.ObjectInherit | AceFlags.ContainerInherit | AceFlags.InheritOnly));

        Assert.True(ProtectedDirectoryAcl.OnlyTrustedCanChange(acl));
    }

    [Fact]
    public void ExplicitUserWrite_EveryoneOrCreatorOwnerWithoutInheritOnly_IsNotTrusted()
    {
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(Acl((Admins, FullControl, AceFlags.None), (Users, 0x0002, AceFlags.None))));
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(Acl((Admins, FullControl, AceFlags.None), (new SecurityIdentifier("S-1-1-0"), FullControl, AceFlags.None))));
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(Acl((Admins, FullControl, AceFlags.None), (CreatorOwner, FullControl, AceFlags.None))));
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(Acl((Users, 0x10000 /* DELETE */, AceFlags.None))));
    }

    [Fact]
    public void NullDacl_UnknownEntryKind_AreNotTrusted()
    {
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(null));
        var unknown = new RawAcl(2, 1);
        unknown.InsertAce(0, new CustomAce(AceType.MaxDefinedAceType + 1, AceFlags.None, [0, 0, 0, 0]));
        Assert.False(ProtectedDirectoryAcl.OnlyTrustedCanChange(unknown));
    }
}
