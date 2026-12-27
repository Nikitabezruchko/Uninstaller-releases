using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Quarantine;

/// <summary>F-038 on the real file system: the quarantine root is a folder inside the S-17 sandbox (never a real quarantine).</summary>
public sealed class QuarantineStoreIntegrationTests : SandboxTestBase
{
    private static readonly QuarantineSessionInfo Info =
        new(new QuarantineProgram("Vendor App", "1.0", "Vendor", "reg:Vendor"), IsAdditionalTarget: false, QuarantineMode.Quarantine);

    private string Root => Path.Combine(Sandbox.Directory, "Q");

    /// <summary>NFR-2: opening the operation and writing Planned with the flush — at most 50 ms per item on a local disk.</summary>
    [Fact]
    [Trait("Elevation", "Required")]
    public void Plan_FlushedPlanned_AtMost50MsPerItem_NFR2()
    {
        SandboxEnvironment.RequireElevation();
        var session = CreateStore().OpenSession(Info);
        var source = Path.Combine(Sandbox.Directory, "source.txt");
        Assert.NotNull(session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, source, QuarantineSlotKind.Files, 1)).Item);

        const int count = 20;
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            Assert.NotNull(session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, source + i, QuarantineSlotKind.Files, 1)).Item);
        }

        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds <= 50 * count, $"{watch.ElapsedMilliseconds} ms for {count} items");
    }

    /// <summary>AC-2: the root has no inheritance, only SYSTEM and Administrators (full control), owner Administrators — a
    /// standard user has no entry at all, so cannot read, create or change anything in it.</summary>
    [SandboxFact]
    public void CreatedRoot_AclOnlySystemAndAdministrators_OwnerAdministrators_AC2()
    {
        SandboxEnvironment.RequireElevation();
        var session = CreateStore().OpenSession(Info);

        Assert.NotNull(session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, Path.Combine(Sandbox.Directory, "a.txt"), QuarantineSlotKind.Files, 1)).Item);

        var acl = new DirectoryInfo(Root).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        Assert.Equal(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), acl.GetOwner(typeof(SecurityIdentifier)));
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
        Assert.All(rules, rule =>
        {
            Assert.False(rule.IsInherited);
            Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
            Assert.True(((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.LocalSystemSid)
                        || ((SecurityIdentifier)rule.IdentityReference).IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
            Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights & FileSystemRights.FullControl);
        });
        var attributes = File.GetAttributes(Root);
        Assert.True(attributes.HasFlag(FileAttributes.Hidden) && attributes.HasFlag(FileAttributes.System));
        Assert.True(File.Exists(Path.Combine(Root, QuarantineMarker.FileName)));
    }

    private QuarantineStore CreateStore()
    {
        var settings = Substitute.For<ISettingsStore>();
        var guard = Substitute.For<ISafetyGuard>();
        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        return new QuarantineStore(
            Sandbox.FileSystem, Sandbox.Registry, Sandbox.Environment, settings, guard, journal, TimeProvider.System, [], NullLogger<QuarantineStore>.Instance, _ => Root);
    }
}
