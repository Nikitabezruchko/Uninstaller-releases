using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-13 FR-21, FR-22 and case twins (ADR-010 p.3).</summary>
public sealed class SafetyGuardReparsePointTests
{
    private const string Discord = @"C:\Users\u\AppData\Roaming\Discord";

    /// <summary>AC-33: nothing through a junction; the junction itself is a link target.</summary>
    [Fact]
    public void JunctionToWindows_ContentsRejected_LinkItselfAllowed()
    {
        using var world = new GuardWorld();
        world.Files.AddJunction(Discord + @"\link", @"C:\Windows");

        var through = world.Evaluate(world.File(Discord + @"\link\System32\kernel32.dll"));
        var link = world.Evaluate(world.File(Discord + @"\link", isDirectory: true));

        VerdictAssert.Rejected(through, SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
        Assert.Equal(Discord + @"\link", through.Subject);
        VerdictAssert.Allowed(link, TargetLinkKind.ReparsePoint);
        VerdictAssert.Allowed(world.Recheck(world.File(Discord + @"\link", isDirectory: true)), TargetLinkKind.ReparsePoint);
    }

    /// <summary>AC-34.</summary>
    [Fact]
    public void DirectorySymlink_ContentsRejected()
    {
        using var world = new GuardWorld();
        world.Files.AddSymbolicLink(@"C:\Users\u\AppData\Local\Vendor", @"D:\Data", isDirectory: true);

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Users\u\AppData\Local\Vendor\App\x")), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
    }

    /// <summary>AC-35.</summary>
    [Fact]
    public void MountPoint_ContentsRejected()
    {
        using var world = new GuardWorld();
        world.Files.AddReparsePoint(@"C:\Mount\Disk2", new ReparsePointInfo(ReparsePointKind.MountPoint, ReparsePointInfo.MountPointTag, @"\??\Volume{00000000-0000-0000-0000-000000000002}\"), isDirectory: true);

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Mount\Disk2\x")), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
    }

    /// <summary>AC-36, S-14: Recheck does not use the cache of Evaluate.</summary>
    [Fact]
    public void FolderReplacedByJunctionAfterEvaluate_RecheckRejects()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(Discord + @"\cache");
        world.Files.AddFile(Discord + @"\cache\x");
        var target = world.File(Discord + @"\cache\x");

        VerdictAssert.Allowed(world.Evaluate(target));
        world.Files.ReplaceWithJunction(Discord + @"\cache", @"C:\Windows");

        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
    }

    /// <summary>AC-37: missing ancestors are not checked.</summary>
    [Fact]
    public void MissingAncestors_AreNotAnObjection()
    {
        using var world = new GuardWorld();
        world.Files.AddDirectory(Discord);

        VerdictAssert.Allowed(world.Recheck(world.File(Discord + @"\new\x")));
    }

    /// <summary>Edge case: a junction deep inside a long path (> 260) is found the same way.</summary>
    [Fact]
    public void JunctionDeepInLongPath_IsRejected()
    {
        using var world = new GuardWorld();
        var deep = Discord + @"\" + string.Join('\\', Enumerable.Repeat("level-of-a-long-path", 12));
        world.Files.AddJunction(deep + @"\link", @"C:\Windows");
        var target = world.File(deep + @"\link\x");
        Assert.True(target.Path.Value.Length > 260);

        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S13, SafetyReason.ReparsePointInPath);
    }

    /// <summary>ADR-010 p.3: names equal ignoring case in one folder — the target is ambiguous.</summary>
    [Fact]
    public void CaseTwins_AreRejected_SingleNameAnyCaseIsNot()
    {
        using var world = new GuardWorld();
        world.Files.AddCaseSensitiveDirectory(@"C:\Data");
        world.Files.AddDirectory(@"C:\Data\App");
        world.Files.AddDirectory(@"C:\Data\app");
        world.Files.AddDirectory(@"C:\Other\App");

        VerdictAssert.Rejected(world.Evaluate(world.File(@"C:\Data\App\x")), SafetyRuleId.S19, SafetyReason.AmbiguousCaseName);
        VerdictAssert.Rejected(world.Recheck(world.File(@"C:\Data\app", isDirectory: true)), SafetyRuleId.S19, SafetyReason.AmbiguousCaseName);
        VerdictAssert.Allowed(world.Evaluate(world.File(@"C:\Other\APP\x")));
    }
}
