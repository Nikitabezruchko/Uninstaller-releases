using NSubstitute;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Refresh;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>A real catalog on fake sources, the screen ViewModel on a manual UI dispatcher and fake time (S-17: nothing touches the machine).</summary>
internal sealed class ProgramsRig : IDisposable
{
    public ProgramsRig(LocalizationService l, params FakeProgramSource[] sources)
        : this(l, likeTheApp: false, sources)
    {
    }

    /// <param name="likeTheApp">With the multi-select button and the "new since the last start" item, as the application wires them.</param>
    public ProgramsRig(LocalizationService l, bool likeTheApp, params FakeProgramSource[] sources)
    {
        BatchChecks? checks = null;
        NewPrograms? newPrograms = null;
        if (likeTheApp)
        {
            var seen = Substitute.For<ISeenProgramsStore>();
            seen.Load().Returns(["something else"]);
            checks = new BatchChecks(l);
            newPrograms = new NewPrograms(seen);
        }

        L = l;
        System = FakeSystem.CreateDefault("u");
        Sources = sources.Length == 0 ? [new FakeProgramSource("registry")] : sources;
        var checker = new InstallPathChecker(new PathNormalizer(System.Environment, System.FileSystem), System.Environment, System.FileSystem, new ListLogger<InstallPathChecker>());
        Catalog = new ProgramCatalog(Sources, [], [new BuiltInProgramClassifier()], checker, TestClock.Create(), new ListLogger<ProgramCatalog>());
        Time = TestClock.Create();
        Ui = new ManualDispatcher();
        Selection = new ProgramSelection();
        Model = new ProgramListModel(l);
        Log = new ListLogger<ProgramsScreenViewModel>();
        Debouncer = new SearchDebouncer(Time, Ui);
        Settings = Substitute.For<ISettingsStore>();
        Settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\Q" });
        Monitor = new FakeSystemChangeMonitor();
        Categories = new ProgramCategoriesViewModel(Settings, Time, l, Ui, new ListLogger<ProgramCategoriesViewModel>(), newPrograms);
        Coordinator = new CatalogRefreshCoordinator(Catalog, Monitor, Settings, Time, new ListLogger<CatalogRefreshCoordinator>());
        Screen = new ProgramsScreenViewModel(Catalog, Model, Selection, Ui, l, Debouncer, System.Environment, Log, Categories, Coordinator, checks, Notices);
    }

    public LocalizationService L { get; }

    public UiNotices Notices { get; } = new();

    public FakeSystem System { get; }

    public FakeProgramSource[] Sources { get; }

    public FakeProgramSource Registry => Sources[0];

    public ProgramCatalog Catalog { get; }

    public Microsoft.Extensions.Time.Testing.FakeTimeProvider Time { get; }

    public ManualDispatcher Ui { get; }

    public ProgramSelection Selection { get; }

    public ProgramListModel Model { get; }

    public ListLogger<ProgramsScreenViewModel> Log { get; }

    public SearchDebouncer Debouncer { get; }

    public ISettingsStore Settings { get; }

    public FakeSystemChangeMonitor Monitor { get; }

    public ProgramCategoriesViewModel Categories { get; }

    public CatalogRefreshCoordinator Coordinator { get; }

    public ProgramsScreenViewModel Screen { get; }

    public int Applied { get; private set; }

    /// <summary>Counts <see cref="ProgramsScreenViewModel.ListApplied"/> from now on.</summary>
    public void CountApplications() => Screen.ListApplied += (_, _) => Applied++;

    public void Dispose()
    {
        Screen.Dispose();
        Coordinator.Dispose();
        Categories.Dispose();
        Debouncer.Dispose();
    }

    /// <summary>Loads the catalog and applies every published snapshot on the "UI thread" of the test.</summary>
    public async Task LoadAsync(params ProgramRecord[] records)
    {
        Registry.Records = records;
        Screen.Start(); // starts the catalog load itself
        await WaitForAsync(() => Catalog.Current.Version > 0 && Catalog.Current.Sources.Values.All(s => s.State != SourceState.Loading));
        Ui.RunAll();
    }

    public async Task WaitForAsync(Func<bool> condition)
    {
        var watch = global::System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the condition.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }
}
