using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Core.Tests.Launchers;
using Uninstaller.Core.Tests.Safety;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Store;

/// <summary>F-066 FR-4…FR-6 (Xbox/Store games): the Store records of F-019 only get a mark; nothing is added, nothing is started (S-17).</summary>
public sealed class XboxGameTests : IDisposable
{
    private const string Family = "_8wekyb3d8bbwe";
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly AnchorWorld _world = new();

    public void Dispose() => _world.Dispose();

    private static PackageEntry Package(string name, string? location, PackageSignature signature = PackageSignature.Store) =>
        new(new PackageInfo($"{name}_1.0.0.0_x64_{Family[1..]}", name, name + Family, "8wekyb3d8bbwe", new Version(1, 0, 0, 0), PackageArchitecture.X64,
            PackageKind.Main, signature, PackageHealth.Ok, name, "Pub", location, null, null), null, null);

    private async Task<CatalogSnapshot> LoadAsync(bool withEnricher = true)
    {
        var files = _world.Files;
        var paths = new InstallPathChecker(_world.Normalizer, _world.System.Environment, files, new ListLogger<InstallPathChecker>());
        IProgramEnricher[] enrichers = withEnricher ? [new XboxGameEnricher(files, new ListLogger<XboxGameEnricher>())] : [];
        var catalog = new ProgramCatalog([new StoreProgramSource(_world.Packages, TestClock.Create(), new ListLogger<StoreProgramSource>())], enrichers,
            [new LauncherClassifier(), new StoreProgramClassifier()], paths, TestClock.Create(), new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(_ct);
        foreach (var program in catalog.Current.Programs)
        {
            _world.Replace(program);
        }

        return catalog.Current;
    }

    private static InstalledProgram Find(CatalogSnapshot snapshot, string name) => snapshot.Programs.Single(p => p.Data.PackageFamilyName == name + Family);

    [Fact]
    public async Task AC7_FolderInXboxGamesOrGameConfig_IsAGame_OthersAndReadErrorsAreNot_RecordCountUnchanged()
    {
        _world.Files.AddDirectory(@"D:\XboxGames\Foo\Content")
            .AddFile(@"C:\Program Files\WindowsApps\Cfg_1.0\MicrosoftGame.config")
            .AddDirectory(@"C:\Program Files\WindowsApps\Plain_1.0")
            .AddFile(@"C:\Program Files\WindowsApps\Broken_1.0\MicrosoftGame.config");
        _world.Files.InjectFault(FakeFileSystemOperation.GetEntry, @"C:\Program Files\WindowsApps\Broken_1.0\MicrosoftGame.config", IoErrorKind.AccessDenied, times: 5);
        _world.Packages.Entries =
        [
            Package("Foo", @"D:\XboxGames\Foo\Content"),
            Package("Cfg", @"C:\Program Files\WindowsApps\Cfg_1.0"),
            Package("Plain", @"C:\Program Files\WindowsApps\Plain_1.0"),
            Package("Broken", @"C:\Program Files\WindowsApps\Broken_1.0"),
            Package("Outside", @"D:\Other\XboxGames\Foo"),
            Package("Container", @"D:\XboxGames"),
        ];
        var before = await LoadAsync(withEnricher: false);

        var after = await LoadAsync();

        Assert.Equal(before.Programs.Count(), after.Programs.Count());
        Assert.Equal(["Cfg", "Foo"], after.Programs.Where(p => p.Traits.HasFlag(ProgramTraits.Game)).Select(p => p.DisplayName).Order());
        Assert.Equal(before.Programs.Select(p => p.Id.Value).Order().ToList(), after.Programs.Select(p => p.Id.Value).Order().ToList());
        Assert.All(after.Programs, p => Assert.Null(p.Data.LauncherGameId));
    }

    [Fact]
    public async Task AC8_XboxAppInstalled_GamesLinkToIt_NotInstalled_NoLink_AppAndServicesAreNeverGames()
    {
        _world.Files.AddDirectory(@"D:\XboxGames\Foo\Content").AddFile(@"C:\Program Files\WindowsApps\Microsoft.GamingApp_1\MicrosoftGame.config");
        _world.Packages.Entries =
        [
            Package("Foo", @"D:\XboxGames\Foo\Content"),
            Package("Microsoft.GamingApp", @"C:\Program Files\WindowsApps\Microsoft.GamingApp_1"),
            Package("Microsoft.GamingServices", @"D:\XboxGames\GamingServices\Content"),
            Package("Microsoft.XboxGamingOverlay", @"D:\XboxGames\Overlay\Content"),
        ];

        var withApp = await LoadAsync();

        Assert.Equal("xbox", Find(withApp, "Foo").Data.LauncherId);
        Assert.Equal(["Foo"], withApp.Programs.Where(p => p.Traits.HasFlag(ProgramTraits.Game)).Select(p => p.DisplayName));

        _world.Packages.Entries = [Package("Foo", @"D:\XboxGames\Foo\Content")];
        var withoutApp = await LoadAsync();

        Assert.True(Find(withoutApp, "Foo").Traits.HasFlag(ProgramTraits.Game));
        Assert.Null(Find(withoutApp, "Foo").Data.LauncherId);
    }

    [Fact]
    public async Task AC9_RootIsTheContentFolder_ContainersAreNotRoots_NeighbourGameIsNotACandidate()
    {
        _world.Files.AddDirectory(@"D:\XboxGames\Foo\Content").AddDirectory(@"D:\XboxGames\Bar\Content");
        _world.Packages.Entries =
        [
            Package("Foo", @"D:\XboxGames\Foo\Content"),
            Package("Bar", @"D:\XboxGames\Bar\Content"),
            Package("Win", @"C:\Program Files\WindowsApps\Win_1.0"),
        ];
        await LoadAsync();

        var foo = await _world.CaptureAsync("pfn:Foo" + Family);
        var roots = AnchorWorld.Roots(foo.Primary);
        Assert.Contains(@"D:\XboxGames\Foo\Content", roots);
        Assert.DoesNotContain(roots, r => r is @"D:\XboxGames" or @"D:\XboxGames\Foo" || r.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase));
        var context = new SafetyContext { Index = await _world.IndexAsync(foo) };
        VerdictAssert.Rejected(_world.Guard.Evaluate(_world.File(@"D:\XboxGames\Bar\Content\save.dat"), context), SafetyRuleId.S05);
        var win = await _world.CaptureAsync("pfn:Win" + Family);
        Assert.DoesNotContain(AnchorWorld.Roots(win.Primary), r => r.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)); // S-03
    }

    [Fact]
    public async Task R1_1_MarkSurvivesRepeatedRefreshes_LinkFollowsTheXboxApp()
    {
        _world.Files.AddDirectory(@"D:\XboxGames\Foo\Content");
        var files = _world.Files;
        var paths = new InstallPathChecker(_world.Normalizer, _world.System.Environment, files, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog([new StoreProgramSource(_world.Packages, TestClock.Create(), new ListLogger<StoreProgramSource>())],
            [new XboxGameEnricher(files, new ListLogger<XboxGameEnricher>())], [new LauncherClassifier(), new StoreProgramClassifier()], paths,
            TestClock.Create(), new ListLogger<ProgramCatalog>());
        _world.Packages.Entries = [Package("Foo", @"D:\XboxGames\Foo\Content"), Package("Microsoft.GamingApp", @"C:\Program Files\WindowsApps\App_1")];

        await catalog.LoadAsync(_ct);
        await catalog.RefreshAsync(null, _ct);
        await catalog.RefreshAsync(null, _ct);

        Assert.True(Find(catalog.Current, "Foo").Traits.HasFlag(ProgramTraits.Game));
        Assert.Equal("xbox", Find(catalog.Current, "Foo").Data.LauncherId);

        _world.Packages.Entries = [Package("Foo", @"D:\XboxGames\Foo\Content")];
        await catalog.RefreshAsync(null, _ct);

        Assert.True(Find(catalog.Current, "Foo").Traits.HasFlag(ProgramTraits.Game));
        Assert.Null(Find(catalog.Current, "Foo").Data.LauncherId);
    }

    [Fact]
    public async Task S15_SystemComponentOrFrameworkWithAGameConfig_IsNotAGame()
    {
        _world.Files.AddFile(@"D:\XboxGames\Sys\Content\MicrosoftGame.config");
        _world.Packages.Entries =
        [
            Package("Sys", @"D:\XboxGames\Sys\Content", PackageSignature.System),
            new(Package("Fw", @"D:\XboxGames\Sys\Content").Package! with { Kind = PackageKind.Framework }, null, null),
        ];

        var snapshot = await LoadAsync();

        Assert.DoesNotContain(snapshot.Programs, p => p.Traits.HasFlag(ProgramTraits.Game));
        var sink = new Sink();
        var system = _world.Add("pfn:Marked" + Family, "Marked", configure: d => d with
        {
            InstallerType = InstallerType.Store, PackageFamilyName = "Marked" + Family, SystemComponent = true, InstallLocation = AnchorWorld.Text(@"D:\XboxGames\Sys\Content"),
        });
        await new XboxGameEnricher(_world.Files, new ListLogger<XboxGameEnricher>()).EnrichAsync(_world.Snapshot(), sink, _ct);
        Assert.Empty(sink.Patches);
        Assert.NotNull(system);
    }

    private sealed class Sink : IPatchSink
    {
        public IReadOnlyCollection<ProgramPatch> Patches { get; private set; } = [];

        public void Submit(IReadOnlyCollection<ProgramPatch> patches) => Patches = patches;
    }

    [Fact]
    public async Task AC10_StoreGame_IsNotAvailableForTheLauncherMethod_RemovalStaysWithF046()
    {
        _world.Files.AddDirectory(@"D:\XboxGames\Foo\Content");
        _world.Packages.Entries = [Package("Foo", @"D:\XboxGames\Foo\Content"), Package("Microsoft.GamingApp", @"C:\Program Files\WindowsApps\App_1")];
        var game = Find(await LoadAsync(), "Foo");
        var starter = new CountingStarter();
        var method = new LauncherUninstallMethod(new LauncherHub([]), _world.Files, starter, new MemoryJournal(), TestClock.Create(), new ListLogger<LauncherUninstallMethod>());

        Assert.False(await method.IsAvailableAsync(game, _ct));
        Assert.Null(method.RemovalKindOf(game));
        Assert.Empty(starter.Started);
    }
}
