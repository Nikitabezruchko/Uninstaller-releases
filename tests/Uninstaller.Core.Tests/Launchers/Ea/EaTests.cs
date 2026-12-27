using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Ea;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Launchers.Ea;

/// <summary>F-065 FR-5…FR-7 (EA app) on the real catalog, anchors, index and guard over fakes (S-17: nothing is started for real).</summary>
public sealed class EaTests
{
    private const string Parent = @"SOFTWARE\EA Games";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static LauncherWorld NewWorld() =>
        new(w => [new EaProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<EaProvider>())]);

    private static void AddGame(LauncherWorld world, string name, string folder, bool confirmed = true)
    {
        var key = $@"{Parent}\{name}";
        var registry = world.World.System.Registry;
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, key);
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, key, "Install Dir", RegistryValue.String(folder + "\\"));
        world.Files.AddDirectory(folder);
        if (confirmed)
        {
            world.Files.AddFile(folder + @"\__Installer\installerdata.xml");
        }
    }

    private static InstalledProgram Merged(CatalogSnapshot snapshot, string title) => snapshot.Programs.Single(p => p.DisplayName == title);

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    [Fact]
    public async Task AC6_FolderWithInstallerData_IsAGame_WithoutIt_NotAGame()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        AddGame(world, "Fake", @"D:\EA\Fake", confirmed: false);

        var snapshot = await world.LoadAsync();

        var game = Assert.Single(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        Assert.Equal(("Foo", "ea", @"D:\EA\Foo"), (game.DisplayName, game.Data.LauncherId, game.Data.InstallLocation?.Value));
    }

    [Fact]
    public async Task AC7_MergedByEqualFolderOnly_SameNameOtherFolderIsAnotherProgram()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        world.Registry("Foo Game").Program("Foo", "\"D:\\EA\\Foo\\unins.exe\"").Text("InstallLocation", @"D:\EA\Foo");
        world.Registry("Foo Other").Program("Foo", "\"E:\\Other\\unins.exe\"").Text("InstallLocation", @"E:\Other");

        var snapshot = await world.LoadAsync();

        var foo = snapshot.Programs.Where(p => p.DisplayName == "Foo").ToList();
        Assert.Equal(2, foo.Count);
        var game = Assert.Single(foo, p => p.Data.LauncherRole == LauncherRole.Game);
        Assert.Equal("reg:HKLM:64:Foo Game", game.Id.Value);
        Assert.Single(foo, p => p.Id.Value == "reg:HKLM:64:Foo Other" && p.Data.LauncherRole != LauncherRole.Game);
    }

    [Fact]
    public async Task AC8_GameWithItsOwnUninstaller_GoesToF044_EaAppIsNotStarted()
    {
        using var world = NewWorld();
        world.Files.AddFile(@"D:\EA\Foo\unins.exe");
        AddGame(world, "Foo", @"D:\EA\Foo");
        world.Registry("Foo Game").Program("Foo", "\"D:\\EA\\Foo\\unins.exe\"").Text("InstallLocation", @"D:\EA\Foo");
        var program = Merged(await world.LoadAsync(), "Foo");
        var native = Substitute.For<INativeUninstallMethod>();
        InstalledProgram? seen = null;
        native.RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            seen = call.Arg<InstalledProgram>();
            return new NativeResult(Guid.NewGuid(), seen, NativeOutcome.Removed, TimeSpan.Zero, true, 0);
        });
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(world.Hub, world.Files, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>(), native);

        var result = await method.RunAsync(program, null, _ct);

        Assert.Equal(NativeOutcome.Removed, result.Outcome);
        Assert.Equal("registry", seen!.SourceId);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task AC8_GameWithoutAnUninstallEntry_NotFound_NothingStarted()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        var program = Merged(await world.LoadAsync(), "Foo");
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(world.Hub, world.Files, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>(), Substitute.For<INativeUninstallMethod>());

        var result = await method.RunAsync(program, null, _ct);

        Assert.Equal(NativeOutcome.NotFound, result.Outcome);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task AC9_AC10_DiscordRemoval_EaFolderFilesAreNotCandidates_OtherGameAndTheGamesContainerRejectedForAGameTarget()
    {
        using var world = NewWorld();
        var container = @"C:\Program Files\EA Games";
        AddGame(world, "A", container + @"\A");
        AddGame(world, "B", container + @"\B");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();

        var discord = await Context(world, "reg:HKLM:64:Discord");
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(container + @"\A\discord-rpc.dll"), discord), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);

        var game = await Context(world, "game:ea:" + world.Catalog.Current.Programs.Single(p => p.DisplayName == "A").Data.LauncherGameId);
        Assert.True(world.World.Guard.Evaluate(world.World.File(container + @"\A\save.dat"), game).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(container + @"\B\b.dat"), game), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(container), game), SafetyRuleId.S05);
    }

    [Fact]
    public async Task Presence_IsTheEaRecord_UnknownIdAfterACompleteScanIsAbsent()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        var provider = (EaProvider)world.Providers[0];
        var scan = await provider.ScanAsync(_ct);
        var id = scan.Games!.Single().Id;

        Assert.True(await provider.IsPresentAsync(id, _ct));
        Assert.False(await provider.IsPresentAsync("ea000000000000", _ct));
    }

    [Fact]
    public async Task S1_2_FolderWithoutInstallerData_IsNotAGame_ButStaysProtected()
    {
        using var world = NewWorld();
        AddGame(world, "Old", @"D:\EA\Old", confirmed: false);
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\EA\Old\discord-rpc.dll"), discord), SafetyRuleId.S05);
    }

    [Fact]
    public async Task S1_2_ReadErrorOnInstallerData_ScanIncomplete_FolderProtected_UnknownIdIsPresent()
    {
        using var world = NewWorld();
        AddGame(world, "Bar", @"D:\EA\Bar");
        world.Files.DenyAccess(@"D:\EA\Bar\__Installer");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        var provider = (EaProvider)world.Providers[0];

        var snapshot = await world.LoadAsync();
        var discord = await Context(world, "reg:HKLM:64:Discord");

        Assert.DoesNotContain(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(@"D:\EA\Bar\discord-rpc.dll"), discord), SafetyRuleId.S05);
        Assert.True(await provider.IsPresentAsync("ea000000000000", _ct));
    }

    [Fact]
    public async Task R1_4_BothRegistryViews_ElectronicArtsParent_InstallDirValue_OneFolderOneGame()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        var registry = world.World.System.Registry;
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, Parent + @"\Foo");
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, Parent + @"\Foo", "Install Dir", RegistryValue.String(@"D:\EA\Foo"));
        var other = @"SOFTWARE\Electronic Arts\EA Games\Baz";
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, other, "InstallDir", RegistryValue.String(@"D:\EA\Baz"));
        world.Files.AddFile(@"D:\EA\Baz\__Installer\installerdata.xml");

        var snapshot = await world.LoadAsync();

        Assert.Equal(["Baz", "Foo"], snapshot.Programs.Where(p => p.Data.LauncherRole == LauncherRole.Game).Select(p => p.DisplayName).Order());
    }

    [Fact]
    public async Task R1_4_TwoUninstallEntriesWithTheSameFolder_Ambiguous_NoMerge()
    {
        using var world = NewWorld();
        AddGame(world, "Foo", @"D:\EA\Foo");
        world.Registry("Foo A").Program("Foo A").Text("InstallLocation", @"D:\EA\Foo");
        world.Registry("Foo B").Program("Foo B").Text("InstallLocation", @"D:\EA\Foo");

        var snapshot = await world.LoadAsync();

        Assert.Contains(snapshot.Programs, p => p.DisplayName == "Foo A" && p.Data.LauncherRole != LauncherRole.Game);
        Assert.Contains(snapshot.Programs, p => p.DisplayName == "Foo B" && p.Data.LauncherRole != LauncherRole.Game);
        Assert.Single(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
    }
}
