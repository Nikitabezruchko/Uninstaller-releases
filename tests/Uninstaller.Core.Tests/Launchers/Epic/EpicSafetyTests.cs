using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;

namespace Uninstaller.Core.Tests.Launchers.Epic;

/// <summary>F-064 AC-6 and the S-05 protection of the Epic folders (S-17: fakes only).</summary>
public sealed class EpicSafetyTests
{
    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [EpicFixture.Provider(w.System)]);
        EpicFixture.Install(world.World.System);
        EpicFixture.AddManifest(world.World.System, "Foo", "Foo Game", @"D:\Games\Foo");
        world.Files.AddDirectory(@"D:\Games\Foo");
        return world;
    }

    [Fact]
    public async Task AC6_DiscordRemoval_FileInAnEpicGameFolderWithoutAnUninstallEntry_IsNotACandidate()
    {
        using var world = NewWorld();
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Foo\discord-rpc.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(EpicFixture.Data + @"\Data\Manifests\Foo.item"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task EpicGameIsTheTarget_OwnFileAllowed_OtherGameAndTheGamesContainerRejected()
    {
        using var world = NewWorld();
        EpicFixture.AddManifest(world.World.System, "Baz", "Baz Game", @"D:\Games\Baz");
        world.Files.AddDirectory(@"D:\Games\Baz");
        await world.LoadAsync();
        var context = await Context(world, "game:epic:Foo");

        Assert.True(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Foo\save.dat"), context).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Baz\b.dat"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(@"D:\Games"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task EpicLauncherIsTheTarget_DataFolderStaysProtected_OwnInstallFolderIsNot()
    {
        using var world = NewWorld();
        world.Registry("{GUID-1}").Program("Epic Games Launcher").Text("InstallLocation", EpicFixture.Folder);
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:{GUID-1}");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(EpicFixture.Data + @"\Data\Manifests\Foo.item"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Foo\g.dat"), context), SafetyRuleId.S05);
        Assert.True(world.World.Guard.Evaluate(world.World.File(EpicFixture.Folder + @"\Portal\x.dll"), context).IsAllowed);
    }

    [Fact]
    public async Task S1_1_IncompleteInstallAndDlcFolders_AreRootsOfTheLauncher_OtherProgramsCannotTakeFilesFromThem()
    {
        using var world = NewWorld();
        var system = world.World.System;
        EpicFixture.AddManifest(system, "Hades", "Hades", @"D:\Games\Hades", incomplete: true);
        EpicFixture.AddManifest(system, "FooDlc", "Foo DLC", @"D:\Games\FooDlc", main: "Foo");
        world.Files.AddDirectory(@"D:\Games\Hades").AddDirectory(@"D:\Games\FooDlc");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Hades\discord-rpc.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(@"D:\Games\Hades"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\FooDlc\x.pak"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task S1_1_UnreadableManifest_TheWholeEpicGamesContainerIsProtected_GamesThatAreTargetsStayTheirOwn()
    {
        using var world = NewWorld();
        var system = world.World.System;
        system.FileSystem.AddFile(EpicFixture.Manifests + @"\Broken.item", "{ not json");
        world.Files.AddDirectory(@"C:\Program Files\Epic Games\Lost").AddDirectory(@"C:\Program Files\Epic Games\Foo");
        EpicFixture.AddManifest(system, "Foo", "Foo Game", @"C:\Program Files\Epic Games\Foo");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");
        var game = await Context(world, "game:epic:Foo");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Program Files\Epic Games\Lost\f.dat"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Program Files\Epic Games\Lost\f.dat"), game), SafetyRuleId.S05);
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"C:\Program Files\Epic Games\Foo\save.dat"), game).IsAllowed);
    }

    [Fact]
    public async Task R1_2_RealMsiEntryOfTheLauncherIsTheTarget_DataAndGamesProtected_OwnFolderAllowed()
    {
        using var world = NewWorld();
        world.Registry("{A1B2C3D4-1111-2222-3333-444455556666}").Program("Epic Games Launcher", "MsiExec.exe /X{A1B2C3D4-1111-2222-3333-444455556666}")
            .Number("WindowsInstaller", 1).Text("InstallLocation", EpicFixture.Folder);
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:{A1B2C3D4-1111-2222-3333-444455556666}");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(EpicFixture.Data + @"\Data\Manifests\Foo.item"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Foo\g.dat"), context), SafetyRuleId.S05);
        Assert.True(world.World.Guard.Evaluate(world.World.File(EpicFixture.Folder + @"\Portal\x.dll"), context).IsAllowed);
    }
}
