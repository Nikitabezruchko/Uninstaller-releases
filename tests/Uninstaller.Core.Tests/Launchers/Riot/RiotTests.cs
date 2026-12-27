using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Riot;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.Riot;

/// <summary>F-066 FR-1…FR-3 (Riot Client) on the real catalog, anchors, index and guard over fakes (S-17: nothing is started for real).</summary>
public sealed class RiotTests
{
    private const string Data = @"C:\ProgramData\Riot Games";
    private const string ClientFolder = @"C:\Riot Games\Riot Client";
    private const string Client = ClientFolder + @"\RiotClientServices.exe";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static RiotProvider NewProvider(FakeSystem system) =>
        new(system.Registry, system.FileSystem, system.Environment, new ListLogger<RiotProvider>());

    private static void InstallClient(FakeFileSystem files, string exe = Client)
    {
        var path = exe.Replace('\\', '/');
        files.AddFile(exe).AddFile(Data + @"\RiotClientInstalls.json", "{\"rc_default\":\"" + path + "\",\"rc_live\":\"" + path + "\",\"associated_client\":{}}");
    }

    private static void Meta(FakeFileSystem files, string name, string? folder, string? fileName = null)
    {
        var text = folder is null ? "settings: {}\n" : $"product_install_full_path: \"{folder.Replace('\\', '/')}\"\nother: 1\n";
        files.AddFile($@"{Data}\Metadata\{name}\{fileName ?? name}.product_settings.yaml", text);
        if (folder is not null)
        {
            files.AddDirectory(folder);
        }
    }

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [NewProvider(w.System)]);
        InstallClient(world.Files);
        return world;
    }

    private static UninstallKeyBuilder Entry(LauncherWorld world, string key) => UninstallKeyBuilder.Machine32(world.World.System.Registry, key);

    private static InstalledProgram Game(CatalogSnapshot snapshot, string id) => snapshot.Programs.Single(p => p.Data.LauncherGameId == id);

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    [Fact]
    public async Task AC1_ListPointsToAnExistingExe_Found_NoListOrNoExe_NoGames()
    {
        var found = FakeSystem.CreateDefault("alice");
        InstallClient(found.FileSystem);
        Meta(found.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        var scan = await NewProvider(found).ScanAsync(_ct);
        Assert.True(scan.Found);
        Assert.Equal(Client, scan.Executable);
        Assert.Equal("valorant.live", Assert.Single(scan.Games!).Id);

        var noList = FakeSystem.CreateDefault("alice");
        Meta(noList.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        Assert.Empty((await NewProvider(noList).ScanAsync(_ct)).Games ?? []);

        var noExe = FakeSystem.CreateDefault("alice");
        InstallClient(noExe.FileSystem);
        Meta(noExe.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        noExe.FileSystem.DeleteFile(Client);
        Assert.Empty((await NewProvider(noExe).ScanAsync(_ct)).Games ?? []);
    }

    [Fact]
    public async Task AC2_AC3_TwoGames_TitlesKnown_BadNamesAndHugeFilesSkipped_ContainerIsNoFolder()
    {
        using var world = NewWorld();
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        Meta(world.Files, "league_of_legends.live", @"C:\Riot Games");
        Meta(world.Files, "bad;name.live", @"D:\Strays\Bad");
        world.Files.AddSizedFile($@"{Data}\Metadata\big.live\big.live.product_settings.yaml", 2 * 1024 * 1024);

        var snapshot = await world.LoadAsync();

        var games = snapshot.Programs.Where(p => p.Data.LauncherRole == LauncherRole.Game).ToList();
        Assert.Equal(["League of Legends", "VALORANT"], games.Select(g => g.DisplayName).Order());
        Assert.Equal(@"C:\Riot Games\VALORANT\live", Game(snapshot, "valorant.live").Data.InstallLocation?.Value);
        Assert.Null(Game(snapshot, "league_of_legends.live").Data.InstallLocation); // the shared container is no folder (AC-3)
        Assert.True(Game(snapshot, "valorant.live").Traits.HasFlag(ProgramTraits.Game));
        var provider = (RiotProvider)world.Providers[0];
        Assert.True(await provider.IsPresentAsync("big.live", _ct)); // a skipped huge file made the scan incomplete: unknown = present

        // S-05: the folder of a skipped (but readable) record is still somebody's.
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Strays\Bad\discord-rpc.dll"), discord), SafetyRuleId.S05);
    }

    private async Task<(NativeResult Result, CountingStarter Starter, int Seconds)> RunRemoval(FakeSystem system, RiotProvider provider, string id, Action<int>? atSecond)
    {
        var hub = new LauncherHub([provider]);
        hub.Update(RiotProvider.LauncherId, await provider.ScanAsync(_ct));
        var starter = new CountingStarter();
        var time = new SteppedClock();
        var method = new LauncherUninstallMethod(hub, system.FileSystem, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        var data = new ProgramData { DisplayName = "Game", LauncherId = "riot", LauncherGameId = id, LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("riot", id), "Game", "launcher:riot", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var run = method.RunAsync(program, null, _ct);
        var second = await time.DriveAsync(run, atSecond, _ct, first: 0);

        return (await run, starter, second);
    }

    [Fact]
    public async Task AC4_CommandHasOnlyValidatedTokens_RemovedWhenTheUninstallEntryVanishes_NoProcessTracked()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        Meta(system.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        UninstallKeyBuilder.Machine32(system.Registry, "Riot Game valorant.live").Program("VALORANT", "\"C:\\Riot Games\\Riot Client\\RiotClientServices.exe\" --uninstall-product=valorant --uninstall-patchline=live");
        var provider = NewProvider(system);

        var (result, starter, seconds) = await RunRemoval(system, provider, "valorant.live", s =>
        {
            if (s == 6)
            {
                system.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Riot Game valorant.live");
            }
        });

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.True(result.Elapsed >= TimeSpan.FromSeconds(6) && seconds > 6);
        Assert.Equal([(Client, "--uninstall-product=valorant --uninstall-patchline=live")], starter.Started);
    }

    [Fact]
    public async Task AC4_NoUninstallEntry_PresenceIsTheMetadataFile()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        Meta(system.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        var provider = NewProvider(system);
        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("valorant.live", _ct));
        system.FileSystem.DeleteFile($@"{Data}\Metadata\valorant.live\valorant.live.product_settings.yaml");
        Assert.False(await provider.IsPresentAsync("valorant.live", _ct));
        Assert.False(await provider.IsPresentAsync("never.seen", _ct)); // complete scan: an unseen id is absent
    }

    [Fact]
    public async Task AC4_BadProductName_IsNoGame_NothingCanBeStartedForIt()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        Meta(system.FileSystem, "val;orant.live", @"C:\Riot Games\X");
        Meta(system.FileSystem, "valorant.live&calc", @"C:\Riot Games\Y", "valorant.live&calc");

        var (result, starter, _) = await RunRemoval(system, NewProvider(system), "val;orant.live", null);

        Assert.Empty(starter.Started);
        Assert.NotEqual(NativeOutcome.Removed, result.Outcome);
    }

    [Fact]
    public async Task AC5_ClientGoneAfterTheScan_NotFound_LauncherNotFound_NothingStarted()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        Meta(system.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        var provider = NewProvider(system);
        var hub = new LauncherHub([provider]);
        hub.Update(RiotProvider.LauncherId, await provider.ScanAsync(_ct));
        system.FileSystem.DeleteFile(Client);
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(hub, system.FileSystem, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        var data = new ProgramData { DisplayName = "VALORANT", LauncherId = "riot", LauncherGameId = "valorant.live", LauncherRole = LauncherRole.Game };

        var result = await method.RunAsync(new InstalledProgram(ProgramIds.Game("riot", "valorant.live"), "VALORANT", "launcher:riot", data, [], ProgramTraits.Game, InstallPathState.NoPaths), null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.LauncherNotFound), (result.Outcome, result.Reason));
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task AC6_DiscordRemoval_FileInAGameFolder_IsNotACandidate_VanguardIsNoGameAndStaysProtected()
    {
        using var world = NewWorld();
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        Meta(world.Files, "riot_vanguard.live", @"C:\Program Files\Riot Vanguard");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        var snapshot = await world.LoadAsync();

        var discord = await Context(world, "reg:HKLM:64:Discord");
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Riot Games\VALORANT\live\discord-rpc.dll"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game && p.Data.LauncherGameId?.Contains("vanguard", StringComparison.Ordinal) == true);
        var valorant = await Context(world, "game:riot:valorant.live");
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"C:\Riot Games\VALORANT\live\Saved\a.dat"), valorant).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"C:\Program Files\Riot Vanguard\vgc.exe"), valorant), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(ClientFolder + @"\Config\x.json"), valorant), SafetyRuleId.S05);
    }

    private static async Task AddDiscord(LauncherWorld world)
    {
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
    }

    private static void Rejected(LauncherWorld world, SafetyContext context, string path) =>
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(path), context), SafetyRuleId.S05);

    [Fact]
    public async Task S1_1_UnreadableAndHugeYamlAndUnlistedFolder_ContainerStaysProtected()
    {
        using var world = NewWorld();
        Meta(world.Files, "league_of_legends.live", @"C:\Riot Games\League");
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        world.Files.InjectFault(FakeFileSystemOperation.ReadAllBytes, $@"{Data}\Metadata\valorant.live\valorant.live.product_settings.yaml", IoErrorKind.AccessDenied, times: 50);
        world.Files.AddSizedFile($@"{Data}\Metadata\big.live\big.live.product_settings.yaml", 2 * 1024 * 1024);
        await AddDiscord(world);

        var discord = await Context(world, "reg:HKLM:64:Discord");
        Rejected(world, discord, @"C:\Riot Games\VALORANT\live\discord-rpc.dll");
        var lol = await Context(world, "game:riot:league_of_legends.live");
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"C:\Riot Games\League\Saved\a.dat"), lol).IsAllowed); // the target keeps its own folder
        Rejected(world, lol, @"C:\Riot Games\VALORANT\live\x.dat");
        var provider = (RiotProvider)world.Providers[0];
        Assert.True(await provider.IsPresentAsync("valorant.live", _ct)); // incomplete scan: unknown = present
    }

    [Fact]
    public async Task S1_1_NoClient_ReadableMetadata_FolderStaysProtected()
    {
        using var world = new LauncherWorld(w => [NewProvider(w.System)]);
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        await AddDiscord(world);

        var snapshot = await world.LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        Rejected(world, await Context(world, "reg:HKLM:64:Discord"), @"C:\Riot Games\VALORANT\live\discord-rpc.dll");
    }

    [Fact]
    public async Task S1_1_AssociatedClientFolders_AreProtected_ShownGameFolderIsNot()
    {
        using var world = new LauncherWorld(w => [NewProvider(w.System)]);
        world.Files.AddFile(Client).AddFile(Data + @"\RiotClientInstalls.json",
            "{\"rc_default\":\"C:/Riot Games/Riot Client/RiotClientServices.exe\",\"associated_client\":{\"D:/Games/Other/\":\"C:/Riot Games/Riot Client/RiotClientServices.exe\"}}");
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        world.Files.AddDirectory(@"D:\Games\Other");
        await AddDiscord(world);

        Rejected(world, await Context(world, "reg:HKLM:64:Discord"), @"D:\Games\Other\discord-rpc.dll");
    }

    [Fact]
    public async Task S1_1_SameIdInRootAndSubfolder_SecondFolderStaysProtected()
    {
        using var world = NewWorld();
        world.Files.AddFile($@"{Data}\Metadata\valorant.live.product_settings.yaml", "product_install_full_path: C:/Riot Games/A\n").AddDirectory(@"C:\Riot Games\A");
        Meta(world.Files, "valorant.live", @"C:\Riot Games\B");
        await world.LoadAsync();

        var valorant = await Context(world, "game:riot:valorant.live");

        Assert.True(world.World.Guard.Evaluate(world.World.File(@"C:\Riot Games\A\x.dat"), valorant).IsAllowed);
        Rejected(world, valorant, @"C:\Riot Games\B\x.dat");
    }

    [Theory]
    [InlineData(@"C:\Riot Games\Riot Client")]
    [InlineData(@"C:\Riot Games")]
    [InlineData(@"C:\Riot Games\Riot Client\Sub")]
    [InlineData(@"C:\ProgramData\Riot Games\x")]
    [InlineData(@"D:\Stuff\Riot Vanguard\x")]
    public async Task OwnFolder_ClientContainerVanguardAndDataFolders_AreNoGameFolder(string folder)
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Riot Games\Riot Client\Config").AddFile(@"C:\Riot Games\Riot Client\Config\x.json");
        Meta(world.Files, "valorant.live", folder);

        var snapshot = await world.LoadAsync();

        Assert.Null(Game(snapshot, "valorant.live").Data.InstallLocation);
        Rejected(world, await Context(world, "game:riot:valorant.live"), @"C:\Riot Games\Riot Client\Config\x.json");
    }

    [Fact]
    public async Task R1_3_BrokenInstallList_ScanIsIncomplete_ShownGameStaysPresent()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        Meta(system.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");
        var provider = NewProvider(system);
        await provider.ScanAsync(_ct);
        system.FileSystem.DeleteFile(Data + @"\RiotClientInstalls.json");
        system.FileSystem.AddFile(Data + @"\RiotClientInstalls.json", "{ not json");
        system.FileSystem.DeleteFile($@"{Data}\Metadata\valorant.live\valorant.live.product_settings.yaml");

        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("valorant.live", _ct));
    }

    [Fact]
    public async Task R1_7_ClientInAVolumeRoot_IsNotUsed()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem, @"C:\RiotClientServices.exe");
        Meta(system.FileSystem, "valorant.live", @"C:\Riot Games\VALORANT\live");

        var scan = await NewProvider(system).ScanAsync(_ct);

        Assert.Null(scan.Executable);
        Assert.Empty(scan.Games ?? []);
    }

    [Fact]
    public async Task Scan_ExistingUninstallEntry_IsTheMergeKey_TitleFromIt()
    {
        using var world = NewWorld();
        Meta(world.Files, "valorant.live", @"C:\Riot Games\VALORANT\live");
        Entry(world, "Riot Game valorant.live").Program("VALORANT Live", "\"" + Client + "\" --uninstall-product=valorant --uninstall-patchline=live");

        var snapshot = await world.LoadAsync();

        Assert.Equal("VALORANT Live", Game(snapshot, "valorant.live").DisplayName);
        Assert.Single(snapshot.Programs, p => p.DisplayName == "VALORANT Live");
    }

    [Fact]
    public async Task P53_O1_UserDataOfTheClientIsAProtectedRootOfTheLauncher()
    {
        var system = FakeSystem.CreateDefault("alice");
        InstallClient(system.FileSystem);
        var provider = NewProvider(system);

        var scan = await provider.ScanAsync(_ct);

        var local = system.Environment.GetKnownFolder(KnownFolder.LocalAppData)!.TrimEnd('\\') + @"\Riot Games";
        Assert.Contains(local, provider.DefaultRoots);
        Assert.DoesNotContain(local, scan.DataRoots!);
        Assert.NotEqual(local, scan.InstallFolder);
    }
}
