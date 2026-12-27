using System.Diagnostics;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Steam;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Steam;

/// <summary>F-063 FR-1…FR-5 on fakes (S-17: no Steam is read or started).</summary>
[Collection(PerformanceCollection.Name)] // BUG-M7-05: has a wall-clock limit
public sealed class SteamProviderTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("alice");
    private readonly ListLogger<SteamProvider> _log = new();
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public SteamProviderTests()
    {
        _system.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
    }

    private Task<LauncherScan> ScanAsync() => SteamFixture.Provider(_system, _log).ScanAsync(_ct);

    [Fact]
    public async Task AC1_TwoLibrariesThreeManifests_OnlyFullyInstalledGames_ServiceAppAndFolderWithoutManifestAbsent()
    {
        SteamFixture.Install(_system, libraries: SteamFixture.Lib2);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "480", "Spacewar");
        SteamFixture.AddGame(_system, SteamFixture.Lib2, "730", "Counter Game");
        SteamFixture.AddGame(_system, SteamFixture.Lib2, "440", "Updating Game", flags: "1026");
        SteamFixture.AddGame(_system, SteamFixture.Dir, "228980", "Steamworks Common Redistributables");
        _system.FileSystem.AddDirectory(SteamFixture.Dir + @"\steamapps\common\Old");

        var scan = await ScanAsync();

        Assert.True(scan.Found);
        Assert.Equal([SteamFixture.Dir + @"\steamapps", SteamFixture.Lib2], scan.LibraryRoots);
        var games = scan.Games!.OrderBy(g => g.Id, StringComparer.Ordinal).ToList();
        Assert.Equal(["480", "730"], games.Select(g => g.Id));
        Assert.Equal([SteamFixture.Dir + @"\steamapps\common\Spacewar", SteamFixture.Lib2 + @"\steamapps\common\Counter Game"], games.Select(g => g.InstallFolder));
        Assert.All(games, g => Assert.Equal("Steam App " + g.Id, g.UninstallKeyName));
        Assert.True(_system.Mutations.IsEmpty);
    }

    [Fact]
    public async Task AC2_NoSteamExe_NoGamesNoError()
    {
        SteamFixture.Install(_system);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "480", "Spacewar");
        _system.FileSystem.DeleteFile(SteamFixture.Exe);

        var scan = await ScanAsync();

        Assert.False(scan.Found);
        Assert.Empty(_log.Errors);
    }

    [Fact]
    public async Task AC2_RegistryPathWithForwardSlashes_IsNormalized_FallbackToMachineRegistry()
    {
        SteamFixture.Install(_system);

        Assert.Equal(SteamFixture.Exe, (await ScanAsync()).Executable);

        _system.Registry.DeleteValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Valve\Steam", "SteamPath");
        _system.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Valve\Steam", "InstallPath", RegistryValue.String(SteamFixture.Dir));
        Assert.Equal(SteamFixture.Exe, (await ScanAsync()).Executable);
    }

    [Fact]
    public async Task AC3_LibraryListCutInTheMiddle_GoodPartAndSteamFolderLoaded_ErrorLogged()
    {
        var cut = "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"E:\\\\Cu";
        SteamFixture.Install(_system, cut);
        SteamFixture.AddGame(_system, SteamFixture.Lib2, "730", "Counter Game");

        var scan = await ScanAsync();

        Assert.Equal([SteamFixture.Dir + @"\steamapps", SteamFixture.Lib2], scan.LibraryRoots);
        Assert.Equal(["730"], scan.Games!.Select(g => g.Id));
        Assert.NotEmpty(_log.Errors);
    }

    [Fact]
    public async Task AC3_HugeLibraryList_NotRead_SteamFolderStaysALibrary()
    {
        SteamFixture.Install(_system);
        _system.FileSystem.AddSizedFile(SteamFixture.Dir + @"\steamapps\libraryfolders.vdf", 5 * 1024 * 1024);

        var scan = await ScanAsync();

        Assert.Equal([SteamFixture.Dir + @"\steamapps"], scan.LibraryRoots);
        Assert.NotEmpty(_log.Errors);
    }

    [Theory]
    [InlineData(@"..\..\Windows")]
    [InlineData(@"a\b")]
    [InlineData("")]
    [InlineData("..")]
    public async Task AC4_BadInstallDir_GameWithoutFolder(string installDir)
    {
        SteamFixture.Install(_system);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "480", "Spacewar", installDir);

        var game = Assert.Single((await ScanAsync()).Games!);

        Assert.Equal("480", game.Id);
        Assert.Null(game.InstallFolder);
    }

    [Fact]
    public async Task AC4_NonDigitOrTooLongId_Skipped()
    {
        SteamFixture.Install(_system);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "12a", "Letters");
        SteamFixture.AddGame(_system, SteamFixture.Dir, "12345678901", "Too Long");
        _system.FileSystem.AddFile(SteamFixture.Dir + @"\steamapps\appmanifest_5.acf", SteamFixture.Manifest("6", "Other Id", "X")); // appid differs from the file name

        Assert.Empty((await ScanAsync()).Games!);
    }

    [Fact]
    public async Task AC5_UninstallEntryWithoutManifest_StaysAGameWithoutFolder_PresenceAbsent()
    {
        SteamFixture.Install(_system);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "480", "Spacewar");
        UninstallKeyBuilder.Machine64(_system.Registry, "Steam App 7777").Program("Old Game");
        var provider = SteamFixture.Provider(_system, _log);

        var scan = await provider.ScanAsync(_ct);

        var legacy = Assert.Single(scan.Games!, g => g.Id == "7777");
        Assert.Equal(("Steam App 7777", null), (legacy.UninstallKeyName, legacy.InstallFolder));
        Assert.False(await provider.IsPresentAsync("7777", _ct));
        Assert.True(await provider.IsPresentAsync("480", _ct));
    }

    [Fact]
    public async Task R1_2_IncompleteScan_UnknownGameIsPresent_CompleteScan_ItIsAbsent()
    {
        var cut = "\"libraryfolders\"\n{\n\t\"0\"\n\t{\n\t\t\"path\"\t\t\"D:\\\\SteamLibrary\"\n\t}\n\t\"1\"\n\t{\n\t\t\"path\"\t\t\"E:\\\\Cu";
        SteamFixture.Install(_system, cut);
        UninstallKeyBuilder.Machine64(_system.Registry, "Steam App 480").Program("Lost Library Game");
        var provider = SteamFixture.Provider(_system, _log);

        await provider.ScanAsync(_ct);
        Assert.True(await provider.IsPresentAsync("480", _ct)); // maybe in the library that could not be read

        _system.FileSystem.AddFile(SteamFixture.Dir + @"\steamapps\libraryfolders.vdf", SteamFixture.LibraryFolders([SteamFixture.Dir]));
        await provider.ScanAsync(_ct);
        Assert.False(await provider.IsPresentAsync("480", _ct));
    }

    [Fact]
    public async Task R1_4_DamagedManifestInTheFirstLibrary_DoesNotHideTheGoodOneInTheSecond()
    {
        SteamFixture.Install(_system, libraries: SteamFixture.Lib2);
        _system.FileSystem.AddFile(SteamFixture.Dir + @"\steamapps\appmanifest_480.acf", "\"AppState\"\n{\n\t\"appid\"\t\t\"480");
        SteamFixture.AddGame(_system, SteamFixture.Lib2, "480", "Spacewar");

        Assert.Equal(["480"], (await ScanAsync()).Games!.Select(g => g.Id));
    }

    [Fact]
    public async Task R1_6_LegacyEntryWithoutDisplayName_GetsSteamAppName()
    {
        SteamFixture.Install(_system);
        UninstallKeyBuilder.Machine64(_system.Registry, "Steam App 55").Text("Publisher", "x");

        Assert.Equal("Steam App 55", Assert.Single((await ScanAsync()).Games!).DisplayName);
    }

    [Fact]
    public async Task AC12_FiveHundredManifests_ReadFast_NothingWritten()
    {
        SteamFixture.Install(_system);
        for (var i = 1; i <= 500; i++)
        {
            SteamFixture.AddGame(_system, SteamFixture.Dir, i.ToString(System.Globalization.CultureInfo.InvariantCulture), $"Game {i}");
        }

        var watch = Stopwatch.StartNew();
        var scan = await ScanAsync();
        watch.Stop();

        Assert.Equal(500, scan.Games!.Count);
        Assert.True(watch.ElapsedMilliseconds <= 500, $"{watch.ElapsedMilliseconds} ms");
        Assert.True(_system.Mutations.IsEmpty);
    }

    [Fact]
    public async Task AC6_Uninstall_RunsTheLauncherCommandUnelevated_RemovedWhenTheManifestVanishes_UninstallStringNeverRun()
    {
        SteamFixture.Install(_system);
        SteamFixture.AddGame(_system, SteamFixture.Dir, "480", "Spacewar");
        var provider = SteamFixture.Provider(_system, _log);
        var hub = new LauncherHub([provider]);
        hub.Update(SteamProvider.LauncherId, await provider.ScanAsync(_ct));
        var starter = new CountingStarter();
        var time = new SteppedClock();
        var native = Substitute.For<INativeUninstallMethod>();
        var method = new LauncherUninstallMethod(hub, _system.FileSystem, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>(), native);
        var data = new ProgramData { DisplayName = "Spacewar", LauncherId = "steam", LauncherGameId = "480", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("steam", "480"), "Spacewar", "launcher:steam", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var run = method.RunAsync(program, null, _ct);
        await time.DriveAsync(run, second =>
        {
            if (second == 5)
            {
                    _system.FileSystem.DeleteFile(SteamFixture.Dir + @"\steamapps\appmanifest_480.acf");
            }
        }, _ct);

        var result = await run;

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal([(SteamFixture.Exe, "steam://uninstall/480")], starter.Started);
        _ = native.DidNotReceiveWithAnyArgs().RunAsync(default!, default, _ct);
    }

    [Fact]
    public async Task AC5_AC6_GameWithoutManifest_AlreadyRemoved_NothingStarted()
    {
        SteamFixture.Install(_system);
        UninstallKeyBuilder.Machine64(_system.Registry, "Steam App 7777").Program("Old Game");
        var provider = SteamFixture.Provider(_system, _log);
        var hub = new LauncherHub([provider]);
        hub.Update(SteamProvider.LauncherId, await provider.ScanAsync(_ct));
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(hub, _system.FileSystem, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>());
        var data = new ProgramData { DisplayName = "Old Game", LauncherId = "steam", LauncherGameId = "7777", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("steam", "7777"), "Old Game", "launcher:steam", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var result = await method.RunAsync(program, null, _ct);

        Assert.Equal(NativeOutcome.AlreadyRemoved, result.Outcome);
        Assert.Empty(starter.Started);
    }
}
