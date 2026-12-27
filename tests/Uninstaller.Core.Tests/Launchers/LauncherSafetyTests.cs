using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>F-068 FR-5, FR-6 and the S-05/S-06 scenarios of the spec on the real anchors, index and guard over fakes (S-17).</summary>
public sealed class LauncherSafetyTests
{
    private static LauncherScan Scan(IReadOnlyList<string> libraries, params LauncherGame[] games) =>
        new(true, @"D:\Launcher\l.exe", "LauncherKey", @"D:\Launcher", [], libraries, games);

    private static LauncherGame Game(string id) => new(id, id, InstallFolder: $@"D:\Lib\common\{id}", Removal: new LauncherRemoval(LauncherRemovalKind.Manual));

    private static string[] Owners(ForeignInstallIndex index, LauncherWorld world, string path) =>
        [.. index.GetOwners(world.World.Path(path)).Programs.Select(p => p.Id.Value)];

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    [Fact]
    public async Task AC4_AC5_LauncherRootsAreForeign_VolumeRootBecomesTheServiceFolder_LinkItselfProtected_AbsentVolumeStillRegistered()
    {
        var provider = new TestProvider { Scan = Scan([@"Q:\Lib", @"E:\", @"F:\Lib"]) };
        using var world = new LauncherWorld(provider);
        world.World.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed).AddVolume(@"F:\", VolumeKind.Fixed);
        world.Files.AddJunction(@"F:\Lib", @"C:\Windows");
        world.Registry("Other").Program("Other App");
        await world.LoadAsync();
        var index = await world.World.IndexAsync(await world.World.CaptureAsync("reg:HKLM:64:Other"));

        string[] holder = ["launcher-roots:test"];
        Assert.Equal(holder, Owners(index, world, @"Q:\Lib\x"));        // the volume is not here: still registered
        Assert.Equal(holder, Owners(index, world, @"E:\test\x"));       // the service folder instead of the volume root
        Assert.Empty(Owners(index, world, @"E:\other\x"));              // not the whole volume
        Assert.Equal(holder, Owners(index, world, @"F:\Lib\x"));        // the link itself is protected...
        Assert.DoesNotContain("launcher-roots:test", Owners(index, world, @"C:\Windows\x")); // ...its target is protected by S-03, not as a launcher root
    }

    [Fact]
    public async Task AC6_LauncherIsTheTarget_LibraryIsNotItsTarget_FolderRejectedByS05_GameFilesRejectedToo()
    {
        var provider = new TestProvider { Scan = Scan([LauncherWorld.Lib], Game("A")) };
        using var world = new LauncherWorld(provider);
        world.Files.AddDirectory(@"D:\Lib\common\A").AddDirectory(@"D:\Launcher");
        world.Registry("LauncherKey").Program("Test Launcher").Text("InstallLocation", @"D:\Launcher");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:LauncherKey");

        Assert.DoesNotContain(context.Index!.Targets.Primary.Anchors.Roots, r => r.Path.Value.StartsWith(LauncherWorld.Lib, StringComparison.OrdinalIgnoreCase));
        var library = world.World.Guard.Evaluate(world.World.Folder(LauncherWorld.Lib), context);
        VerdictAssert.Rejected(library, SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Lib\common\A\save.dat"), context), SafetyRuleId.S05);
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"D:\Launcher\l.exe"), context).IsAllowed); // its own install folder is the target's
    }

    [Fact]
    public async Task AC8_DiscordRemoval_GameFileOnAnotherVolumeIsNotACandidate_AlsoForAGameWithoutAnUninstallEntry()
    {
        var provider = new TestProvider { Scan = Scan([LauncherWorld.Lib], Game("A")) };
        using var world = new LauncherWorld(provider);
        world.Files.AddDirectory(@"D:\Lib\common\A");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Lib\common\A\discord-rpc.dll"), context),
            SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(@"D:\Lib\common\A"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(LauncherWorld.Lib), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task AC15_AnchorsOfAGameTarget_HaveItsRootAndLauncherId_AndAreFrozenWhenTheManifestVanishes()
    {
        var provider = new TestProvider { Scan = Scan([LauncherWorld.Lib], Game("A")) };
        using var world = new LauncherWorld(provider);
        world.Files.AddDirectory(@"D:\Lib\common\A");
        await world.LoadAsync();

        var targets = await world.World.CaptureAsync("game:test:A");
        provider.Scan = Scan([LauncherWorld.Lib]); // the manifest is gone
        await world.LoadAsync();

        var anchors = targets.Primary.Anchors;
        Assert.Equal([new ExtraAnchor("LauncherGameId", "test:A")], anchors.Extra);
        Assert.Equal([@"D:\Lib\common\A"], AnchorWorld.Roots(targets.Primary));
        Assert.Null(world.Catalog.Current.Find(new Uninstaller.Core.Programs.ProgramId("game:test:A")));
    }

    [Fact]
    public async Task S1_1_LibraryThatIsAJunction_ItsRealSideIsProtectedToo_DiscordFileThereRejected()
    {
        var provider = new TestProvider { Scan = Scan([@"F:\Lib"]) };
        using var world = new LauncherWorld(provider);
        world.World.System.Environment.AddVolume(@"F:\", VolumeKind.Fixed).AddVolume(@"G:\", VolumeKind.Fixed);
        world.Files.AddDirectory(@"G:\Real").AddDirectory(@"G:\Real\Lib").AddJunction(@"F:\Lib", @"G:\Real\Lib");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        Assert.Equal(["launcher-roots:test"], Owners(context.Index!, world, @"G:\Real\Lib\x"));
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"G:\Real\Lib\discord-rpc.dll"), context),
            SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task S1_1_LibraryBehindALinkedAncestor_TheRealFolderIsProtected()
    {
        var provider = new TestProvider { Scan = Scan([@"F:\Link\Lib"]) };
        using var world = new LauncherWorld(provider);
        world.World.System.Environment.AddVolume(@"F:\", VolumeKind.Fixed).AddVolume(@"G:\", VolumeKind.Fixed);
        world.Files.AddDirectory(@"G:\Real").AddDirectory(@"G:\Real\Lib").AddJunction(@"F:\Link", @"G:\Real");
        world.Registry("Other").Program("Other App");
        await world.LoadAsync();
        var index = await world.World.IndexAsync(await world.World.CaptureAsync("reg:HKLM:64:Other"));

        Assert.Equal(["launcher-roots:test"], Owners(index, world, @"G:\Real\Lib\x"));
    }

    [Fact]
    public async Task R1_2_LibraryIsAVolumeRoot_AGameFolderElsewhereOnTheVolumeIsNotAnInstallLocation()
    {
        var game = new LauncherGame("G", "G", InstallFolder: @"E:\Other\G", Removal: new LauncherRemoval(LauncherRemovalKind.Manual));
        var inside = new LauncherGame("H", "H", InstallFolder: @"E:\test\H", Removal: new LauncherRemoval(LauncherRemovalKind.Manual));
        var provider = new TestProvider { Scan = Scan([@"E:\"], game, inside) };
        using var world = new LauncherWorld(provider);
        world.World.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed);
        world.Files.AddDirectory(@"E:\Other").AddDirectory(@"E:\Other\G").AddDirectory(@"E:\test").AddDirectory(@"E:\test\H");

        var snapshot = await world.LoadAsync();

        Assert.Null(snapshot.Find(new ProgramId("game:test:G"))!.Data.InstallLocation);
        Assert.Equal(@"E:\test\H", snapshot.Find(new ProgramId("game:test:H"))!.Data.InstallLocation!.Value.Value);
    }
}
