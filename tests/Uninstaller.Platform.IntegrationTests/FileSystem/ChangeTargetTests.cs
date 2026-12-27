using Uninstaller.Platform.FileSystem;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.FileSystem;

/// <summary>F-003 FR-21: the segment walk holds every opened segment so that nobody can rename or delete it until the change is done.</summary>
public sealed class ChangeTargetTests : SandboxTestBase
{
    [Fact]
    public void SegmentWalk_HeldSegments_CannotBeRenamedOrDeletedByOthers_UntilDisposed()
    {
        var a = Path.Combine(Sandbox.Directory, "a");
        var b = Path.Combine(a, "b");
        Directory.CreateDirectory(Path.Combine(b, "c"));
        var path = LiteralPath.Parse(Path.Combine(b, @"c\x.txt"));

        using (var target = ChangeTarget.OpenParent(path, forceSegmentWalk: true))
        {
            Assert.Throws<IOException>(() => Directory.Move(RawSetup.Extended(b), RawSetup.Extended(b + "-renamed")));
            Assert.Throws<IOException>(() => Directory.Move(RawSetup.Extended(a), RawSetup.Extended(a + "-renamed")));
            Assert.Throws<IOException>(() => Directory.Move(RawSetup.Extended(Path.Combine(b, "c")), RawSetup.Extended(b + @"\c2")));
        }

        Directory.Move(RawSetup.Extended(b), RawSetup.Extended(b + "-renamed"));
        Assert.True(Directory.Exists(RawSetup.Extended(b + "-renamed")));
    }
}
