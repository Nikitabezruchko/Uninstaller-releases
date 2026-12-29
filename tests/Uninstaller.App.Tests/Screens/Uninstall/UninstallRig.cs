using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Journal;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>
/// F-061: the coordinator, the shell, the real dialog service and the REAL uninstall workflow (catalog, anchors, scanner, guard,
/// executor, quarantine, uninstall method) over the fakes (S-17: nothing is started or removed on this machine).
/// </summary>
internal sealed class UninstallRig : IDisposable
{
    public const string Local = @"C:\Users\u\AppData\Local";
    public const string Roaming = @"C:\Users\u\AppData\Roaming";
    public const string Discord = Local + @"\Discord";
    public const string DiscordData = Roaming + @"\discord";
    public const string Steam = @"C:\Program Files (x86)\Steam";
    public const string Game = Steam + @"\steamapps\common\Some Game";

    private readonly HashSet<Core.Findings.Finding> _items = [];

    public UninstallRig(AppLanguage language = AppLanguage.Ru)
    {
        System = FakeSystem.CreateDefault("u");
        L = ProgramTestData.Localizer(language);
        var normalizer = new PathNormalizer(System.Environment, System.FileSystem);
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(_ => Settings);
        var reader = new RegistryUninstallReader(Registry, TestClock.Create(), new ListLogger<RegistryUninstallReader>());
        var checker = new InstallPathChecker(normalizer, System.Environment, Files, new ListLogger<InstallPathChecker>());
        Catalog = new ProgramCatalog([new RegistryProgramSource(reader)], [new MsiEnricher(new FakeMsiInstaller(), new ListLogger<MsiEnricher>())], [new BuiltInProgramClassifier()], checker, TestClock.Create(),
            new ListLogger<ProgramCatalog>());
        var anchors = new AnchorService(normalizer, System.Environment, Files, Registry, new FakePackageManager(), settings, [],
            new ListLogger<AnchorService>());
        var guard = new SafetyGuard(normalizer, System.Environment, Files, Registry, settings,
            [new ForeignRootRule(), new SharedFileRule(Registry, normalizer, new ListLogger<SharedFileRule>())], new ListLogger<SafetyGuard>());
        var paths = new RegistryValuePathReader(normalizer);
        Scanner = new GateScanner(new LeftoverScanner(
            [new FileLeftoverProvider(System.Environment, Files, Registry, normalizer, new ListLogger<FileLeftoverProvider>()),
             new RegistryLeftoverProvider(Registry, Files, System.Environment, normalizer, paths, new ListLogger<RegistryLeftoverProvider>())],
            guard, settings, new FolderConsolidator(Files, Registry, System.Environment, normalizer, paths, new ListLogger<FolderConsolidator>()),
            new ScanOptions(2), TestClock.Create(), new ListLogger<LeftoverScanner>()));
        var store = new QuarantineStore(Files, Registry, System.Environment, settings, guard, Journal, TestClock.Create(), [],
            new ListLogger<QuarantineStore>());
        var executor = new RemovalExecutor(Files, Registry, System.Environment, normalizer, guard, store, Journal,
            [new GateHandler(new FileRemovalHandler(), this), new GateHandler(new RegistryRemovalHandler(), this)],
            new ListLogger<RemovalExecutor>());
        Method = new RegistryUninstallMethod(Files, System.Environment, Registry, Runner, Journal, new AutoClock(),
            new ListLogger<RegistryUninstallMethod>(), settings, new FakeMsiInstaller(), new FakePackageManager(), new FakePackageRemover());
        var workflow = new UninstallWorkflow([Method], [], anchors, new ProgramCatalogRefresh(Catalog, new ListLogger<ProgramCatalogRefresh>()),
            Scanner, executor, Journal, TimeProvider.System, new ListLogger<UninstallWorkflow>(), forced: new ForcedUninstallGuard(Method), settings: settings, files: Files);

        Navigation = new NavigationService();
        Host = new DialogHostViewModel();
        Shell = new ShellViewModel(Navigation, Ui, Host);
        DialogsService = new DialogService(Host, Ui, NullLogger<DialogService>.Instance);
        var icons = new ProgramIconService(
            new IconSourceResolver(normalizer, System.Environment, Files), new FakeIconExtractor(),
            new ListLogger<ProgramIconService>(), parallelism: 1);
        Batch = new BatchUninstaller(workflow, new ProgramCatalogRefresh(Catalog, new ListLogger<ProgramCatalogRefresh>()), Journal,
            new ListLogger<BatchUninstaller>());
        LostPrograms = new LostProgramFinder(new ProgramCatalogRefresh(Catalog, new ListLogger<ProgramCatalogRefresh>()), anchors, guard, normalizer, Files,
            System.Environment, Registry, Substitute.For<IUserRegistries>(), new FakeServiceManager(), new FakeTaskScheduler(), new FakeProcessManager(),
            Substitute.For<IFileSignatureReader>(), TestClock.Create(TestClock.DefaultStart.AddYears(1)), new ListLogger<LostProgramFinder>()); // a folder made today is not offered
        Coordinator = new UninstallCoordinator(workflow, Method, Catalog, DialogsService, Navigation, Shell, settings, icons,
            new IconImageFactory(), Ui, L, [], new ListLogger<UninstallCoordinator>(), new ForcedUninstallGuard(Method), Batch, LostPrograms);
        var probe = new InstallFolderProbe(normalizer, System.Environment, Files, new ListLogger<InstallFolderProbe>());
        Inspector = new InspectorViewModel(Selection, probe, new FakeShellLauncher(), DialogsService, icons,
            new IconImageFactory(), Ui, L, new ListLogger<InspectorViewModel>(), [Coordinator], Method);
        Checks = new BatchChecks(L);
        BatchCoordinator = new BatchCoordinator(Batch, workflow, Method, Catalog, DialogsService, Navigation, Shell, settings, icons,
            new IconImageFactory(), Ui, L, [], Checks, Inspector, new ListLogger<BatchCoordinator>());
        Shell.InspectorContent = Inspector;
        Navigation.NavigateTo(Programs, addToHistory: false);
    }

    public AppSettings Settings { get; set; } = new() { QuarantineFolder = @"C:\$UninstallerQuarantine" };

    public FakeSystem System { get; }

    public FakeFileSystem Files => System.FileSystem;

    public FakeRegistry Registry => System.Registry;

    public LocalizationService L { get; }

    public ManualDispatcher Ui { get; } = new();

    public FakeProcessRunner Runner { get; } = new();

    public RecordingJournal Journal { get; } = new();

    public ProgramCatalog Catalog { get; }

    public RegistryUninstallMethod Method { get; }

    public GateScanner Scanner { get; }

    public NavigationService Navigation { get; }

    public DialogHostViewModel Host { get; }

    public DialogService DialogsService { get; }

    public ShellViewModel Shell { get; }

    public ProgramSelection Selection { get; } = new();

    /// <summary>F-093: folders Windows has no entry of.</summary>
    public LostProgramFinder LostPrograms { get; }

    public UninstallCoordinator Coordinator { get; }

    /// <summary>F-076: the batch on the same real workflow.</summary>
    public BatchUninstaller Batch { get; }

    public BatchChecks Checks { get; }

    public BatchCoordinator BatchCoordinator { get; }

    public InspectorViewModel Inspector { get; }

    public FakeProgramsScreen Programs { get; } = new();

    /// <summary>When set, every removal of an item waits for it ("an item that takes long").</summary>
    public TaskCompletionSource? ItemGate { get; set; }

    /// <summary>Findings whose removal started (an element-wise finding takes several handler actions).</summary>
    public int ItemsStarted => _items.Count;

    public UninstallFlowViewModel Flow => Coordinator.Flow!;

    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Inspector.Dispose();

    /// <summary>"Discord" of the current user and "Steam" with a game that carries a Discord library; after the fake uninstaller
    /// %AppData%\discord and HKCU\Software\Discord are left.</summary>
    public UninstallRig DiscordAndSteam(bool removesEntry = true)
    {
        UninstallKeyBuilder.User(Registry, "Discord").Program("Discord", $"\"{Discord}\\Update.exe\" --uninstall")
            .Text("InstallLocation", Discord);
        Add("Steam", "Steam", Steam, $"\"{Steam}\\uninstall.exe\"");
        Add("Steam App 100", "Some Game", Game, $"\"{Steam}\\steam.exe\" steam://uninstall/100");
        foreach (var file in new[]
        {
            Discord + @"\Update.exe", Discord + @"\app-1.0\Discord.exe", DiscordData + @"\settings.json",
            Steam + @"\steam.exe", Steam + @"\uninstall.exe", Game + @"\game.exe", Game + @"\discord-rpc.dll",
        })
        {
            Files.AddFile(file, "x");
        }

        Registry.AddValue(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Discord", "Version", RegistryValue.String("1"));
        Runner.OnRun = (_, _) =>
        {
            if (removesEntry)
            {
                Registry.DeleteKeyTree(RegistryHive.CurrentUser, RegistryView.Registry64, $@"{UninstallKeyBuilder.UserRoot}\Discord");
                DeleteTree(Discord);
            }

            return 0;
        };
        return this;
    }

    public UninstallRig Add(string key, string name, string location, string uninstall)
    {
        UninstallKeyBuilder.Machine64(Registry, key).Program(name, uninstall).Text("InstallLocation", location);
        return this;
    }

    /// <summary>Selects the program in the list and presses "Uninstall"; the dialog is then on screen.</summary>
    public async Task<(UninstallConfirmViewModel Dialog, Task Command)> PressRemoveAsync(string name)
    {
        await Catalog.LoadAsync(Ct);
        Selection.Set(Catalog.Current.Programs.Single(p => p.DisplayName == name));
        await Inspector.WhenIdleAsync();
        Ui.RunAll();
        Assert.True(Inspector.RemoveCommand.CanExecute(null));
        var command = Inspector.RemoveCommand.ExecuteAsync(null);
        var dialog = await DialogAsync<UninstallConfirmViewModel>();
        await UntilAsync(() => !dialog.Content.IsChecking);
        return (dialog, command);
    }

    public async Task<UninstallFlowViewModel> StartFlowAsync(string name)
    {
        var (dialog, command) = await PressRemoveAsync(name);
        Click(dialog, 1);
        await command;
        return Flow;
    }

    public static void Click(DialogViewModel dialog, int button) => dialog.Buttons[button].Command.Execute(null);

    public async Task<T> DialogAsync<T>()
        where T : DialogViewModel
    {
        await UntilAsync(() => Host.Current is T);
        return (T)Host.Current!;
    }

    public async Task UntilAsync(Func<bool> condition)
    {
        var watch = global::System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            Ui.RunAll();
            if (condition())
            {
                return;
            }

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for the condition.");
            await Task.Delay(5, Ct);
        }
    }

    public void DeleteTree(string path)
    {
        var entries = Files.EnumerateRecursive(path).ToList();
        foreach (var file in entries.Where(e => !e.IsDirectory))
        {
            Files.DeleteFile(file.Path);
        }

        foreach (var folder in entries.Where(e => e.IsDirectory).OrderByDescending(e => e.Path.Length))
        {
            Files.DeleteEmptyDirectory(folder.Path);
        }

        Files.DeleteEmptyDirectory(path);
    }

    internal sealed class FakeProgramsScreen : ScreenViewModel, IRefreshableScreen
    {
        public int Refreshes { get; private set; }

        public void Refresh() => Refreshes++;
    }

    /// <summary>The real scanner; a test may hold it or make it fail.</summary>
    internal sealed class GateScanner(ILeftoverScanner inner) : ILeftoverScanner
    {
        public TaskCompletionSource? Gate { get; set; }

        public Exception? Failure { get; set; }

        public int Calls { get; private set; }

        public async Task<ScanResult> ScanAsync(ScanRequest request, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            Calls++;
            if (Gate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            return Failure is null ? await inner.ScanAsync(request, progress, cancellationToken) : throw Failure;
        }
    }

    private sealed class GateHandler(IRemovalHandler inner, UninstallRig rig) : IRemovalHandler
    {
        public bool CanHandle(Core.Findings.FindingTarget target) => inner.CanHandle(target);

        public async Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session)
        {
            rig._items.Add(action.Finding);
            if (rig.ItemGate is { } gate)
            {
                await gate.Task;
            }

            return await inner.RemoveAsync(action, session);
        }
    }

    /// <summary>Delays of the uninstall-entry poll elapse at once.</summary>
    private sealed class AutoClock : TimeProvider
    {
        private readonly FakeTimeProvider _inner = TestClock.Create();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = _inner.CreateTimer(callback, state, dueTime, period);
            _inner.Advance(dueTime);
            return timer;
        }
    }

    internal sealed class RecordingJournal : IJournal
    {
        private readonly Lock _gate = new();
        private readonly List<JournalEntry> _entries = [];

        public IReadOnlyList<JournalEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return [.. _entries];
                }
            }
        }

        public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _entries.Add(entry);
            }

            return Task.FromResult(JournalWriteResult.Success);
        }

        public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
            Task.FromResult(JournalReadResult.Empty);
    }
}
