using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Tests.Storage;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: P-02 safety-1 T-2..T-4 on fakes (S-17).</summary>
public sealed class QaM1DataDirectoryTests
{
    private const string Root = StorageWorld.Root;
    private const string Victim = @"C:\Victim";

    /// <summary>T-3: the root is swapped for a junction right before the ACL is applied: nothing is applied through the link.</summary>
    [Fact]
    public void RootReplacedByJunction_BeforeProtect_NotUsed_TargetUntouched()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root);
        world.Fs.AddDirectory(Victim).AddFile(Victim + @"\keep.txt", "keep");
        world.Fs.OnOperation = (operation, _) =>
        {
            if (operation == FakeFileSystemOperation.CreateProtectedDirectory)
            {
                world.Fs.ReplaceWithJunction(Root, Victim);
            }
        };

        var ok = world.DataDirectory.TryPrepare();

        Assert.False(ok);
        Assert.Null(world.Fs.GetSecurity(Victim));
        Assert.True(world.Fs.Exists(Victim + @"\keep.txt"));
        Assert.Empty(world.Mutations.Removals);
        Assert.DoesNotContain(world.Mutations.All, m => m.Target.StartsWith(Victim, StringComparison.OrdinalIgnoreCase) && m.Failure is null);
    }

    /// <summary>T-4: the owner of the root cannot be read: the directory is not used and nothing is protected, moved or deleted.</summary>
    [Fact]
    public void RootSecurityUnreadable_AccessDenied_NotUsed_NothingMutated()
    {
        var world = new StorageWorld();
        world.Fs.AddDirectory(Root).AddFile(Root + @"\settings.json", "{}");
        world.Fs.InjectFault(FakeFileSystemOperation.GetEntrySecurity, Root, IoErrorKind.AccessDenied, times: 100);

        var ok = world.DataDirectory.TryPrepare();

        Assert.False(ok);
        Assert.Empty(world.Mutations.All);
        Assert.True(world.Fs.Exists(Root + @"\settings.json"));
    }

    /// <summary>T-2 (current behaviour pinned, see safety-1 O-2): a strict root is not scanned; the Platform must refuse
    /// multi-link files itself (BUG-M1-01).</summary>
    [Fact]
    public void StrictRoot_HardLinkedChild_NotScanned_PinnedCurrentBehaviour()
    {
        var world = new StorageWorld().WithPreparedRoot();
        world.Fs.AddDirectory(Root + @"\journal").AddFile(Root + @"\journal\2026-12.jsonl", "x")
            .SetHardLinkCount(Root + @"\journal\2026-12.jsonl", 2);

        Assert.True(world.DataDirectory.TryPrepare());

        Assert.Empty(world.Mutations.Removals);
        Assert.DoesNotContain(world.Mutations.All, m => m.Kind == MutationKind.Move);
    }
}
