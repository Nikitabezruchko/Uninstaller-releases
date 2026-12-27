using System.Diagnostics;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Games;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Games;

/// <summary>F-067 AC-1…AC-10: games of ordinary installers, launchers and anti-cheats. Only fakes; nothing is changed (S-17).</summary>
[Collection(PerformanceCollection.Name)] // BUG-M7-05: has a wall-clock limit
public sealed class GameDetectionTests
{
    private const string Children = @"System\GameConfigStore\Children";
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeProgramSource _source = new("registry");
    private readonly ListLogger<GameDetectionEnricher> _log = new();
    private readonly RecordingFileSystem _files;
    private readonly List<ProgramRecord> _records = [];

    public GameDetectionTests()
    {
        _files = new RecordingFileSystem(_system.FileSystem);
        _system.Environment.AddVolume(@"D:\", VolumeKind.Fixed).AddVolume(@"N:\", VolumeKind.Network);
    }

    private FakeFileSystem Fs => _system.FileSystem;

    private CatalogRig Rig()
    {
        _source.Records = _records;
        var normalizer = new PathNormalizer(_system.Environment, _files);
        var checker = new InstallPathChecker(normalizer, _system.Environment, _files, new ListLogger<InstallPathChecker>());
        var enricher = new GameDetectionEnricher(checker, normalizer, _system.Environment, _files, _system.Registry, _log);
        return new CatalogRig([_source], [enricher], [new BuiltInProgramClassifier(), new LauncherClassifier(), new DetectionClassifier()], _system, _files);
    }

    private void Add(string id, string? location, string? name = null, string? publisher = null, Func<ProgramData, ProgramData>? with = null)
    {
        var data = new ProgramData
        {
            DisplayName = name ?? id,
            Publisher = publisher,
            InstallLocation = location is null ? null : new RegText(location, false),
        };
        _records.Add(CatalogRig.Rec(id, with?.Invoke(data) ?? data));
    }

    private async Task<CatalogRig> LoadAsync()
    {
        var rig = Rig();
        await rig.Catalog.LoadAsync(TestContext.Current.CancellationToken);
        return rig;
    }

    private void ConfigExe(string child, string exe) =>
        _system.Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, $@"{Children}\{child}", "MatchedExeFullPath", new RegistryStringValue(exe));

    private static ProgramTraits Traits(CatalogRig rig, string id) => rig.Program(id).Traits & (ProgramTraits.Game | ProgramTraits.Launcher | ProgramTraits.AntiCheat);

    [Fact]
    public async Task AC1_TwoGroupsAreAGame_OneGroupIsNot()
    {
        Fs.AddFile(@"C:\Games\Foo\UnityPlayer.dll").AddFile(@"C:\Games\Foo\steam_api64.dll").AddFile(@"C:\Games\Bar\steam_api64.dll").AddFile(@"C:\Games\Bar\steam_api.dll");
        Add("Foo", @"C:\Games\Foo");
        Add("Bar", @"C:\Games\Bar");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Game, Traits(rig, "Foo"));
        Assert.Equal(ProgramTraits.None, Traits(rig, "Bar")); // two files, one group (FR-4)
    }

    [Fact]
    public async Task AC2_UnrealPlusGameConfigIsAGame_UnityTwiceIsOneGroup()
    {
        Fs.AddDirectory(@"C:\Games\Ue\Engine\Binaries").AddFile(@"C:\Games\Ue\Ue.exe").AddFile(@"C:\Games\U1\UnityPlayer.dll").AddDirectory(@"C:\Games\U1\Foo_Data\Managed");
        ConfigExe("g1", @"C:\Games\Ue\Ue.exe");
        Add("Ue", @"C:\Games\Ue");
        Add("U1", @"C:\Games\U1");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Game, Traits(rig, "Ue"));
        Assert.Equal(ProgramTraits.None, Traits(rig, "U1"));
    }

    [Fact]
    public async Task AC3_RedistPlusGodotIsAGame_GameConfigOfAnotherOrTwinFolderDoesNotCount()
    {
        Fs.AddFile(@"C:\Games\Go\_CommonRedist\DirectX\DXSETUP.exe").AddFile(@"C:\Games\Go\go.exe").AddFile(@"C:\Games\Go\go.pck")
            .AddFile(@"C:\Games\Foo\steam_api.dll").AddFile(@"C:\Games\FooBar\x.exe").AddFile(@"C:\Games\Other\y.exe");
        ConfigExe("a", @"C:\Games\FooBar\x.exe");
        ConfigExe("b", @"C:\Games\Other\y.exe");
        Add("Go", @"C:\Games\Go");
        Add("Foo", @"C:\Games\Foo");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Game, Traits(rig, "Go"));
        Assert.Equal(ProgramTraits.None, Traits(rig, "Foo")); // C only: "FooBar" is not inside "Foo" (S-19)
    }

    [Fact]
    public async Task AC4_RejectedFolders_AreNeverListed()
    {
        Fs.AddFile(@"C:\Program Files\UnityPlayer.dll").AddFile(@"C:\Program Files\steam_api.dll").AddFile(@"C:\Windows\System32\UnityPlayer.dll")
            .AddFile(@"C:\Windows\System32\steam_api.dll").AddFile(@"N:\Games\X\UnityPlayer.dll").AddFile(@"N:\Games\X\steam_api.dll");
        Add("Empty", string.Empty);
        Add("Var", "%FOO%");
        Add("Pf", @"C:\Program Files");
        Add("Sys", @"C:\Windows\System32");
        Add("Net", @"N:\Games\X");

        var rig = await LoadAsync();

        foreach (var id in new[] { "Empty", "Var", "Pf", "Sys", "Net" })
        {
            Assert.Equal(ProgramTraits.None, Traits(rig, id));
        }

        Assert.Empty(_files.PathsOf(nameof(IFileSystem.EnumerateDirectory)));
    }

    [Fact]
    public void AC5_LinksAreNotFollowed_AtMost500EntriesAreRead()
    {
        for (var i = 0; i < 5000; i++)
        {
            Fs.AddFile($@"C:\Games\Big\f{i:D4}.dat");
        }

        Fs.AddDirectory(@"C:\Windows\Marker").AddFile(@"C:\Windows\Marker\UnityPlayer.dll").AddJunction(@"C:\Games\Big\aaa", @"C:\Windows");

        var facts = GameFolderReader.Read(_files, @"C:\Games\Big", new ListLogger<GameDetectionTests>(), TestContext.Current.CancellationToken);

        Assert.True(facts.EntriesRead <= GameFolderReader.MaxEntries);
        Assert.False(_files.Touched(@"C:\Windows"));
        Assert.DoesNotContain(facts.Files, f => f.Contains("UnityPlayer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task R1_1_EaPublisher_IsExactNotSubstring()
    {
        Fs.AddDirectory(@"C:\L\Ea1").AddDirectory(@"C:\L\Ea2").AddDirectory(@"C:\L\Ea3");
        Add("Ea1", @"C:\L\Ea1", "Origin", "EA");
        Add("Ea2", @"C:\L\Ea2", "Origin", "Electronic Arts");
        Add("Ea3", @"C:\L\Ea3", "Origin", "Realtek Semiconductor");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Ea1"));
        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Ea2"));
        Assert.Equal(ProgramTraits.None, Traits(rig, "Ea3"));
    }

    [Fact]
    public async Task AC6_Launchers_AreNotGames_ToolWithSimilarNameIsNot()
    {
        Fs.AddFile(@"C:\L\Steam\steam_api.dll").AddFile(@"C:\L\Steam\UnityPlayer.dll").AddFile(@"C:\L\Epic\UnityPlayer.dll").AddFile(@"C:\L\Epic\steam_api.dll")
            .AddFile(@"C:\L\Odd\steam.exe").AddFile(@"C:\L\Tools\readme.txt");
        Add("Steam", @"C:\L\Steam", "Steam", "Valve Corporation");
        Add("Epic", @"C:\L\Epic", "Epic Games Launcher", "Epic Games, Inc.");
        Add("Bnet", null, "Battle.net", "Blizzard Entertainment");
        Add("Odd", @"C:\L\Odd", "Some Client", "Someone");
        Add("Tools", @"C:\L\Tools", "Steam Tools", "Foo");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Steam"));
        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Epic"));
        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Bnet"));
        Assert.Equal(ProgramTraits.Launcher, Traits(rig, "Odd")); // by the main exe
        Assert.Equal(ProgramTraits.None, Traits(rig, "Tools"));
    }

    [Fact]
    public async Task AC7_AntiCheatInstall_IsNotAGame_GameWithAntiCheatFolderIs()
    {
        Fs.AddFile(@"C:\A\Eac\EasyAntiCheat_Setup.exe").AddFile(@"C:\A\Eac\steam_api.dll")
            .AddFile(@"C:\A\Game\EasyAntiCheat\EasyAntiCheat_Setup.exe").AddFile(@"C:\A\Game\UnityPlayer.dll").AddFile(@"C:\A\Game\steam_api.dll")
            .AddFile(@"C:\A\Raw\EasyAntiCheat_Setup.exe");
        Add("Eac", @"C:\A\Eac", "Easy Anti-Cheat", "Epic Games");
        Add("Game", @"C:\A\Game");
        Add("Raw", @"C:\A\Raw", "Foo Protection");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.AntiCheat, Traits(rig, "Eac"));
        Assert.Equal(ProgramTraits.Game, Traits(rig, "Game"));
        Assert.Equal(ProgramTraits.AntiCheat, Traits(rig, "Raw")); // by the installer in the root, no signs of a game
    }

    [Fact]
    public async Task AC8_LauncherSourceAndSystemComponentsAreNotChecked()
    {
        Fs.AddFile(@"C:\S\Src\UnityPlayer.dll").AddFile(@"C:\S\Src\steam_api.dll").AddFile(@"C:\S\Sys\steam_api.dll").AddDirectory(@"C:\S\Sys\_CommonRedist");
        Add("Src", @"C:\S\Src", with: d => d with { LauncherRole = LauncherRole.Application });
        Add("Sys", @"C:\S\Sys", with: d => d with { SystemComponent = true });

        var rig = await LoadAsync();

        Assert.Equal(DetectedKind.None, rig.Program("Src").Data.Detected);
        Assert.Equal(DetectedKind.None, rig.Program("Sys").Data.Detected);
        Assert.Equal(ProgramTraits.None, Traits(rig, "Sys"));
        Assert.DoesNotContain(_files.PathsOf(nameof(IFileSystem.EnumerateDirectory)), p => p.StartsWith(@"C:\S", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC8b_GameOfALauncherSource_KeepsItsOwnTrait()
    {
        Fs.AddFile(@"C:\S\Lg\UnityPlayer.dll");
        Add("Lg", @"C:\S\Lg", with: d => d with { LauncherRole = LauncherRole.Game, LauncherId = "steam" });

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Game, Traits(rig, "Lg"));
        Assert.Equal(DetectedKind.None, rig.Program("Lg").Data.Detected);
    }

    [Fact]
    public async Task AC9_GameConfigStoreUnreadable_GroupDIsOff_OthersAreClassified()
    {
        Fs.AddFile(@"C:\G\One\UnityPlayer.dll").AddFile(@"C:\G\One\steam_api.dll").AddFile(@"C:\G\Two\steam_api.dll").AddFile(@"C:\G\Two\two.exe");
        ConfigExe("g", @"C:\G\Two\two.exe");
        _system.Registry.InjectFault(FakeRegistryOperation.GetSubKeyNames, RegistryHive.CurrentUser, RegistryView.Registry64, Children, IoErrorKind.AccessDenied, times: 50);
        Add("One", @"C:\G\One");
        Add("Two", @"C:\G\Two");

        var rig = await LoadAsync();

        Assert.Equal(ProgramTraits.Game, Traits(rig, "One"));
        Assert.Equal(ProgramTraits.None, Traits(rig, "Two"));
        Assert.NotEmpty(_log.Entries);
    }

    [Fact]
    public async Task AC10_NothingIsChanged_Deterministic_Fast_Cancellable()
    {
        for (var i = 0; i < 1000; i++)
        {
            Fs.AddFile($@"C:\P\{i}\UnityPlayer.dll");
            if (i % 2 == 0)
            {
                Fs.AddFile($@"C:\P\{i}\steam_api.dll");
            }

            Add($"p{i}", $@"C:\P\{i}");
        }

        var watch = Stopwatch.StartNew();
        var first = await LoadAsync();
        watch.Stop();
        var second = await LoadAsync();

        Assert.True(watch.ElapsedMilliseconds <= 2000, $"took {watch.ElapsedMilliseconds} ms");
        Assert.True(_system.Mutations.IsEmpty);
        Assert.Equal(500, first.Catalog.Current.Programs.Count(p => p.Traits.HasFlag(ProgramTraits.Game)));
        Assert.Equal(
            first.Catalog.Current.Programs.Select(p => (p.Id.Value, p.Traits)).OrderBy(x => x.Value),
            second.Catalog.Current.Programs.Select(p => (p.Id.Value, p.Traits)).OrderBy(x => x.Value));

        using var cts = new CancellationTokenSource();
        Stopwatch? afterCancel = null;
        Fs.OnOperation = (op, _) =>
        {
            if (op == FakeFileSystemOperation.EnumerateDirectory && afterCancel is null)
            {
                afterCancel = Stopwatch.StartNew();
                cts.Cancel();
            }
        };
        var rig = Rig();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Catalog.LoadAsync(cts.Token));
        Assert.True(afterCancel!.ElapsedMilliseconds <= 200, $"cancel took {afterCancel.ElapsedMilliseconds} ms");
    }
}
