using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Testing.Scenarios;

/// <summary>
/// F-087: a declarative world on the fakes (S-17) and the REAL leftover pipeline over it — registry catalog → anchors → foreign index
/// → scanner (file and registry providers, SafetyGuard with S-05 and S-09). No component of the pipeline is replaced.
/// </summary>
public sealed class ScenarioWorld
{
    public const string Profile = @"C:\Users\u";
    public const string Roaming = Profile + @"\AppData\Roaming";
    public const string Local = Profile + @"\AppData\Local";

    private const string SharedDllsKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\SharedDLLs";

    private readonly Dictionary<string, string> _declaredRoots = new(StringComparer.Ordinal);
    private readonly SettingsStub _settings = new();
    private int _providerCalls;

    public ScenarioWorld()
    {
        System = FakeSystem.CreateDefault("u");
        Normalizer = new PathNormalizer(System.Environment, System.FileSystem);
    }

    public FakeSystem System { get; }

    public FakeFileSystem Files => System.FileSystem;

    public FakeRegistry Registry => System.Registry;

    public FakeSystemEnvironment Environment => System.Environment;

    public PathNormalizer Normalizer { get; }

    /// <summary>Raw InstallLocation of every declared program by display name (for the FR-4.6 invariant).</summary>
    public IReadOnlyDictionary<string, string> DeclaredRoots => _declaredRoots;

    public ListLogger<AnchorService> AnchorLog { get; } = new();

    public ListLogger<SafetyGuard> GuardLog { get; } = new();

    /// <summary>Calls of the leftover providers over all scans of the world (S-15).</summary>
    public int ProviderCalls => _providerCalls;

    public ScenarioWorld Quarantine(string current, params string[] previous)
    {
        _settings.Current = new AppSettings { QuarantineFolder = current, PreviousQuarantineFolders = new PathList(previous) };
        return this;
    }

    /// <summary>An Uninstall record in HKLM (64-bit view).</summary>
    public ScenarioWorld Program(
        string keyName,
        string name,
        string? location = null,
        string? uninstall = null,
        string? publisher = null,
        string? icon = null,
        string? parentKeyName = null,
        bool systemComponent = false,
        bool msi = false)
    {
        var key = UninstallKeyBuilder.Machine64(Registry, keyName).Program(name, uninstall);
        if (location is not null)
        {
            key.Text("InstallLocation", location);
            _declaredRoots[name] = location;
        }

        if (publisher is not null)
        {
            key.Text("Publisher", publisher);
        }

        if (icon is not null)
        {
            key.Text("DisplayIcon", icon);
        }

        if (parentKeyName is not null)
        {
            key.Text("ParentKeyName", parentKeyName);
        }

        if (systemComponent)
        {
            key.Number("SystemComponent", 1);
        }

        if (msi)
        {
            key.Number("WindowsInstaller", 1);
        }

        return this;
    }

    public ScenarioWorld File(params string[] paths)
    {
        foreach (var path in paths)
        {
            Files.AddFile(path, "x");
        }

        return this;
    }

    public ScenarioWorld Folder(params string[] paths)
    {
        foreach (var path in paths)
        {
            Files.AddDirectory(path);
        }

        return this;
    }

    public ScenarioWorld UserKey(string subKey, string valueName = "Version", string value = "1")
    {
        Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, subKey, valueName, RegistryValue.String(value));
        return this;
    }

    /// <summary>The SharedDLLs counter of a file (adds or changes it).</summary>
    public ScenarioWorld SharedDll(string path, uint count)
    {
        Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedDllsKey, path, RegistryValue.DWord(count));
        return this;
    }

    /// <summary>A guard as in the composition root; a new one reads the settings and the registry afresh.</summary>
    public SafetyGuard Guard() => new(
        Normalizer, Environment, Files, Registry, _settings,
        [new ForeignRootRule(), new SharedFileRule(Registry, Normalizer, new ListLogger<SharedFileRule>())], GuardLog);

    /// <summary>The foreign-install index of the CURRENT world for already captured targets.</summary>
    public async Task<(ForeignInstallIndex Index, CatalogSnapshot Catalog)> IndexAsync(RemovalTargets targets, CancellationToken ct)
    {
        var catalog = await CatalogAsync(ct).ConfigureAwait(false);
        return (await Anchors().BuildIndexAsync(catalog, targets, ct).ConfigureAwait(false), catalog);
    }

    /// <summary>The leftover search for the program with this display name.</summary>
    public Task<ScenarioScan> ScanAsync(string displayName, CancellationToken ct) => ScanAsync(displayName, [], ct);

    /// <summary>The leftover search for the program with this display name and additional targets (F-069: games chosen with a launcher).</summary>
    public async Task<ScenarioScan> ScanAsync(string displayName, IReadOnlyList<string> additional, CancellationToken ct)
    {
        var catalog = await CatalogAsync(ct).ConfigureAwait(false);
        var program = catalog.Programs.Single(p => p.DisplayName == displayName);
        var anchors = Anchors();
        var targets = await anchors.CaptureTargetsAsync(
            catalog, program.Id, [.. additional.Select(n => catalog.Programs.Single(p => p.DisplayName == n).Id)], ct).ConfigureAwait(false);
        var index = await anchors.BuildIndexAsync(catalog, targets, ct).ConfigureAwait(false);

        var paths = new RegistryValuePathReader(Normalizer);
        var scanner = new LeftoverScanner(
            [
                new CountingProvider(new FileLeftoverProvider(Environment, Files, Registry, Normalizer, new ListLogger<FileLeftoverProvider>()), this),
                new CountingProvider(new RegistryLeftoverProvider(Registry, Files, Environment, Normalizer, paths, new ListLogger<RegistryLeftoverProvider>()), this),
            ],
            Guard(),
            _settings,
            new FolderConsolidator(Files, Registry, Environment, Normalizer, paths, new ListLogger<FolderConsolidator>()),
            new ScanOptions(4),
            TestClock.Create(),
            new ListLogger<LeftoverScanner>());

        var result = await scanner.ScanAsync(new ScanRequest(targets, index, catalog), null, ct).ConfigureAwait(false);
        return new ScenarioScan(result, targets, index, catalog);
    }

    private AnchorService Anchors() =>
        new(Normalizer, Environment, Files, Registry, new FakePackageManager(), _settings, [], AnchorLog);

    private async Task<CatalogSnapshot> CatalogAsync(CancellationToken ct)
    {
        var reader = new RegistryUninstallReader(Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
        var checker = new InstallPathChecker(Normalizer, Environment, Files, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog(
            [new RegistryProgramSource(reader)], [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
        await catalog.LoadAsync(ct).ConfigureAwait(false);
        return catalog.Current;
    }

    private sealed class CountingProvider(IFindingProvider inner, ScenarioWorld world) : IFindingProvider
    {
        public string Id => inner.Id;

        public IReadOnlyList<FindingGroup> Groups => inner.Groups;

        public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref world._providerCalls);
            return inner.ScanAsync(context, ct);
        }
    }

    private sealed class SettingsStub : ISettingsStore
    {
        public AppSettings Current { get; set; } = new() { QuarantineFolder = @"C:\$UninstallerQuarantine" };

        public event EventHandler<SettingsChangedEventArgs>? Changed
        {
            add { }
            remove { }
        }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task<SettingsSaveResult> SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("A scenario never saves settings.");
    }
}

/// <summary>One leftover search of a <see cref="ScenarioWorld"/> and what it was made with.</summary>
public sealed record ScenarioScan(ScanResult Result, RemovalTargets Targets, ForeignInstallIndex Index, CatalogSnapshot Catalog);
