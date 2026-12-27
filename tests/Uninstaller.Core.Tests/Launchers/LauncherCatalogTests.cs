using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>F-068 FR-1…FR-4, FR-7 on the real catalog over fakes (S-17).</summary>
public sealed class LauncherCatalogTests
{
    private static LauncherGame Game(string id, string? name = null, string? folder = null, string? key = null) =>
        new(id, name ?? id, "1.0", 123, folder ?? $@"D:\Lib\common\{id}", false, key, new LauncherRemoval(LauncherRemovalKind.Manual));

    private static TestProvider Provider(params LauncherGame[] games) => new()
    {
        Scan = new LauncherScan(true, @"D:\Launcher\l.exe", null, @"D:\Launcher", [], [LauncherWorld.Lib], games),
    };

    [Fact]
    public async Task AC1_TwoGames_TwoGameRecordsLinkedToTheLauncher_NothingElseRegisteredInTheCatalog()
    {
        using var world = new LauncherWorld(Provider(Game("A"), Game("B")));
        world.Files.AddDirectory(@"D:\Lib\common\A").AddDirectory(@"D:\Lib\common\B");

        var snapshot = await world.LoadAsync();

        var games = snapshot.Programs.Where(p => p.Traits.HasFlag(ProgramTraits.Game)).ToList();
        Assert.Equal(["game:test:A", "game:test:B"], games.Select(g => g.Id.Value));
        Assert.All(games, g => Assert.Equal("test", g.Data.LauncherId));
        Assert.Equal(@"D:\Lib\common\A", games[0].Data.InstallLocation!.Value.Value);
        Assert.Equal((123L, "1.0"), (games[0].Data.SizeBytes, games[0].Data.Version));
        // The hidden holder and the hidden launcher record are the only other launcher records.
        Assert.All(snapshot.Programs.Where(p => !p.Traits.HasFlag(ProgramTraits.Game)), p => Assert.True(p.Traits.HasFlag(ProgramTraits.Hidden)));
    }

    [Fact]
    public async Task AC2_GameMergesOnlyByTheDeclaredKey_ASimilarNameStaysASeparateRow()
    {
        using var world = new LauncherWorld(Provider(Game("A", "Shared Game", key: "SharedKey"), Game("B", "Other Game")));
        world.Registry("SharedKey").Program("Shared Game");
        world.Registry("Unrelated").Program("Other Game"); // the same name as game B, but no declared key
        world.Files.AddDirectory(@"D:\Lib\common\A").AddDirectory(@"D:\Lib\common\B");

        var snapshot = await world.LoadAsync();

        var shared = Assert.Single(snapshot.Programs, p => p.DisplayName == "Shared Game");
        Assert.Equal("reg:HKLM:64:SharedKey", shared.Id.Value);
        Assert.True(shared.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal("A", shared.Data.LauncherGameId);
        Assert.Equal(2, snapshot.Programs.Count(p => p.DisplayName == "Other Game"));
    }

    [Fact]
    public async Task AC2_TwoGamesClaimingOneUninstallKey_NothingIsMerged()
    {
        using var world = new LauncherWorld(Provider(Game("A", key: "Same"), Game("B", key: "Same")));
        world.Registry("Same").Program("Same Program");
        world.Files.AddDirectory(@"D:\Lib\common\A").AddDirectory(@"D:\Lib\common\B");

        var snapshot = await world.LoadAsync();

        var registry = Assert.Single(snapshot.Programs, p => p.Id.Value == "reg:HKLM:64:Same");
        Assert.False(registry.Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal(2, snapshot.Programs.Count(p => p.Traits.HasFlag(ProgramTraits.Game)));
    }

    [Fact]
    public async Task AC3_FolderOfTheManifestNotAcceptedUnlessAbsoluteNormalizedUnprotectedAndInsideTheLibrary()
    {
        var provider = Provider(
            Game("prog", folder: @"C:\Program Files"),
            Game("empty", folder: ""),
            Game("env", folder: @"%X%\g"),
            Game("dots", folder: @"D:\Lib\common\G\..\.."),
            Game("junction", folder: @"D:\Lib\common\J"),
            Game("outside", folder: @"D:\Other\Z"),
            Game("ok", folder: @"D:\Lib\common\Ok"));
        using var world = new LauncherWorld(provider);
        world.Files.AddDirectory(@"D:\Lib\common\Ok").AddJunction(@"D:\Lib\common\J", @"C:\Windows");

        var snapshot = await world.LoadAsync();

        string? Location(string id) => snapshot.Find(new ProgramId($"game:test:{id}"))!.Data.InstallLocation?.Value;
        foreach (var id in new[] { "prog", "empty", "env", "dots", "junction", "outside" })
        {
            Assert.Null(Location(id));
        }

        Assert.Equal(@"D:\Lib\common\Ok", Location("ok"));
        Assert.All(new[] { "prog", "junction" }, id => Assert.Equal(id, snapshot.Find(new ProgramId($"game:test:{id}"))!.Data.LauncherGameId)); // the rest of the data stays
    }

    [Fact]
    public async Task AC4_LauncherWithoutAnUninstallEntry_HiddenLauncherRecordWithoutARemovalMethod()
    {
        using var world = new LauncherWorld(Provider());

        var snapshot = await world.LoadAsync();

        var launcher = snapshot.Find(new ProgramId("launcher:test"))!;
        Assert.True(launcher.Traits.HasFlag(ProgramTraits.Hidden | ProgramTraits.Launcher));
        Assert.Equal(@"D:\Launcher", launcher.Data.InstallLocation!.Value.Value);
        var method = new LauncherUninstallMethod(world.Hub, world.Files, new CountingStarter(), new MemoryJournal(), TimeProvider.System,
            new Uninstaller.Testing.ListLogger<LauncherUninstallMethod>());
        Assert.False(await method.IsAvailableAsync(launcher, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AC4_LauncherWithItsOwnUninstallEntry_OneVisibleLauncherRow()
    {
        var provider = Provider();
        provider.Scan = provider.Scan with { UninstallKeyName = "LauncherKey" };
        using var world = new LauncherWorld(provider);
        world.Registry("LauncherKey").Program("Test Launcher");

        var snapshot = await world.LoadAsync();

        var row = Assert.Single(snapshot.Programs, p => p.DisplayName == "Test Launcher");
        Assert.True(row.Traits.HasFlag(ProgramTraits.Launcher));
        Assert.False(row.Traits.HasFlag(ProgramTraits.Hidden));
        Assert.DoesNotContain(snapshot.Programs, p => p.Id.Value == "launcher:test");
    }

    [Fact]
    public async Task AC7_ProviderThrows_StatusFailed_OtherProvidersAndCatalogWork_DefaultRootsStillHeld()
    {
        var broken = new TestProvider("broken") { ScanFailure = new InvalidOperationException("boom"), DefaultRoots = [@"D:\Broken"] };
        var good = Provider(Game("A"));
        using var world = new LauncherWorld(broken, good);
        world.Registry("Plain").Program("Plain App");
        world.Files.AddDirectory(@"D:\Lib\common\A");

        var snapshot = await world.LoadAsync();

        Assert.Equal(SourceState.Failed, snapshot.Sources["launcher:broken"].State);
        Assert.Equal(SourceState.Loaded, snapshot.Sources["launcher:test"].State);
        Assert.Contains(snapshot.Programs, p => p.DisplayName == "Plain App");
        Assert.Contains(snapshot.Programs, p => p.Id.Value == "game:test:A");
        var holder = snapshot.Find(new ProgramId("launcher-roots:broken"))!;
        Assert.True(holder.Traits.HasFlag(ProgramTraits.Hidden));
        var contribution = new LauncherAnchorContributor(world.Hub, world.World.Normalizer, new Uninstaller.Testing.ListLogger<LauncherAnchorContributor>())
            .ContributeForeignRoots(snapshot);
        Assert.Contains(contribution, c => c.Program == holder.Id && c.Path == @"D:\Broken");
    }

    [Fact]
    public async Task FR7_GameOnAMissingVolume_IsStillListedWithItsFolder()
    {
        var provider = Provider(Game("Far", folder: @"X:\Lib\common\Far"));
        provider.Scan = provider.Scan with { LibraryRoots = [@"X:\Lib"] };
        using var world = new LauncherWorld(provider);

        var snapshot = await world.LoadAsync();

        var game = snapshot.Find(new ProgramId("game:test:Far"))!;
        Assert.Equal(@"X:\Lib\common\Far", game.Data.InstallLocation!.Value.Value);
    }
}
