using System.Windows;
using System.Windows.Media;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.App.Diagnostics;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Shell;
using Uninstaller.App.Startup;
using Uninstaller.App.Theming;
using Uninstaller.App.Updates;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Shell;
using Uninstaller.Platform.Environment;
using Uninstaller.Platform.Instance;
using Uninstaller.Platform.Registry;

namespace Uninstaller.App;

/// <summary>Application entry: single instance check, DI container, settings and language (before the first window), then the main window.</summary>
public partial class App : Application
{
    private NamedSingleInstance? _instance;
    private ServiceProvider? _services;
    private LanguageSync? _languageSync;
    private ThemeService? _themeService;

    // async void: the startup event handler of WPF; LoadAsync never throws on I/O or bad content (F-004).
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // F-090 FR-8: before the single instance check (the uninstaller holds the mutex); never continues into a normal start.
        if (MaintenanceCommand.IsUnregisterShell(e.Args))
        {
            Shutdown(UnregisterShell());
            return;
        }

        try
        {
            await StartAsync(e);
        }
        catch (Exception ex)
        {
            OnStartupFailed(ex);
        }
    }

    private static int UnregisterShell()
    {
        try
        {
            var registry = new WindowsRegistry(new WindowsSystemEnvironment());
            return MaintenanceCommand.UnregisterShell(registry, NullLogger<ExplorerMenuRegistrar>.Instance);
        }
        catch (Exception)
        {
            return 1;
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _services?.GetService<FileLoggerProvider>()?.Flush(TimeSpan.FromSeconds(2));
        _languageSync?.Dispose();
        _themeService?.Dispose();
        // A setting typed just before the exit is still being written (off the UI thread).
        _services?.GetService<SettingsSaver>()?.LastWrite.Wait(TimeSpan.FromSeconds(2));
        _services?.Dispose();
        _instance?.Dispose();
        base.OnExit(e);
    }

    private async Task StartAsync(StartupEventArgs e)
    {
        // F-086 FR-15: the very first step; a second process builds nothing (no container, window, settings, journal).
        _instance = new NamedSingleInstance();
        var openPath = StartupCoordinator.OpenPath(e.Args);
        _services = new StartupCoordinator(_instance, new SystemStartupMessages()).Start(CompositionRoot.BuildServiceProvider, openPath);
        if (_services is null)
        {
            Shutdown(0);
            return;
        }

        _instance.ActivationRequested += (_, _) => Dispatcher.BeginInvoke(() => WindowActivation.Bring(MainWindow));
        GlobalExceptionHooks.Attach(this, _services.GetRequiredService<ErrorReporter>());

        var localization = LocalizationService.Shared;
        localization.SetLogger(_services.GetRequiredService<ILoggerFactory>().CreateLogger<LocalizationService>());

        // F-006 FR-3: the language is applied before the main window is shown (settings are read off the UI thread).
        var settings = _services.GetRequiredService<ISettingsStore>();
        var accountCheck = _services.GetRequiredService<SessionAccountState>().Match;
        var loaded = await settings.LoadAsync();
        localization.Apply(loaded.Language);
        _languageSync = new LanguageSync(settings, localization, action => Dispatcher.BeginInvoke(action));

        // F-015 FR-3: the theme is on screen before the first window (no frame in the wrong theme).
        _themeService = new ThemeService(settings, new WindowsSystemTheme(), new AppThemeSurface(Resources, (Color)Resources["Color.Accent"]), action => Dispatcher.BeginInvoke(action));
        var themeSwitch = _services.GetRequiredService<ThemeSwitch>();
        _themeService.Shown += light => themeSwitch.IsLight = light;
        _themeService.Apply(loaded.Theme);

        var window = CreateStartupWindow(_services, e.Args);
        MainWindow = window;
        if (window is MainWindow main)
        {
            // F-022 FR-12: the list starts after the first frame, so the window is not delayed by the catalog.
            ProgramIconLoader.Current = _services.GetRequiredService<ProgramIconLoader>();
            var starter = _services.GetRequiredService<MainScreenStarter>();
            var dialogs = _services.GetRequiredService<ShellDialogs>();
            async void OnRendered(object? sender, EventArgs args)
            {
                main.ContentRendered -= OnRendered;
                var match = await accountCheck;
                if (!main.IsLoaded)
                {
                    return;
                }

                await dialogs.WarnAsync(match);
                if (main.IsLoaded)
                {
                    starter.Start();
                }
            }

            main.ContentRendered += OnRendered;
        }

        window.Show();

        if (window is MainWindow)
        {
            // F-078: the keys of the context menu item follow the setting; a path from this or a later process opens the dialog.
            _ = _services.GetRequiredService<ExplorerMenuSync>().StartAsync();

            // F-081: in the background after the window is shown (never faults); inactive without an address and a key.
            _ = _services.GetRequiredService<UpdateStartup>().RunAsync();
            var requests = _services.GetRequiredService<ExternalUninstallHandler>();
            _instance.ReceiveOpenRequests(path => Dispatcher.BeginInvoke(() => _ = requests.HandleAsync(path)));
            if (openPath is not null)
            {
                _ = requests.HandleAsync(openPath);
            }

            if (_instance.ChannelFailure is { } failure)
            {
                _services.GetRequiredService<ILogger<App>>().LogError(failure, "The channel for requests of later instances is not available.");
            }
        }

        // F-038 FR-16: the quarantine reconciliation runs in the background after the window is shown (never faults, logs itself).
        _ = _services.GetRequiredService<IQuarantineStore>().ReconcileAsync();

        // F-041 FR-1: the age purge of the quarantine waits for the reconciliation, then repeats every 24 h; disposed with the container.
        _ = _services.GetRequiredService<QuarantinePurgeScheduler>().Start();
    }

    // F-086: an exception before the main window — log, then a system message (the dialogs of F-014 need the window), exit code 1.
    private void OnStartupFailed(Exception exception)
    {
        var logsPath = string.Empty;
        try
        {
            _services?.GetService<ILoggerFactory>()?.CreateLogger<App>().LogCritical(exception, "Startup failed.");
            logsPath = _services?.GetService<ILogLocation>()?.LogsPath ?? string.Empty;
            _services?.GetService<FileLoggerProvider>()?.Flush(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
            // the container is not usable: the message below still comes
        }

        new SystemStartupMessages().ShowStartupFailure(logsPath);
        Shutdown(1);
    }

    private static Window CreateStartupWindow(IServiceProvider services, string[] args)
    {
#if DEBUG
        // Manual visual checks (F-012 FR-13); the gallery is not compiled into other configurations.
        if (args.Contains("--gallery", StringComparer.OrdinalIgnoreCase))
        {
            return new Gallery.ComponentGalleryWindow();
        }
#endif
        return services.GetRequiredService<MainWindow>();
    }
}
