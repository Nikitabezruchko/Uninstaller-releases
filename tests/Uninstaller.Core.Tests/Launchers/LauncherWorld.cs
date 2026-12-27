using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>A scripted launcher provider (S-17: no real launcher, no real file).</summary>
internal sealed class TestProvider(string id = "test") : ILauncherProvider
{
    private int _calls;

    public string Id { get; } = id;

    public IReadOnlyList<string> DefaultRoots { get; set; } = [];

    public LauncherScan Scan { get; set; } = LauncherScan.NotFound;

    public Exception? ScanFailure { get; set; }

    /// <summary>Presence answers by call number (the last one repeats). Default: always present.</summary>
    public Func<int, bool> Presence { get; set; } = _ => true;

    public int PresenceCalls => Volatile.Read(ref _calls);

    public Task<LauncherScan> ScanAsync(CancellationToken ct) =>
        ScanFailure is { } failure ? Task.FromException<LauncherScan>(failure) : Task.FromResult(Scan);

    public Task<bool> IsPresentAsync(string gameId, CancellationToken ct) =>
        Task.FromResult(Presence(Interlocked.Increment(ref _calls) - 1));
}

/// <summary>Real catalog (registry + launcher sources + classifiers) over the fakes, plus the F-027 world with the launcher contributor.</summary>
internal sealed class LauncherWorld : IDisposable
{
    public const string Lib = @"D:\Lib";

    public LauncherWorld(params TestProvider[] providers)
        : this(_ => providers)
    {
    }

    /// <summary>For providers that read the fake system of the world (a real provider over fakes).</summary>
    public LauncherWorld(Func<AnchorWorld, ILauncherProvider[]> createProviders)
    {
        World = new AnchorWorld();
        var providers = createProviders(World);
        Providers = providers;
        Files.AddDirectory(@"D:\Lib").AddDirectory(@"D:\Lib\common");
        Hub = new LauncherHub(providers);
        var checker = new LauncherPathChecker(World.Normalizer, World.System.Environment, Files, World.Settings, new ListLogger<LauncherPathChecker>());
        var sources = new List<IProgramSource>
        {
            new RegistryProgramSource(new RegistryUninstallReader(World.System.Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>())),
        };
        sources.AddRange(providers.Select(p => new LauncherProgramSource(p, Hub, checker, new ListLogger<LauncherProgramSource>())));
        var paths = new InstallPathChecker(World.Normalizer, World.System.Environment, Files, new ListLogger<InstallPathChecker>());
        Catalog = new ProgramCatalog(sources, [], [new BuiltInProgramClassifier(), new LauncherClassifier()], paths, TestClock.Create(),
            new ListLogger<ProgramCatalog>());
        World.Contributors.Add(new LauncherAnchorContributor(Hub, World.Normalizer, new ListLogger<LauncherAnchorContributor>()));
    }

    public ILauncherProvider[] Providers { get; }

    public AnchorWorld World { get; }

    public FakeFileSystem Files => World.Files;

    public LauncherHub Hub { get; }

    public ProgramCatalog Catalog { get; }

    public async Task<CatalogSnapshot> LoadAsync()
    {
        await Catalog.LoadAsync(TestContext.Current.CancellationToken);
        foreach (var program in Catalog.Current.Programs)
        {
            World.Replace(program);
        }

        return Catalog.Current;
    }

    public UninstallKeyBuilder Registry(string keyName) => UninstallKeyBuilder.Machine64(World.System.Registry, keyName);

    public void Dispose() => World.Dispose();
}
