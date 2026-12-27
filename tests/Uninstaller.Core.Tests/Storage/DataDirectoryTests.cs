using Uninstaller.Core.Abstractions;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Storage.StorageWorld;

namespace Uninstaller.Core.Tests.Storage;

/// <summary>F-004 FR-2, FR-3 (AC-3, AC-4, AC-5) and design §2 (P-01 safety-1 О-1: a pre-created foreign directory is hostile).</summary>
public sealed class DataDirectoryTests
{
    private const string Aside = Root + ".untrusted-20260115-120000";

    [Fact]
    public void Missing_CreatedProtected_FromTheFirstMoment_AC3()
    {
        var world = new StorageWorld();

        Assert.True(world.DataDirectory.TryPrepare());

        var security = world.Fs.GetSecurity(Root)!;
        Assert.True(security.InheritanceDisabled);
        Assert.Equal("Administrators", security.Owner);
        Assert.Equal(
            [new FakeAccessRule("SYSTEM", FakeAccessRights.FullControl), new FakeAccessRule("Administrators", FakeAccessRights.FullControl),
             new FakeAccessRule("Users", FakeAccessRights.ReadAndExecute)],
            security.Rules);
        Assert.Equal([MutationKind.CreateNewProtectedDirectory, MutationKind.WriteFileAtomic], world.Mutations.All.Select(m => m.Kind));
        Assert.True(world.Fs.Exists(Marker));
        var mutation = world.Mutations.All[0];
        Assert.Equal(MutationKind.CreateNewProtectedDirectory, mutation.Kind);
        Assert.Null(mutation.Failure);
    }

    [Fact]
    public void Existing_TrustedOwner_InheritedAcl_BroughtToProtected_ContentKept_AC4()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(Root + @"\settings.json", "{}").AddFile(Root + @"\journal\2026-01.jsonl", "x\n").AddFile(Marker);

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.True(world.Fs.GetSecurity(Root)!.InheritanceDisabled);
        Assert.Equal([MutationKind.CreateProtectedDirectory], world.Mutations.All.Select(m => m.Kind));
        Assert.True(world.Fs.Exists(Root + @"\settings.json"));
        Assert.Empty(world.Mutations.Removals);
    }

    [Fact]
    public void JunctionToSystem32_NotUsedAndNotChanged_ErrorLogged_AC5()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(@"C:\Windows\System32").AddJunction(Root, @"C:\Windows\System32");

        Assert.False(world.DataDirectory.TryPrepare());

        Assert.True(world.Mutations.IsEmpty);
        Assert.NotEmpty(world.DataDirectoryLog.Errors);
    }

    [Fact]
    public void FileInPlace_Or_LinkedSettingsFile_NotUsedAndNotChanged()
    {
        var file = new StorageWorld();
        file.Fs.AddFile(Root, "x");
        var linked = new StorageWorld();
        linked.Fs.AddDirectory(Root).AddSymbolicLink(Root + @"\settings.json", @"C:\Windows\win.ini", isDirectory: false);

        Assert.False(file.DataDirectory.TryPrepare());
        Assert.False(linked.DataDirectory.TryPrepare());

        Assert.True(file.Mutations.IsEmpty);
        Assert.True(linked.Mutations.IsEmpty);
        Assert.NotEmpty(linked.DataDirectoryLog.Errors);
    }

    [Fact]
    public void ForeignOwner_MovedAsideUntouched_NewCreatedProtected()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(Root + @"\settings.json", """{"previousQuarantineFolders":[]}""");
        world.Fs.SetOwner(Root, ForeignSid);

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Equal(
            [(MutationKind.Move, Root, Aside), (MutationKind.CreateNewProtectedDirectory, Root, (string?)null), (MutationKind.WriteFileAtomic, Marker, null)],
            world.Mutations.All.Select(m => (m.Kind, m.Target, m.Detail)));
        Assert.Null(world.Fs.GetSecurity(Aside));
        Assert.True(world.Fs.Exists(Aside + @"\settings.json"));
        Assert.Equal(0, world.Fs.CallCount(FakeFileSystemOperation.ReadAllBytes));
        Assert.Single(world.DataDirectoryLog.Warnings);
        Assert.True(world.Fs.GetSecurity(Root)!.InheritanceDisabled);
    }

    public static TheoryData<string> PlantedContent => ["hardlink", "foreign-file", "junction"];

    [Theory]
    [MemberData(nameof(PlantedContent))]
    public void TrustedOwner_WeakAcl_PlantedContent_Hostile(string planted)
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root + @"\journal").AddFile(Marker);
        switch (planted)
        {
            case "hardlink":
                world.Fs.AddFile(Root + @"\journal\2026-01.jsonl", "x").SetHardLinkCount(Root + @"\journal\2026-01.jsonl", 2);
                break;
            case "foreign-file":
                world.Fs.AddFile(Root + @"\journal\2026-01.jsonl", "x").SetOwner(Root + @"\journal\2026-01.jsonl", ForeignSid);
                break;
            default:
                world.Fs.AddJunction(Root + @"\journal\logs", @"C:\Windows");
                break;
        }

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Equal([MutationKind.Move, MutationKind.CreateNewProtectedDirectory, MutationKind.WriteFileAtomic], world.Mutations.All.Select(m => m.Kind));
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.CreateProtectedDirectory);
    }

    [Fact]
    public void ProtectedAlready_ContentNotScanned()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(Root + @"\a.txt", "x").SetOwner(Root + @"\a.txt", ForeignSid);

        Assert.True(world.DataDirectory.TryPrepare());

        // Only administrators could have written there: the ACL is re-applied, nothing is moved.
        Assert.Empty(world.Mutations.Removals);
        Assert.Equal(MutationKind.CreateProtectedDirectory, world.Mutations.All[^1].Kind);
    }

    [Fact]
    public void Race_ForeignDirectoryAppearsBetweenCheckAndCreate_MovedAside_NeverProtectedInPlace()
    {
        var world = new StorageWorld();
        world.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.CreateNewProtectedDirectory && world.Fs.CallCount(operation) == 0)
            {
                world.Fs.AddFile(Root + @"\settings.json", """{"theme":"Light"}""").SetOwner(Root, ForeignSid);
            }
        };

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Equal(
            [(MutationKind.CreateNewProtectedDirectory, IoErrorKind.AlreadyExists), (MutationKind.Move, null), (MutationKind.CreateNewProtectedDirectory, null), (MutationKind.WriteFileAtomic, null)],
            world.Mutations.All.Select(m => (m.Kind, m.Failure)));
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.CreateProtectedDirectory);
        Assert.Equal(0, world.Fs.CallCount(FakeFileSystemOperation.ReadAllBytes));
        Assert.False(world.Fs.Exists(Root + @"\settings.json"));
    }

    [Fact]
    public void Hostile_MoveFails_False_NothingElseChanged()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root).SetOwner(Root, ForeignSid);
        world.Fs.InjectFault(FakeFileSystemOperation.Move, Root, IoErrorKind.AccessDenied);

        Assert.False(world.DataDirectory.TryPrepare());

        Assert.Equal([(MutationKind.Move, (IoErrorKind?)IoErrorKind.AccessDenied)], world.Mutations.All.Select(m => (m.Kind, m.Failure)));
        Assert.NotEmpty(world.DataDirectoryLog.Errors);
    }

    [Fact]
    public void Hostile_AsideNameTaken_NextSuffix()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root).SetOwner(Root, ForeignSid).AddDirectory(Aside);

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Equal(Aside + "-2", world.Mutations.All[0].Detail);
    }

    [Fact]
    public void Success_Cached_RootReplacedByJunction_CacheDropped_False()
    {
        var world = new StorageWorld();
        Assert.True(world.DataDirectory.TryPrepare());
        Assert.True(world.DataDirectory.TryPrepare());
        Assert.Equal(2, world.Mutations.All.Count);

        world.Fs.ReplaceWithJunction(Root, @"C:\Windows");

        Assert.False(world.DataDirectory.TryPrepare());
        Assert.Equal(2, world.Mutations.All.Count);
    }

    [Fact]
    public void ContentCannotBeListed_False_NotChanged()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root + @"\sub");
        world.Fs.DenyAccess(Root + @"\sub");

        Assert.False(world.DataDirectory.TryPrepare());

        Assert.True(world.Mutations.IsEmpty);
    }

    // ---- P-13 §1 (ADR-005 p.7): our own directory is recognized by the marker ----

    [Fact]
    public void NoMarker_StrictAcl_EarlierOwnDirectory_MarkerAdded_Used()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddFile(SettingsPath, "{}");

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.True(world.Fs.Exists(Marker));
        Assert.Empty(world.Mutations.Removals);
    }

    [Fact]
    public void NoMarker_WeakAcl_Empty_MarkerAdded_Protected()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root);

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Equal([MutationKind.WriteFileAtomic, MutationKind.CreateProtectedDirectory], world.Mutations.All.Select(m => m.Kind));
        Assert.True(world.Fs.Exists(Marker));
        Assert.True(world.Fs.GetSecurity(Root)!.InheritanceDisabled);
    }

    [Fact]
    public void NoMarker_WeakAcl_ForeignContent_NotUsed_NothingChangedOrMoved()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(Root + @"\vendor.dat", "foreign");

        Assert.False(world.DataDirectory.TryPrepare());

        Assert.True(world.Mutations.IsEmpty);
        Assert.Null(world.Fs.GetSecurity(Root));
        Assert.Contains(world.DataDirectoryLog.Errors, e => e.Message.Contains("not created by Uninstaller", StringComparison.Ordinal));
    }

    [Fact]
    public void MarkerInAnyCase_Recognized()
    {
        var world = new StorageWorld();
        world.Fs.AddFile(Root + @"\.UNINSTALLER-DATA").AddFile(SettingsPath, "{}");

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.WriteFileAtomic);
    }
}
