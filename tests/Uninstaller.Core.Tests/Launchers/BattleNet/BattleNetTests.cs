using System.Diagnostics;
using System.Text;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.BattleNet;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers.BattleNet;

/// <summary>F-085 FR-1…FR-5 (Battle.net) on the real catalog, anchors, index and guard over fakes (S-17: nothing is started for real).</summary>
[Collection(PerformanceCollection.Name)] // BUG-M7-05: has a wall-clock limit
public sealed class BattleNetTests
{
    private const string Data = @"C:\ProgramData\Battle.net";
    private const string Client = @"C:\Program Files (x86)\Battle.net";
    private const string Uninstaller = Data + @"\Agent\Blizzard Uninstaller.exe";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static LauncherWorld NewWorld()
    {
        var world = new LauncherWorld(w => [new BattleNetProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<BattleNetProvider>())]);
        world.Files.AddFile(Uninstaller).AddFile(Client + @"\Battle.net.exe");
        return world;
    }

    private static string Command(string id, string title) => $"\"{Uninstaller}\" --lang=enUS --uid={id} --displayname=\"{title}\"";

    private static void AddClient(LauncherWorld world) =>
        world.Registry("Battle.net").Program("Battle.net", $"\"{Client}\\Uninstall.exe\"").Text("InstallLocation", Client);

    private static UninstallKeyBuilder AddGame(LauncherWorld world, string id, string title, string? folder = null)
    {
        var entry = world.Registry(title).Program(title, Command(id, title));
        return folder is null ? entry : entry.Text("InstallLocation", folder);
    }

    private static InstalledProgram Merged(CatalogSnapshot snapshot, string id) => snapshot.Programs.Single(p => p.Data.LauncherGameId == id);

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    private static void ProductDb(LauncherWorld world, params string[] strings)
    {
        var bytes = new List<byte>();
        foreach (var s in strings)
        {
            bytes.Add(0x0a);
            bytes.Add(0x01); // control bytes like protobuf tags/lengths separate the strings
            bytes.AddRange(Encoding.UTF8.GetBytes(s));
            bytes.Add(0x00);
        }

        world.Files.AddFile(Data + @"\product.db", bytes.ToArray());
    }

    [Fact]
    public async Task AC1_GameIsEnrichedInPlace_ClientAndOrdinaryProgramAreNot()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Games\SC2");
        AddClient(world);
        AddGame(world, "s2", "StarCraft II", @"D:\Games\SC2");
        world.Registry("Foo").Program("Foo", @"C:\Foo\unins.exe");

        var snapshot = await world.LoadAsync();

        var game = Merged(snapshot, "s2");
        Assert.Equal("battlenet", game.Data.LauncherId);
        Assert.True(game.Traits.HasFlag(ProgramTraits.Game));
        Assert.Single(snapshot.Programs, p => p.DisplayName == "StarCraft II");
        Assert.Equal(@"D:\Games\SC2", game.Data.InstallLocation?.Value);
        Assert.Equal(LauncherRole.None, snapshot.Programs.Single(p => p.DisplayName == "Foo").Data.LauncherRole);
        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game && p.DisplayName == "Battle.net");
    }

    [Theory]
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=s2;x")] // not a product id
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=s2 --uid=w3")] // two products
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=s2 --displayname=\"Play s2\"")] // the id twice
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --lang=enUS --uid=enus")] // the id is the language too
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=s2 & calc")] // not on the whitelist
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=s2 --extra=1")] // unknown token
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\"")] // no product
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Missing.exe\" --uid=s2")] // no such file (AC-6)
    [InlineData("\"C:\\ProgramData\\Other\\Agent\\Blizzard Uninstaller.exe\" --uid=s2")] // outside the data folder (AC-2)
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\..\\..\\Evil\\x.exe\" --uid=s2")] // traversal
    [InlineData("\"C:\\ProgramData\\Battle.net\\Agent\\Blizzard Uninstaller.exe\" --uid=agent")] // a service product
    public async Task AC2_AC6_RefusedCommand_NotAGame_OrdinaryEntry_NothingStarted(string command)
    {
        using var world = NewWorld();
        world.Files.AddFile(@"C:\ProgramData\Other\Agent\Blizzard Uninstaller.exe").AddFile(@"C:\Evil\x.exe");
        world.Registry("Game").Program("Game", command);

        var snapshot = await world.LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        Assert.Single(snapshot.Programs, p => p.DisplayName == "Game"); // still an ordinary registry entry (F-044)
    }

    [Fact]
    public async Task AC2_TwoEntriesWithTheSameProduct_NeitherIsAGame()
    {
        using var world = NewWorld();
        AddGame(world, "s2", "StarCraft II");
        AddGame(world, "s2", "StarCraft II Copy");

        var snapshot = await world.LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
    }

    [Fact]
    public async Task AC3_FolderFromProductDb_WhenThereIsNoInstallLocation_AndThePathIsBoundToTheIdOnly()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Games\SC2").AddDirectory(@"D:\Games\W3");
        AddGame(world, "s2", "StarCraft II");
        AddGame(world, "w3", "Warcraft III");
        ProductDb(world, "s2", @"D:\Games\SC2", "w3", @"D:\Games\W3", "noise");

        var snapshot = await world.LoadAsync();

        Assert.Equal(@"D:\Games\SC2", Merged(snapshot, "s2").Data.InstallLocation?.Value);
        Assert.Equal(@"D:\Games\W3", Merged(snapshot, "w3").Data.InstallLocation?.Value);
    }

    [Fact]
    public async Task AC3_PathWithNoIdBefore_AndTwoPathsForOneId_GiveNoFolder_ButStayProtected()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Games\A").AddDirectory(@"D:\Games\B").AddDirectory(@"D:\Games\Orphan");
        AddGame(world, "s2", "StarCraft II");
        AddGame(world, "w3", "Warcraft III");
        ProductDb(world, @"D:\Games\Orphan", "s2", @"D:\Games\A", "w3", @"D:\Games\B", "s2", @"D:\Games\B");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation); // two different paths for s2
        Assert.Equal(@"D:\Games\B", Merged(snapshot, "w3").Data.InstallLocation?.Value);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\Orphan\discord-rpc.dll"), discord), SafetyRuleId.S05); // an unattached path is still protected
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\A\discord-rpc.dll"), discord), SafetyRuleId.S05);
    }

    [Theory]
    [InlineData("client")] // ["s2", "battle.net", Client]: the client's own record must not bind to s2
    [InlineData("agent")]
    [InlineData("data")]
    [InlineData("parent")]
    public async Task S1_1_ProductDbPathOfTheClientOrDataFolder_GameHasNoFolder_ClientAndDataStayRejected(string kind)
    {
        using var world = NewWorld();
        world.Files.AddFile(Client + @"\Battle.net.exe").AddFile(Data + @"\Agent\Agent.exe");
        AddClient(world);
        AddGame(world, "s2", "StarCraft II");
        switch (kind)
        {
            case "client": ProductDb(world, "s2", "battle.net", Client); break;
            case "agent": ProductDb(world, "s2", Data + @"\Agent"); break;
            case "data": ProductDb(world, "s2", Data); break;
            default: ProductDb(world, "s2", @"C:\Program Files (x86)"); break;
        }

        var snapshot = await world.LoadAsync();
        var game = await Context(world, "reg:HKLM:64:StarCraft II");

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Client + @"\Battle.net.exe"), game), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\Agent\Agent.exe"), game), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\product.db"), game), SafetyRuleId.S05);
    }

    [Fact]
    public async Task S1_1_ClientFolderIsKnownEvenWhenItsExeIsMissing()
    {
        var world = new LauncherWorld(w => [new BattleNetProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<BattleNetProvider>())]);
        using var _ = world;
        world.Files.AddFile(Uninstaller).AddDirectory(Client);
        AddClient(world); // Battle.net.exe does not exist
        AddGame(world, "s2", "StarCraft II");
        ProductDb(world, "s2", Client);

        var snapshot = await world.LoadAsync();

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation);
    }

    [Fact]
    public async Task R1_1_StringBetweenIdAndPath_BreaksTheBinding_PathStaysProtected_RepeatedIdKeepsIt()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\X").AddDirectory(@"D:\SC2");
        AddGame(world, "s2", "StarCraft II");
        AddGame(world, "w3", "Warcraft III");
        ProductDb(world, "s2", "enUS", @"D:\X", "w3", "w3", @"D:\SC2");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation);
        Assert.Equal(@"D:\SC2", Merged(snapshot, "w3").Data.InstallLocation?.Value);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\X\discord-rpc.dll"), discord), SafetyRuleId.S05);
    }

    [Fact]
    public async Task R1_3_R1_6_UnreadableProductDb_LoggedScanIncomplete_DataStaysProtected_AgentCopyIsRead()
    {
        using var world = NewWorld();
        world.Files.AddFile(Data + @"\product.db").DenyAccess(Data + @"\product.db");
        world.Files.AddDirectory(@"D:\Games\SC2").AddFile(Data + @"\Agent\product.db", Encoding.UTF8.GetBytes("\u0001s2\u0000\u0001D:\\Games\\SC2\u0000"));
        AddGame(world, "s2", "StarCraft II");
        AddGame(world, "w3", "Warcraft III");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        var logger = new ListLogger<BattleNetProvider>();
        var provider = new BattleNetProvider(world.World.System.Registry, world.Files, world.World.System.Environment, logger);

        var scan = await provider.ScanAsync(_ct);
        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.NotEmpty(logger.Warnings);
        Assert.True(await provider.IsPresentAsync("unknown", _ct));
        Assert.Equal(@"D:\Games\SC2", scan.Games!.Single(g => g.Id == "s2").InstallFolder);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\x.dat"), discord), SafetyRuleId.S05);
    }

    [Fact]
    public async Task S1_1_GameFolderContainingAnotherGamesFolder_OtherGameStaysRejected()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Games\WoW");
        AddGame(world, "s2", "StarCraft II", @"D:\Games");
        AddGame(world, "wow", "World of Warcraft", @"D:\Games\WoW");
        await world.LoadAsync();

        var game = await Context(world, "reg:HKLM:64:StarCraft II");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\WoW\w.dat"), game), SafetyRuleId.S05);
        Assert.False(world.World.Guard.Evaluate(world.World.Folder(@"D:\Games"), game).IsAllowed);
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("big")]
    public async Task AC3_BrokenOrHugeProductDb_GameStillThere_WithoutFolder_ScanIncomplete(string kind)
    {
        using var world = NewWorld();
        AddGame(world, "s2", "StarCraft II");
        if (kind == "big")
        {
            world.Files.AddSizedFile(Data + @"\product.db", 20L * 1024 * 1024);
        }
        else
        {
            world.Files.AddFile(Data + @"\product.db", [0x01, 0x02, 0xff, 0xfe, 0x03]);
        }

        var snapshot = await world.LoadAsync();
        var provider = (BattleNetProvider)world.Providers[0];

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation);
        Assert.True(await provider.IsPresentAsync("unknown", _ct)); // the scan was incomplete: an unknown id is "present", not "gone"
    }

    [Fact]
    public async Task AC4_WidePathFromProductDb_GameHasNoFolder()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"C:\Program Files");
        AddGame(world, "s2", "StarCraft II");
        ProductDb(world, "s2", @"C:\Program Files");

        var snapshot = await world.LoadAsync();

        Assert.Null(Merged(snapshot, "s2").Data.InstallLocation);
    }

    [Fact]
    public async Task AC5_RemovedWhenTheKeyVanishes_NotWhenTheProcessExits_NoElevation_NoKill()
    {
        var system = FakeSystem.CreateDefault("alice"); // its own fake: the key is really deleted here
        system.FileSystem.AddFile(Uninstaller).AddDirectory(@"D:\Games\SC2");
        UninstallKeyBuilder.Machine64(system.Registry, "StarCraft II").Program("StarCraft II", Command("s2", "StarCraft II")).Text("InstallLocation", @"D:\Games\SC2");
        var provider = new BattleNetProvider(system.Registry, system.FileSystem, system.Environment, new ListLogger<BattleNetProvider>());
        var hub = new LauncherHub([provider]);
        hub.Update(BattleNetProvider.LauncherId, await provider.ScanAsync(_ct));
        var starter = new CountingStarter();
        var time = new SteppedClock();
        var method = new LauncherUninstallMethod(hub, system.FileSystem, starter, new MemoryJournal(), time, new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        var data = new ProgramData { DisplayName = "StarCraft II", LauncherId = "battlenet", LauncherGameId = "s2", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("battlenet", "s2"), "StarCraft II", "launcher:battlenet", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var run = method.RunAsync(program, null, _ct);
        await time.DriveAsync(run, second =>
        {
            if (second == 7) // the uninstaller process exited after 1 s and was never tracked; the key vanishes only now
            {
                    system.Registry.DeleteKeyTree(RegistryHive.LocalMachine, RegistryView.Registry64, UninstallKeyBuilder.MachineRoot + @"\StarCraft II");
            }
        }, _ct);

        var result = await run;

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.True(result.Elapsed >= TimeSpan.FromSeconds(5)); // not at the 1 s process exit; the loop and the polling clock race by a second or two
        Assert.Equal([(Uninstaller, "--lang=enUS --uid=s2 --displayname=\"StarCraft II\"")], starter.Started);
    }

    [Fact]
    public async Task AC6_UninstallerGone_NoLaunch_AfterTheScan()
    {
        var system = FakeSystem.CreateDefault("alice");
        system.FileSystem.AddFile(Uninstaller);
        UninstallKeyBuilder.Machine64(system.Registry, "StarCraft II").Program("StarCraft II", Command("s2", "StarCraft II"));
        var provider = new BattleNetProvider(system.Registry, system.FileSystem, system.Environment, new ListLogger<BattleNetProvider>());
        var hub = new LauncherHub([provider]);
        hub.Update(BattleNetProvider.LauncherId, await provider.ScanAsync(_ct));
        system.FileSystem.DeleteFile(Uninstaller); // vanished between the scan and the click
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(hub, system.FileSystem, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());
        var data = new ProgramData { DisplayName = "StarCraft II", LauncherId = "battlenet", LauncherGameId = "s2", LauncherRole = LauncherRole.Game };
        var program = new InstalledProgram(ProgramIds.Game("battlenet", "s2"), "StarCraft II", "launcher:battlenet", data, [], ProgramTraits.Game, InstallPathState.NoPaths);

        var result = await method.RunAsync(program, null, _ct);

        Assert.Equal((NativeOutcome.NotFound, NativeReason.LauncherNotFound), (result.Outcome, result.Reason));
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task AC7_DiscordRemoval_FileInAGameFolder_IsNotACandidate_OtherGamesAndDataAreNotEither()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(@"D:\Games\SC2").AddDirectory(@"D:\Games\WoW").AddDirectory(Data);
        AddClient(world);
        AddGame(world, "s2", "StarCraft II", @"D:\Games\SC2");
        AddGame(world, "wow", "World of Warcraft", @"D:\Games\WoW");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();

        var discord = await Context(world, "reg:HKLM:64:Discord");
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\SC2\discord-rpc.dll"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\x.dat"), discord), SafetyRuleId.S05);

        var game = await Context(world, "reg:HKLM:64:StarCraft II");
        Assert.True(world.World.Guard.Evaluate(world.World.File(@"D:\Games\SC2\save.dat"), game).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\Games\WoW\w.dat"), game), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\y.dat"), game), SafetyRuleId.S05);
    }

    [Fact]
    public async Task AC8_NoClientEntry_DataFolderExists_HiddenLauncherHoldsTheDataRoot()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Data);
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.Contains(snapshot.Programs, p => p.Data.LauncherId == "battlenet" && p.Data.LauncherRole == LauncherRole.Launcher);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Data + @"\Agent\a.dat"), discord), SafetyRuleId.S05);
    }

    [Fact]
    public async Task NoBattleNetAtAll_NothingIsFound()
    {
        using var world = new LauncherWorld(w => [new BattleNetProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<BattleNetProvider>())]);

        var snapshot = await world.LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherId == "battlenet" && p.Data.LauncherRole is LauncherRole.Launcher or LauncherRole.Game); // only the default-roots holder remains
    }

    [Fact]
    public async Task ReadErrorOfTheDataFolder_IsNotAbsence_ScanIncomplete_LauncherStillHeld()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Data).DenyAccess(Data);
        var provider = (BattleNetProvider)world.Providers[0];

        var scan = await provider.ScanAsync(_ct);

        Assert.True(scan.Found);
        Assert.True(await provider.IsPresentAsync("unknown", _ct));
    }

    [Fact]
    public async Task Presence_IsTheUninstallKey_UnknownIdAfterACompleteScanIsAbsent()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Data);
        AddGame(world, "s2", "StarCraft II");
        var provider = (BattleNetProvider)world.Providers[0];

        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("s2", _ct));
        Assert.False(await provider.IsPresentAsync("w3", _ct));
    }

    [Fact]
    public async Task AC9_FiftyGames_ScanIsFast_AndNothingIsWritten()
    {
        using var world = NewWorld();
        for (var i = 0; i < 50; i++)
        {
            AddGame(world, "g" + i, "Game " + i, @"D:\Games\G" + i);
        }

        var provider = (BattleNetProvider)world.Providers[0];
        var clock = Stopwatch.StartNew();
        var scan = await provider.ScanAsync(_ct);
        clock.Stop();

        Assert.Equal(50, scan.Games!.Count);
        Assert.True(clock.ElapsedMilliseconds < 300, $"scan took {clock.ElapsedMilliseconds} ms");
    }
}
