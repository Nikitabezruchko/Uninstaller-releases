using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Diagnostics;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Screens.Report;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Shell;
using Uninstaller.App.Theming;
using Uninstaller.App.Startup;
using Uninstaller.App.Updates;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Launchers.BattleNet;
using Uninstaller.Core.Launchers.Epic;
using Uninstaller.Core.Launchers.Ea;
using Uninstaller.Core.Launchers.Gog;
using Uninstaller.Core.Launchers.Riot;
using Uninstaller.Core.Launchers.Steam;
using Uninstaller.Core.Launchers.Ubisoft;
using Uninstaller.Core.Programs.Games;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Packages;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Core.Programs.Refresh;
using Uninstaller.Core.Programs.Msi;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Programs.Size;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Reports;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using Uninstaller.Platform.Instance;
using Uninstaller.Platform.Processes;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Core.Storage;
using Uninstaller.Core.Updates;
using Uninstaller.Platform;

namespace Uninstaller.App;

/// <summary>The only place where services are registered. Used by App startup and by App.Tests.
/// Constructors of the registered services do no I/O (S-17: tests build this container on the real Platform).</summary>
public static class CompositionRoot
{
    public static IServiceCollection ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(TimeProvider.System); // the single time source (ADR-001 p.4)
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information));
        services.AddPlatform();
        services.AddSingleton<DataDirectory>();
        services.AddSingleton<ISettingsStore, SettingsStore>();
        services.AddSingleton<IJournal, FileJournal>();
        services.AddSingleton<IProcessRunner, WindowsProcessRunner>();
        services.AddSingleton<IProcessManager, WindowsProcessManager>();
        services.AddSingleton<RegistryUninstallMethod>();
        services.AddSingleton<IUnelevatedLauncher, WindowsUnelevatedLauncher>(); // P-60: shell-token de-elevated start, fail-closed
        services.AddSingleton<LauncherHub>();
        services.AddSingleton<LauncherUninstallMethod>(sp => new LauncherUninstallMethod(
            sp.GetRequiredService<LauncherHub>(), sp.GetRequiredService<IFileSystem>(), sp.GetRequiredService<IUnelevatedLauncher>(),
            sp.GetRequiredService<IJournal>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<LauncherUninstallMethod>>(),
            sp.GetRequiredService<RegistryUninstallMethod>()));
        // Order matters: the launcher method comes BEFORE the registry one and takes the launcher games (F-068 FR-8).
        services.AddSingleton<INativeUninstallMethod>(sp => sp.GetRequiredService<LauncherUninstallMethod>());
        services.AddSingleton<INativeUninstallMethod, PackageUninstallMethod>(); // F-091: also before the registry one
        services.AddSingleton<IInstallerInspector>(sp => sp.GetRequiredService<RegistryUninstallMethod>());
        services.AddSingleton<INativeUninstallMethod>(sp => sp.GetRequiredService<RegistryUninstallMethod>());
        services.AddSingleton<IUninstallerCheck, UninstallerCheckChain>(); // F-058: the same choice of the method as in the workflow
        services.AddSingleton<PathNormalizer>();
        services.AddSingleton<SafetyGuard>(); // built-in rules inside; additional ISafetyRule (S-05, S-09) are registered by their features
        services.AddSingleton<ISafetyGuard>(sp => sp.GetRequiredService<SafetyGuard>());
        services.AddSingleton<ISafetyRule, ForeignRootRule>(); // S-05 (F-027): Evaluate and Recheck
        services.AddSingleton<ISafetyRule, SharedFileRule>(); // S-09 (F-029): Evaluate and Recheck, after S-05
        services.AddSingleton<ILocalizer>(LocalizationService.Shared);

        // F-038: reconciliation rules of other target kinds (F-039, F-053, F-050–F-052) are registered as IQuarantineReconcileRule.
        services.AddSingleton<IQuarantineReconcileRule, RegistryReconcileRule>(); // F-039 FR-13: reads only
        services.AddSingleton<IQuarantineReconcileRule, ServiceReconcileRule>(); // F-050 FR-4: reads only
        services.AddSingleton<IQuarantineReconcileRule, TaskReconcileRule>(); // F-051 FR-4: reads only
        services.AddSingleton<IQuarantineReconcileRule, FirewallReconcileRule>(); // F-052 FR-4: reads only
        services.AddSingleton<PendingRenameQueue>(); // F-053: reads PendingFileRenameOperations, never writes
        services.AddSingleton<PendingRebootQuarantine>(); // F-053 / ADR-014: the only caller of IPendingFileRenames.Schedule
        services.AddSingleton<IQuarantineReconcileRule, PendingRebootReconcileRule>(); // F-053 FR-3/FR-4: reads only
        services.AddSingleton<QuarantineStore>();
        services.AddSingleton<IQuarantineStore>(sp => sp.GetRequiredService<QuarantineStore>());
        services.AddSingleton<QuarantinePurgeScheduler>(); // F-041 FR-1: age purge after the reconciliation, then every 24 h
        services.AddSingleton<IRestoreExecutor, RestoreExecutor>();
        services.AddSingleton<IRequarantineExecutor, RequarantineExecutor>();
        services.AddSingleton<IRemovalHandler, FileRemovalHandler>();
        services.AddSingleton<IRemovalHandler, RegistryRemovalHandler>();
        services.AddSingleton<IRemovalHandler, ServiceRemovalHandler>(); // F-050
        services.AddSingleton<IRemovalHandler, TaskRemovalHandler>(); // F-051 (selection of tasks is connected in DefaultSelection)
        services.AddSingleton<IRemovalHandler, FirewallRemovalHandler>(); // F-052 (selection of rules is connected in DefaultSelection)
        services.AddSingleton<IRemovalExecutor, RemovalExecutor>();

        // F-054: uninstalling. Pluggable steps (F-048 restore point, then F-047 processes) are registered as
        // IUninstallStep in that order. IUninstallInteraction is passed per request by the App (F-061), not via DI.
        services.AddSingleton<IUninstallStep, CloseProcessesStep>();
        services.AddSingleton<IUninstallStep, LibraryGamesRemovalStep>(); // F-069: the games chosen with a launcher, before its uninstaller
        services.AddSingleton<IAdditionalTargetPlanner, LauncherLibraryPlanner>(); // F-069: the library question
        services.AddSingleton<ICatalogRefresh, ProgramCatalogRefresh>();
        services.AddSingleton<ForcedUninstallGuard>(); // F-057 FR-2: without it a forced request is refused
        services.AddSingleton<UninstallWorkflow>();
        services.AddSingleton<BatchUninstaller>(); // F-076: the Core of the batch (UI: BatchCoordinator)
        AddPrograms(services);
        AddLeftoverSearch(services);
        AddDiagnostics(services);
        AddSettingsWindow(services);
        AddShell(services);
        AddExplorerMenu(services);
        AddUpdates(services);
        AddReport(services);
        return services;
    }

    // F-081 / ADR-016: the address and the key come from the build only. Constructors do no I/O; the network and the folder are
    // touched only by UpdateStartup and by the buttons.
    private static void AddUpdates(IServiceCollection services)
    {
        services.AddSingleton(_ => CreateUpdateConfig(typeof(CompositionRoot).Assembly));
        services.AddSingleton<UpdateChecker>();
        services.AddSingleton<UpdateFolder>();
        services.AddSingleton<UpdateDownloader>();
        services.AddSingleton<UpdateInstaller>();
        services.AddSingleton<IUpdateInstallGate>(sp => new UpdateInstallGate(
            () => sp.GetRequiredService<RemovalActivity>().IsBusy || sp.GetRequiredService<BatchUninstaller>().IsActive,
            () => sp.GetRequiredService<IOperationActivity>().IsOperationRunning,
            () => !sp.GetRequiredService<IQuarantineStore>().ReconcileAsync().IsCompleted,
            sp.GetRequiredService<IUiDispatcher>()));
        services.AddSingleton(sp => new UpdateBannerViewModel(
            sp.GetRequiredService<UpdateConfig>(), sp.GetRequiredService<UpdateChecker>(), sp.GetRequiredService<UpdateDownloader>(),
            sp.GetRequiredService<UpdateInstaller>(), sp.GetRequiredService<IUpdateInstallGate>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<IDialogService>(), sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<IUiDispatcher>(),
            sp.GetRequiredService<TimeProvider>(), () => Application.Current?.MainWindow?.Close(),
            sp.GetRequiredService<ILogger<UpdateBannerViewModel>>()));
        services.AddSingleton<UpdateStartup>();
    }

    // F-094. Constructors do no I/O; files are read by the button, the network is used only by "Send".
    private static void AddReport(IServiceCollection services)
    {
        services.AddSingleton(_ => CreateReportConfig(typeof(CompositionRoot).Assembly));
        services.AddSingleton<ReportSender>();
        services.AddSingleton<ReportCollector>();
        services.AddSingleton<IReportPicker, WpfReportPicker>();
        services.AddSingleton(sp => new ReportContext(
            sp.GetRequiredService<ShellViewModel>(), sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<StartupInfo>(), sp.GetRequiredService<UninstallCoordinator>, sp.GetRequiredService<BatchCoordinator>));
        services.AddSingleton(sp => new ReportFormViewModel(
            sp.GetRequiredService<ReportSender>(), sp.GetRequiredService<IReportFiles>(), sp.GetRequiredService<IReportPicker>(),
            sp.GetRequiredService<ISystemEnvironment>(),
            () => new PersonalDataMasker(ReportIdentity.From(sp.GetRequiredService<ISystemEnvironment>(), sp.GetRequiredService<IFileSystem>())),
            sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ReportFormViewModel>>()));
        services.AddSingleton<ReportService>();
    }

    internal static ReportConfig CreateReportConfig(Assembly assembly) => ReportConfig.Create(
        assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "FeedbackUrl")?.Value,
        assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static UpdateConfig CreateUpdateConfig(Assembly assembly)
    {
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().ToList();
        string? Value(string key) => metadata.FirstOrDefault(a => a.Key == key)?.Value;
        return UpdateConfig.Create(Value("UpdateManifestUrl"), Value("UpdatePublicKey"),
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
    }

    // F-078. Constructors do no I/O: the keys are touched only by ExplorerMenuSync.StartAsync, called by App (S-17).
    private static void AddExplorerMenu(IServiceCollection services)
    {
        services.AddSingleton(_ => new SessionAccountState(SessionAccount.CheckAsync));
        services.AddSingleton<ExplorerMenuRegistrar>();
        services.AddSingleton(sp => new ExplorerMenuSync(sp.GetRequiredService<ExplorerMenuRegistrar>(), sp.GetRequiredService<ISettingsStore>(),
            sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<SessionAccountState>(), sp.GetRequiredService<IUiDispatcher>(),
            () => Environment.ProcessPath, sp.GetRequiredService<ILogger<ExplorerMenuSync>>()));
        services.AddSingleton<ProgramByFileResolver>(); // ICatalogRefresh: the same fail-closed reading as before a removal
        services.AddSingleton(sp => new RemovalActivity(
            () => sp.GetRequiredService<UninstallCoordinator>().IsBusy,
            () => sp.GetRequiredService<BatchCoordinator>().IsBusy));
        services.AddSingleton(sp => new ExternalUninstallHandler(
            (path, ct) => sp.GetRequiredService<ProgramByFileResolver>().ResolveAsync(path, ct),
            sp.GetRequiredService<IFileSystem>(), sp.GetRequiredService<ISystemEnvironment>(), sp.GetRequiredService<IDialogService>(),
            () => sp.GetRequiredService<SettingsWindowService>().IsOpen,
            sp.GetRequiredService<RemovalActivity>(),
            () => sp.GetRequiredService<MainScreenStarter>().Started,
            () => WindowActivation.Bring(Application.Current?.MainWindow),
            program =>
            {
                var screen = sp.GetRequiredService<ProgramsScreenViewModel>();
                var navigation = sp.GetRequiredService<INavigationService>();
                navigation.ClearHistory();
                navigation.NavigateTo(screen, addToHistory: false);
                if (!screen.Reveal(program.Id))
                {
                    sp.GetRequiredService<ILogger<ExternalUninstallHandler>>().LogInformation("Explorer menu: {Program} has no row in the list.", program.Id);
                }
            },
            program => sp.GetRequiredService<UninstallCoordinator>().ExecuteAsync(program),
            sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<ILogger<ExternalUninstallHandler>>()));
    }

    /// <summary>F-068 FR-1: the single line that plugs a launcher in (provider + its catalog source).</summary>
    internal static void AddLauncherProvider<T>(IServiceCollection services) where T : class, ILauncherProvider
    {
        services.AddSingleton<T>();
        services.AddSingleton<ILauncherProvider>(sp => sp.GetRequiredService<T>());
        services.AddSingleton<IProgramSource>(sp => new LauncherProgramSource(sp.GetRequiredService<T>(), sp.GetRequiredService<LauncherHub>(),
            sp.GetRequiredService<LauncherPathChecker>(), sp.GetRequiredService<ILogger<LauncherProgramSource>>()));
    }

    /// <summary>F-091: a package manager and its catalog source.</summary>
    private static void AddPackageTool<T>(IServiceCollection services) where T : class, IPackageTool
    {
        services.AddSingleton<T>();
        services.AddSingleton<IPackageTool>(sp => sp.GetRequiredService<T>());
        services.AddSingleton<IProgramSource>(sp => new PackageProgramSource(sp.GetRequiredService<T>(), sp.GetRequiredService<ILogger<PackageProgramSource>>()));
    }

    // F-016, F-017. Later sources/enrichers/classifiers (F-018…F-026, E-09) are registered here as IProgramSource /
    // IProgramEnricher / IProgramClassifier; the catalog itself does not change. Constructors do no I/O.
    private static void AddPrograms(IServiceCollection services)
    {
        services.AddSingleton<RegistryUninstallReader>();
        services.AddSingleton<InstallPathChecker>();
        services.AddSingleton<IProgramSource, RegistryProgramSource>();
        services.AddSingleton<IProgramClassifier, BuiltInProgramClassifier>();
        services.AddSingleton<IProgramSource, StoreProgramSource>(); // F-019
        AddPackageTool<ScoopTool>(services); // F-091
        AddPackageTool<ChocolateyTool>(services); // F-091
        services.AddSingleton<IAnchorContributor, PackageAnchorContributor>(); // F-091: S-05
        services.AddSingleton<IProgramClassifier, StoreProgramClassifier>();
        // F-068: launchers (F-063…F-066, F-085) are added with AddLauncherProvider<T>(); nothing else changes.
        services.AddSingleton<LauncherPathChecker>();
        services.AddSingleton<IProgramClassifier, LauncherClassifier>();
        services.AddSingleton<IProgramClassifier, DetectionClassifier>(); // F-067
        services.AddSingleton<IAnchorContributor, LauncherAnchorContributor>();
        services.AddSingleton<IAnchorContributor, SteamAppIdAnchorContributor>(); // F-072
        services.AddSingleton<IAnchorContributor, AntiCheatAnchorContributor>(); // F-070
        services.AddSingleton<IAnchorContributor, ElectronUpdaterAnchorContributor>(); // F-029 FR-1a
        services.AddSingleton<IAnchorContributor, UnityAppInfoAnchorContributor>(); // P-100
        services.AddSingleton<IAnchorContributor, AppUserModelAnchorContributor>(); // F-029 FR-1d
        services.AddSingleton<IAnchorContributor, AssociationAnchorContributor>(); // F-036 FR-3a
        services.AddSingleton<IAnchorContributor, MsiFolderAnchorContributor>(); // BUG-027-01
        AddLauncherProvider<SteamProvider>(services); // F-063
        AddLauncherProvider<EpicProvider>(services); // F-064
        AddLauncherProvider<GogProvider>(services); // F-064
        AddLauncherProvider<UbisoftProvider>(services); // F-065
        AddLauncherProvider<EaProvider>(services); // F-065
        AddLauncherProvider<RiotProvider>(services); // F-066
        AddLauncherProvider<BattleNetProvider>(services); // F-085

        // Enrichers run one after another IN THIS ORDER (ADR-011 p.3): MSI first (it may find folders), then the slow sizes.
        services.AddSingleton<IProgramEnricher, MsiEnricher>(); // F-018
        services.AddSingleton<IProgramEnricher, XboxGameEnricher>(); // F-066: marks Store games (patches only, cheap: before the slow sizes)
        services.AddSingleton<IProgramEnricher, GameDetectionEnricher>(); // F-067: games of ordinary installers, launchers, anti-cheats (reads only)
        services.AddSingleton<SizeFolderResolver>(); // F-020
        services.AddSingleton(sp => new FolderSizeCalculator(
            sp.GetRequiredService<IFileSystem>(), sp.GetRequiredService<ILoggerFactory>().CreateLogger<FolderSizeCalculator>()));
        services.AddSingleton<ProgramSizeEnricher>(); // singleton: it owns the in-memory size cache (FR-8)
        services.AddSingleton<IProgramEnricher>(sp => sp.GetRequiredService<ProgramSizeEnricher>());
        services.AddSingleton<ProgramCatalog>();

        AddProgramList(services);
    }

    // F-027 (anchors, foreign-install index), F-028 (pipeline). Providers (F-029, F-030, …) are registered as IFindingProvider and
    // anchor contributors (F-072, F-063, …) as IAnchorContributor; the pipeline itself does not change. Constructors do no I/O.
    private static void AddLeftoverSearch(IServiceCollection services)
    {
        services.AddSingleton<AnchorService>();
        services.AddSingleton<IAnchorService>(sp => sp.GetRequiredService<AnchorService>()); // F-054: the same instance
        services.AddSingleton(ScanOptions.Default);
        services.AddSingleton<RegistryValuePathReader>();
        services.AddSingleton<FolderConsolidator>(); // F-082 S-10
        services.AddSingleton<IFindingProvider, FileLeftoverProvider>(); // F-029
        services.AddSingleton<IFindingProvider, GameSaveLeftoverProvider>(); // F-071
        services.AddSingleton<IFindingProvider, SteamEmulatorLeftoverProvider>(); // F-072
        services.AddSingleton<IFindingProvider, AntiCheatLeftoverProvider>(); // F-070
        services.AddSingleton<IFindingProvider, RegistryLeftoverProvider>(); // F-030
        services.AddSingleton<IFindingProvider, SharedRegistryValueProvider>(); // F-031
        services.AddSingleton<IFindingProvider, ShortcutLeftoverProvider>(); // F-035
        services.AddSingleton<IFindingProvider, StartupLeftoverProvider>(); // F-034
        services.AddSingleton<IFindingProvider, AssociationLeftoverProvider>(); // F-036
        services.AddSingleton<IFindingProvider, ServiceLeftoverProvider>(); // F-032
        services.AddSingleton<IFindingProvider, TaskLeftoverProvider>(); // F-033
        services.AddSingleton<IFindingProvider, FirewallLeftoverProvider>(); // F-037
        services.AddSingleton<LeftoverScanner>();
        services.AddSingleton<ILeftoverScanner>(sp => sp.GetRequiredService<LeftoverScanner>()); // F-054: the same instance
    }

    // F-022 (list), F-021 (icons), F-024 (search and sort). Icons are a separate read-only service, not an enricher (ADR-012).
    private static void AddProgramList(IServiceCollection services)
    {
        services.AddSingleton<IconSourceResolver>();
        services.AddSingleton<ProgramIconService>();
        services.AddSingleton<IconImageFactory>();
        services.AddSingleton<ProgramIconLoader>();
        services.AddSingleton<ProgramSelection>();
        services.AddSingleton<BatchChecks>(); // F-076: the multi-select mode of the list
        services.AddSingleton<ProgramListModel>();
        services.AddSingleton<ISearchDebouncer, SearchDebouncer>();
        services.AddSingleton<InstallFolderProbe>(); // F-025
        // F-058, F-061: the only entry point of the removal flow. Extra warnings of the confirmation dialog (F-047, F-048) are
        // registered as IUninstallWarningProvider.
        services.AddSingleton<IUninstallWarningProvider, LauncherWarning>();
        services.AddSingleton<UninstallCoordinator>();
        services.AddSingleton<IRemoveActionHandler>(sp => sp.GetRequiredService<UninstallCoordinator>());
        services.AddSingleton<IProgramInsights, ProgramInsights>();
        services.AddSingleton<InspectorViewModel>();
        services.AddSingleton<ISeenProgramsStore, SeenProgramsStore>();
        services.AddSingleton<NewPrograms>();
        services.AddSingleton<ProgramCategoriesViewModel>(); // F-023
        services.AddSingleton<CatalogRefreshCoordinator>(); // F-026 / ADR-013: the only owner of catalog runs
        services.AddSingleton<BatchCoordinator>(); // F-076: "Remove selected"; also a window close guard
        services.AddSingleton<ProgramsScreenViewModel>();
        AddQuarantineScreen(services);
        services.AddSingleton<MainScreenStarter>();
    }

    // F-043: the quarantine screen. Constructors do no I/O (the list is read when the screen is first loaded).
    private static void AddQuarantineScreen(IServiceCollection services)
    {
        services.AddSingleton<ICatalogReload, CatalogReload>();
        services.AddSingleton<QuarantineScreenViewModel>();
        // The window asks one guard: the removal flow (F-061) and the quarantine screen (F-043) both may be running.
        services.AddSingleton<IWindowCloseGuard>(sp => new CompositeWindowCloseGuard(
            sp.GetRequiredService<UninstallCoordinator>(), sp.GetRequiredService<QuarantineScreenViewModel>(),
            sp.GetRequiredService<BatchCoordinator>()));
        services.AddSingleton<QuarantineInspectorViewModel>();
        services.AddSingleton<Uninstaller.App.Screens.Disks.DisksViewModel>();
        // F-092, F-093: the "Extras" screen; its item is above the one of the quarantine.
        services.AddSingleton<Uninstaller.Core.WindowsComponents.WindowsComponentSwitch>();
        services.AddSingleton<Uninstaller.Core.LostPrograms.LostProgramFinder>();
        services.AddSingleton<Uninstaller.App.Screens.Extras.ILostProgramRemoval>(sp => sp.GetRequiredService<UninstallCoordinator>());
        services.AddSingleton<Uninstaller.App.Screens.Extras.ExtrasScreenViewModel>();
        services.AddSingleton<QuarantineNavViewModel>();
    }

    public static ServiceProvider BuildServiceProvider() =>
        ConfigureServices(new ServiceCollection()).BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    // F-086. The file provider needs the data directory, which itself logs: the cycle is broken by resolving DataDirectory
    // and the logger lazily, on the writer thread of the provider, when the logger factory already exists.
    private static void AddDiagnostics(IServiceCollection services)
    {
        services.AddSingleton(_ => CreateStartupInfo());
        services.AddSingleton<ILogDirectory>(sp => new DiagnosticLogDirectory(
            () => sp.GetRequiredService<DataDirectory>(),
            sp.GetRequiredService<IFileSystem>(),
            sp.GetRequiredService<TimeProvider>(),
            () => sp.GetRequiredService<ILoggerFactory>().CreateLogger<DiagnosticLogDirectory>()));
        services.AddSingleton<FileLoggerProvider>();
        services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<FileLoggerProvider>());
        services.AddSingleton<ILogLocation, LogLocation>();
        services.AddSingleton<ErrorDialogGate>();
        services.AddSingleton<ErrorReporter>();
    }

    // F-062: the settings window. Constructors do no I/O (the form reads the snapshot only when the window is opened).
    private static void AddSettingsWindow(IServiceCollection services)
    {
        services.AddSingleton<IOperationActivity>(sp => new RunningOperations(
            () => sp.GetRequiredService<UninstallCoordinator>().IsBusy,
            () => sp.GetRequiredService<QuarantineScreenViewModel>().IsBusy,
            () => sp.GetRequiredService<QuarantineStore>().IsQuarantineInUse));
        services.AddSingleton<IFolderPicker, WpfFolderPicker>();
        services.AddSingleton<QuarantineFolderChecker>();
        services.AddSingleton<SettingsSaver>();
        services.AddSingleton<Func<SettingsFormViewModel>>(sp => () => new SettingsFormViewModel(
            sp.GetRequiredService<ISettingsStore>(), sp.GetRequiredService<ILocalizer>(), sp.GetRequiredService<IOperationActivity>(),
            sp.GetRequiredService<IFolderPicker>(), sp.GetRequiredService<ISystemEnvironment>(),
            sp.GetRequiredService<SettingsSaver>(), sp.GetRequiredService<QuarantineFolderChecker>(),
            sp.GetRequiredService<SessionAccountState>().IsSameAccount, sp.GetRequiredService<UpdateBannerViewModel>()));
        services.AddSingleton<SettingsWindowService>();
    }

    private static void AddShell(IServiceCollection services)
    {
        services.AddSingleton<IUiDispatcher>(_ => new WpfUiDispatcher(Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher));
        services.AddSingleton<INavigationService, NavigationService>();
        services.AddSingleton<DialogHostViewModel>();
        services.AddSingleton<IDialogHost>(sp => sp.GetRequiredService<DialogHostViewModel>());
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ShellDialogs>();
        services.AddSingleton<ThemeSwitch>();
        services.AddSingleton<UiNotices>();
        services.AddSingleton<ResultPathActions>();
        services.AddSingleton<ShellViewModel>();
        services.AddSingleton<MainWindow>();
    }

    private static StartupInfo CreateStartupInfo()
    {
        var version = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(CompositionRoot).Assembly.GetName().Version?.ToString()
            ?? "unknown";
        bool elevated;
        using (var identity = WindowsIdentity.GetCurrent())
        {
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }

        return new StartupInfo(version, $"{RuntimeInformation.OSDescription} (build {Environment.OSVersion.Version.Build})", Environment.Is64BitProcess, elevated);
    }
}
