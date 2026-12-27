using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.Gog;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Launchers.Gog;

/// <summary>F-064 FR-5…FR-8 (GOG) on the real catalog, anchors, index and guard over fakes (S-17: Galaxy and the uninstallers are never started).</summary>
public sealed class GogTests
{
    private const string Games = @"C:\GOG Games";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    private static LauncherWorld NewWorld() => new(w => [new GogProvider(w.System.Registry, w.System.FileSystem, w.System.Environment, new ListLogger<GogProvider>())]);

    private static void AddGame(LauncherWorld world, string id, string? name, string? path)
    {
        var key = @"SOFTWARE\GOG.com\Games\" + id;
        var registry = world.World.System.Registry;
        registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry32, key);
        registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, key, "gameID", RegistryValue.String(id));
        if (name is not null)
        {
            registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, key, "gameName", RegistryValue.String(name));
        }

        if (path is not null)
        {
            registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, key, "path", RegistryValue.String(path));
        }
    }

    private static InstalledProgram Merged(CatalogSnapshot snapshot, string id) => snapshot.Programs.Single(p => p.Data.LauncherGameId == id);

    private static async Task<SafetyContext> Context(LauncherWorld world, string primary) =>
        new() { Index = await world.World.IndexAsync(await world.World.CaptureAsync(primary)) };

    [Fact]
    public async Task AC7_GameWithAndWithoutAName_OneGame_MergedWithItsInnoUninstallEntry_OneRow()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\One");
        AddGame(world, "1207658930", "Witcher", Games + @"\One");
        AddGame(world, "55", null, Games + @"\Nameless");
        world.Registry("1207658930_is1").Program("Witcher", "\"C:\\GOG Games\\One\\unins000.exe\"");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Witcher");
        Assert.Equal("reg:HKLM:64:1207658930_is1", row.Id.Value);
        Assert.True(row.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal(("gog", "1207658930"), (row.Data.LauncherId, row.Data.LauncherGameId));
        Assert.Single(snapshot.Programs, p => p.Data.LauncherRole == LauncherRole.Game);
    }

    [Fact]
    public async Task AC8_GameWithItsOwnUninstaller_GoesToF044_GalaxyIsNotStarted()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\One");
        AddGame(world, "1207658930", "Witcher", Games + @"\One");
        world.Registry("1207658930_is1").Program("Witcher", "\"C:\\GOG Games\\One\\unins000.exe\"");
        var program = Merged(await world.LoadAsync(), "1207658930");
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
    public async Task AC9_GameWithoutAnUninstallEntry_NotFound_NothingStarted()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\One");
        AddGame(world, "1207658930", "Witcher", Games + @"\One");
        var program = Merged(await world.LoadAsync(), "1207658930");
        var native = Substitute.For<INativeUninstallMethod>();
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(world.Hub, world.Files, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>(), native);

        var result = await method.RunAsync(program, null, _ct);

        Assert.Equal(NativeOutcome.NotFound, result.Outcome);
        Assert.Empty(starter.Started);
        _ = native.DidNotReceiveWithAnyArgs().RunAsync(default!, default, _ct);
    }

    [Fact]
    public async Task AC10_DefaultGamesFolderIsAContainer_OtherGameAndTheFolderAreNotCandidates_NoRootOfItsOwn()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\A").AddDirectory(Games + @"\B");
        AddGame(world, "1", "Game A", Games + @"\A");
        AddGame(world, "2", "Game B", Games + @"\B");
        await world.LoadAsync();
        var context = await Context(world, "game:gog:1");

        Assert.True(world.World.Guard.Evaluate(world.World.File(Games + @"\A\save.dat"), context).IsAllowed);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Games + @"\B\b.dat"), context), SafetyRuleId.S05);
        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.Folder(Games), context), SafetyRuleId.S05);
        Assert.Empty(context.Index!.GetOwners(world.World.Path(Games + @"\stray.txt")).Programs);
    }

    [Fact]
    public async Task FR6_FolderStaysOnlyIfItExistsOrItsVolumeIsAbsent_UnsafeFolderIsRefused()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\Here");
        AddGame(world, "1", "Here Game", Games + @"\Here");
        AddGame(world, "2", "Gone Game", Games + @"\Gone");     // the volume is here, the folder is not
        AddGame(world, "3", "Away Game", @"Q:\GOG Games\Away"); // the volume is not here
        AddGame(world, "4", "Wide Game", @"C:\Program Files");

        var snapshot = await world.LoadAsync();

        string? Location(string id) => Merged(snapshot, id).Data.InstallLocation?.Value;
        Assert.Equal((Games + @"\Here", null, @"Q:\GOG Games\Away", null), (Location("1"), Location("2"), Location("3"), Location("4")));
    }

    [Fact]
    public async Task DiscordRemoval_FileInAGogGameFolder_IsNotACandidate()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\A");
        AddGame(world, "1", "Game A", Games + @"\A");
        world.Registry("Discord").Program("Discord").Text("InstallLocation", $@"{AnchorWorld.Local}\Discord");
        await world.LoadAsync();
        var context = await Context(world, "reg:HKLM:64:Discord");

        VerdictAssert.Rejected(world.World.Guard.Evaluate(world.World.File(Games + @"\A\discord-rpc.dll"), context), SafetyRuleId.S05, SafetyReason.InsideForeignRoot);
    }

    [Fact]
    public async Task Presence_IsTheRegistryRecordOfTheGame_UnknownIdAfterACompleteScanIsAbsent()
    {
        using var world = NewWorld();
        world.Files.AddDirectory(Games + @"\A");
        AddGame(world, "1", "Game A", Games + @"\A");
        var provider = (GogProvider)world.Providers[0];

        await provider.ScanAsync(_ct);

        Assert.True(await provider.IsPresentAsync("1", _ct));
        Assert.False(await provider.IsPresentAsync("999", _ct));
    }

    [Fact]
    public async Task R1_3_ClientWithItsUninstallEntry_OneLauncherRow()
    {
        using var world = NewWorld();
        world.Files.AddFile(@"C:\Program Files (x86)\GOG Galaxy\GalaxyClient.exe");
        world.World.System.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\GOG.com\GalaxyClient\paths", "client",
            RegistryValue.String(@"C:\Program Files (x86)\GOG Galaxy"));
        world.Registry("GOG Galaxy_is1").Program("GOG GALAXY");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "GOG GALAXY");
        Assert.True(row.Traits.HasFlag(ProgramTraits.Launcher));
        Assert.DoesNotContain(snapshot.Programs, p => p.Id.Value == "launcher:gog");
    }
}
