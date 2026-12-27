using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;

namespace Uninstaller.Core.Tests.Launchers.Steam;

/// <summary>F-063 AC-5, AC-7…AC-10 on the real catalog, anchors, index and guard over fakes (S-17).</summary>
public sealed class SteamSafetyTests
{
    private const string GameX = SteamFixture.Lib2 + @"\steamapps\common\Game X";

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [SteamFixture.Provider(w.System)]);
        SteamFixture.Install(world.World.System, libraries: SteamFixture.Lib2);
        SteamFixture.AddGame(world.World.System, SteamFixture.Lib2, "100", "Game X");
        SteamFixture.AddGame(world.World.System, SteamFixture.Lib2, "200", "Game Y");
        world.Files.AddDirectory(SteamFixture.Lib2 + @"\steamapps\workshop");
        return world;
    }

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    [Fact]
    public async Task AC5_UninstallEntryAndManifestOfOneGame_OneRow_LauncherLinkKept()
    {
        using var world = NewWorld();
        world.Registry("Steam App 100").Program("Game X", "\"C:\\Program Files (x86)\\Steam\\steam.exe\" steam://uninstall/100");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Game X");
        Assert.Equal("reg:HKLM:64:Steam App 100", row.Id.Value);
        Assert.Equal(("steam", "100"), (row.Data.LauncherId, row.Data.LauncherGameId));
        Assert.Equal(GameX, row.Data.InstallLocation!.Value.Value);
    }

    [Fact]
    public async Task AC7_SteamWithoutUninstallEntry_HiddenLauncherRecord_FolderAndLibraryAreForeignRoots()
    {
        using var world = NewWorld();
        world.Registry("Other").Program("Other App");
        var snapshot = await world.LoadAsync();

        var launcher = snapshot.Find(new ProgramId("launcher:steam"))!;
        Assert.True(launcher.Traits.HasFlag(ProgramTraits.Hidden | ProgramTraits.Launcher));
        var index = await world.World.IndexAsync(await world.World.CaptureAsync("reg:HKLM:64:Other"));
        foreach (var path in new[] { SteamFixture.Dir + @"\steamapps\x", SteamFixture.Dir + @"\userdata\x", SteamFixture.Lib2 + @"\x" })
        {
            Assert.Contains("launcher-roots:steam", index.GetOwners(world.World.Path(path)).Programs.Select(p => p.Id.Value));
        }
    }

    [Fact]
    public async Task AC8_DiscordRemoval_FileInAGamesFolderOnAnotherDiskIsNotACandidate()
    {
        using var world = NewWorld();
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(GameX + @"\discord-rpc.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task AC8_LibraryIsAJunctionToAnotherVolume_BothTheLinkAndTheTargetAreProtected()
    {
        using var world = new LauncherWorld(w => [SteamFixture.Provider(w.System)]);
        world.World.System.Environment.AddVolume(@"E:\", VolumeKind.Fixed);
        world.Files.AddDirectory(@"E:\Real\steamapps\common\Game X")
            .AddFile(@"E:\Real\steamapps\appmanifest_100.acf", SteamFixture.Manifest("100", "Game X", "Game X"))
            .AddJunction(SteamFixture.Lib2, @"E:\Real");
        SteamFixture.Install(world.World.System, libraries: SteamFixture.Lib2);
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        Assert.False(world.World.Guard.Evaluate(world.World.File(GameX + @"\discord-rpc.dll"), context).IsAllowed); // through the link: S-13 or S-05
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"E:\Real\steamapps\common\Game X\discord-rpc.dll"), context), SafetyRuleId.S05);
    }

    [Fact]
    public async Task AC9_GameXIsTheTarget_OwnFileAllowed_OtherGameWorkshopLibraryAndSteamRejected()
    {
        using var world = NewWorld();
        await world.LoadAsync();
        var context = await Context(world, "game:steam:100");

        Assert.True(world.World.Guard.Evaluate(world.World.File(GameX + @"\save.dat"), context).IsAllowed);
        foreach (var path in new[] { SteamFixture.Lib2 + @"\steamapps\common\Game Y", SteamFixture.Lib2 + @"\steamapps\workshop", SteamFixture.Lib2, SteamFixture.Dir })
        {
            VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(path), context), SafetyRuleId.S05);
        }

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(SteamFixture.Lib2 + @"\steamapps\common\Game Y\y.dat"), context), SafetyRuleId.S05);
    }


    [Fact]
    public async Task S1_1_SteamIsTheTargetWithoutGamesInside_GamesWorkshopSavesAndLibraryFoldersStayProtected_OwnFilesAreNot()
    {
        using var world = NewWorld();
        SteamFixture.AddGame(world.World.System, SteamFixture.Dir, "300", "Elden Ring", flags: "6"); // an update is pending
        world.Files.AddDirectory(SteamFixture.Dir + @"\steamapps\common\Old") // no manifest: nobody's
            .AddFile(SteamFixture.Dir + @"\steamapps\common\Old\x.dat")
            .AddFile(SteamFixture.Dir + @"\steamapps\workshop\content\1\x")
            .AddFile(SteamFixture.Dir + @"\userdata\1\remote\save")
            .AddFile(SteamFixture.Dir + @"\steam.log");
        world.Registry("Steam").Program("Steam").Text("InstallLocation", SteamFixture.Dir);
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Steam");

        foreach (var path in new[]
        {
            @"\steamapps\common\Old\x.dat", @"\steamapps\common\Elden Ring\g.bin", @"\steamapps\workshop\content\1\x", @"\steamapps\appmanifest_300.acf",
            @"\userdata\1\remote\save",
        })
        {
            VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(SteamFixture.Dir + path), context), SafetyRuleId.S05);
        }

        Assert.True(world.World.Guard.Evaluate(world.World.File(SteamFixture.Dir + @"\steam.log"), context).IsAllowed);
    }

    [Fact]
    public async Task R1_3_GameWithAPendingUpdate_IsStillAGame_ButADownloadingOneIsNot()
    {
        using var world = NewWorld();
        SteamFixture.AddGame(world.World.System, SteamFixture.Dir, "300", "Pending", flags: "6");
        SteamFixture.AddGame(world.World.System, SteamFixture.Dir, "400", "Downloading", flags: "1048582");

        var snapshot = await world.LoadAsync();

        Assert.Contains(snapshot.Programs, p => p.Data.LauncherGameId == "300");
        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherGameId == "400");
    }
    [Fact]
    public async Task AC10_SteamIsTheTarget_FolderAndLibrariesRejected_GamesStayAsSeparatePrograms()
    {
        using var world = NewWorld();
        SteamFixture.AddGame(world.World.System, SteamFixture.Dir, "300", "Game Z"); // a game inside the Steam folder (F-027 AC-14)
        world.Registry("Steam").Program("Steam").Text("InstallLocation", SteamFixture.Dir);
        var snapshot = await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Steam");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(SteamFixture.Dir), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(SteamFixture.Lib2), context), SafetyRuleId.S05);
        Assert.Equal(3, snapshot.Programs.Count(p => p.Data.LauncherRole == LauncherRole.Game));
    }
}
