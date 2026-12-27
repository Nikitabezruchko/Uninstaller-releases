using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Launchers.Epic;

/// <summary>F-064 FR-1…FR-4 (Epic) on the real catalog over fakes (S-17).</summary>
public sealed class EpicProviderTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly ListLogger<Uninstaller.Core.Launchers.Epic.EpicProvider> _log = new();

    private LauncherWorld NewWorld(bool installed = true)
    {
        var world = new LauncherWorld(w => [EpicFixture.Provider(w.System, _log)]);
        if (installed)
        {
            EpicFixture.Install(world.World.System);
        }

        return world;
    }

    [Fact]
    public async Task AC1_CompleteGame_Incomplete_Dlc_OnlyTheGameIsShown_WithTheEpicLink()
    {
        using var world = NewWorld();
        var system = world.World.System;
        EpicFixture.AddManifest(system, "Foo", "Foo Game", @"D:\Games\Foo");
        EpicFixture.AddManifest(system, "Bar", "Bar Game", @"D:\Games\Bar", incomplete: true);
        EpicFixture.AddManifest(system, "FooDlc", "Foo DLC", @"D:\Games\Foo", main: "Foo");

        var snapshot = await world.LoadAsync();

        var game = Assert.Single(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        Assert.Equal(("epic", "Foo", "game:epic:Foo"), (game.Data.LauncherId, game.Data.LauncherGameId, game.Id.Value));
        Assert.True(game.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal(@"D:\Games\Foo", game.Data.InstallLocation!.Value.Value);
    }

    [Fact]
    public async Task AC2_CategoriesWithoutGames_RecordExistsWithoutTheGameTrait_StillLinkedToTheLauncher()
    {
        using var world = NewWorld();
        EpicFixture.AddManifest(world.World.System, "Engine", "Unreal Engine", @"D:\Engine", categories: "[\"engine\"]");

        var snapshot = await world.LoadAsync();

        var record = Assert.Single(snapshot.Programs, p => p.DisplayName == "Unreal Engine");
        Assert.False(record.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal(("epic", "Engine"), (record.Data.LauncherId, record.Data.LauncherGameId));
    }

    [Fact]
    public async Task AC3_BigAndBrokenManifestsSkippedWithLog_WideInstallLocationGivesNoFolder()
    {
        using var world = NewWorld();
        var system = world.World.System;
        system.FileSystem.AddSizedFile(EpicFixture.Manifests + @"\Big.item", 3 * 1024 * 1024);
        system.FileSystem.AddFile(EpicFixture.Manifests + @"\Broken.item", "{ not json");
        EpicFixture.AddManifest(system, "Wide", "Wide Game", @"C:\Program Files");

        var snapshot = await world.LoadAsync();

        var game = Assert.Single(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        Assert.Equal("Wide", game.Data.LauncherGameId);
        Assert.Null(game.Data.InstallLocation);
        Assert.Equal(2, _log.Warnings.Count);
    }

    [Fact]
    public async Task AC4_LauncherNotInstalled_ManifestsAloneGiveNoGames()
    {
        using var world = NewWorld(installed: false);
        EpicFixture.AddManifest(world.World.System, "Foo", "Foo Game", @"D:\Games\Foo");

        var snapshot = await world.LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole is LauncherRole.Game or LauncherRole.Application);
    }

    [Fact]
    public async Task FR1_LauncherByItsUninstallEntry_KeyNameIsTheMergeKey_OneRow()
    {
        using var world = NewWorld(installed: false);
        world.World.System.FileSystem.AddFile(@"D:\Epic\Portal\Binaries\Win64\EpicGamesLauncher.exe");
        world.Registry("{GUID-1}").Program("Epic Games Launcher").Text("InstallLocation", @"D:\Epic");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Epic Games Launcher");
        Assert.True(row.Traits.HasFlag(ProgramTraits.Launcher));
    }

    [Fact]
    public async Task AC5_ManualMode_OpensTheLauncher_DoneWhileTheManifestIsThere_IsNotConfirmed()
    {
        using var world = NewWorld();
        EpicFixture.AddManifest(world.World.System, "Foo", "Foo Game", @"D:\Games\Foo");
        var snapshot = await world.LoadAsync();
        var program = snapshot.Programs.Single(p => p.Data.LauncherGameId == "Foo");
        var starter = new CountingStarter();
        var time = new SteppedClock();
        var method = new LauncherUninstallMethod(world.Hub, world.Files, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>());

        var run = method.RunAsync(program, null, _ct);
        await time.DriveAsync(run, second =>
        {
            if (second == 3)
            {
                    Assert.True(method.ConfirmDone());
            }
        }, _ct);

        var result = await run;

        Assert.Equal(NativeOutcome.Unconfirmed, result.Outcome);
        Assert.Equal([(EpicFixture.Exe, "")], starter.Started);
    }

    [Fact]
    public async Task R1_2_IncompleteScan_UnknownGameIsPresent_CompleteScan_ItIsAbsent()
    {
        using var world = NewWorld();
        var provider = (Uninstaller.Core.Launchers.Epic.EpicProvider)world.Providers[0];
        world.World.System.FileSystem.AddFile(EpicFixture.Manifests + @"\Broken.item", "{ not json");

        await provider.ScanAsync(_ct);
        Assert.True(await provider.IsPresentAsync("Lost", _ct));

        EpicFixture.AddManifest(world.World.System, "Broken", "Fixed Game", @"D:\Games\Fixed"); // the damaged file is replaced by a good one
        await provider.ScanAsync(_ct);
        Assert.False(await provider.IsPresentAsync("Lost", _ct));
    }

    private const string MsiKey = "{A1B2C3D4-1111-2222-3333-444455556666}";

    [Fact]
    public async Task R1_2_RealMsiEntryOfTheLauncher_IsMergedAndMarkedAsALauncher_NoHiddenDuplicate()
    {
        using var world = NewWorld();
        world.Registry(MsiKey).Program("Epic Games Launcher", "MsiExec.exe /X" + MsiKey).Number("WindowsInstaller", 1).Text("InstallLocation", EpicFixture.Folder);

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Epic Games Launcher");
        Assert.Equal("reg:HKLM:64:" + MsiKey, row.Id.Value);
        Assert.True(row.Traits.HasFlag(ProgramTraits.Launcher));
        Assert.DoesNotContain(snapshot.Programs, p => p.Id.Value == "launcher:epic");
    }

    [Fact]
    public async Task R1_4_ManifestFolderMissing_UnknownGameIsPresent()
    {
        using var world = new LauncherWorld(w => [EpicFixture.Provider(w.System, _log)]);
        world.World.System.FileSystem.AddFile(EpicFixture.Exe); // the launcher, but no data folder
        var provider = (Uninstaller.Core.Launchers.Epic.EpicProvider)world.Providers[0];

        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("Moved", _ct));
    }
}
