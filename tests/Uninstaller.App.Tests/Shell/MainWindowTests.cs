using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Platform;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Shell;

/// <summary>Composition and lifetime of the main window. The window is constructed through DI or with fakes, never shown (S-17).</summary>
public sealed class MainWindowTests
{
    [Fact]
    public void MainWindow_IsResolvedAsSingletonFromCompositionRoot()
    {
        WpfApplication.Ensure();
        using var services = CompositionRoot.BuildServiceProvider();

        var same = WpfHost.Run(() =>
        {
            var first = services.GetRequiredService<MainWindow>();
            var second = services.GetRequiredService<MainWindow>();
            var result = ReferenceEquals(first, second) && ReferenceEquals(first.DataContext, services.GetRequiredService<ShellViewModel>());
            first.Close();
            return result;
        });

        Assert.True(same);
    }

    [Fact]
    public void ShellServices_AreSingletons_AndTheDialogHostIsTheSameInstance()
    {
        using var services = CompositionRoot.BuildServiceProvider();

        Assert.Same(services.GetRequiredService<INavigationService>(), services.GetRequiredService<INavigationService>());
        Assert.Same(services.GetRequiredService<DialogHostViewModel>(), services.GetRequiredService<IDialogHost>());
        Assert.IsType<DialogService>(services.GetRequiredService<IDialogService>());
    }

    [Fact]
    public void ClosingTheWindow_CancelsOpenDialogs_F014AC9()
    {
        WpfApplication.Ensure();
        var dialogs = Substitute.For<IDialogService>();

        WpfHost.Run(() =>
        {
            var window = new MainWindow(
                new ShellViewModel(new NavigationService(), new ImmediateDispatcher(), new DialogHostViewModel()), dialogs);
            window.Close();
        });

        dialogs.Received(1).CancelAll();
    }

    // F-060 FR-5 (the window part of AC-5): a minimized window is restored before the question, a second close adds no second question.
    [Fact]
    public void ClosingAMinimizedWindow_RestoresItBeforeTheQuestion_AndAsksOnce()
    {
        WpfApplication.Ensure();
        var guard = Substitute.For<IWindowCloseGuard>();
        guard.NeedsConfirmation.Returns(true);
        var answer = new TaskCompletionSource<bool>();
        guard.ConfirmCloseAsync().Returns(answer.Task);

        var state = WpfHost.Run(() =>
        {
            var window = new MainWindow(
                new ShellViewModel(new NavigationService(), new ImmediateDispatcher(), new DialogHostViewModel()),
                Substitute.For<IDialogService>(), guard);
            QuietWindow.Apply(window);
            window.Show();
            window.WindowState = System.Windows.WindowState.Minimized;
            window.Close();
            window.Close();
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var restored = window.WindowState;
            answer.SetResult(false);
            window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            return restored;
        });

        Assert.Equal(System.Windows.WindowState.Normal, state);
        _ = guard.Received(1).ConfirmCloseAsync();
    }

    [Fact]
    public void App_ShutsDownWhenMainWindowCloses()
    {
        // AC-12 automatable part: closing the main window ends the application.
        var app = XDocument.Load(RepositoryLayout.Combine("src/Uninstaller.App/App.xaml"));

        Assert.Equal("OnMainWindowClose", (string?)app.Root!.Attribute("ShutdownMode"));
        Assert.Null(app.Root.Attribute("StartupUri")); // window comes from the container, not a second instance
    }

    [Fact]
    public void CompositionRoot_RegistersTimeProviderExactlyOnce()
    {
        var services = CompositionRoot.ConfigureServices(new ServiceCollection());

        var registration = Assert.Single(services, d => d.ServiceType == typeof(TimeProvider));
        Assert.Equal(ServiceLifetime.Singleton, registration.Lifetime);
        Assert.Same(TimeProvider.System, registration.ImplementationInstance);
    }

    [Fact]
    public void CompositionRoot_ReturnsSameCollection_AndRejectsNull()
    {
        var services = new ServiceCollection();

        Assert.Same(services, CompositionRoot.ConfigureServices(services));
        Assert.Throws<ArgumentNullException>(() => CompositionRoot.ConfigureServices(null!));
    }

    [Fact]
    public void AddPlatform_RegistersSystemAbstractionsAsSingletons_AndRejectsNull()
    {
        var services = new ServiceCollection();

        Assert.Same(services, services.AddPlatform());

        // F-003 (AC-17): the three system abstractions; F-086 adds the shell launcher (opens the logs folder); P-08 adds the read-only MSI and package queries; P-09 the read-only icon extractor; P-10 the change monitor (subscribe only); P-27 the Store package removal; P-69 the two of the self-update; P-82 the read-only list of Windows features; P-90 the two of the problem report.
        Assert.Equal(
            [
                typeof(Core.Abstractions.IDiskSpace), typeof(Core.Abstractions.IFileSignatureReader), typeof(Core.Abstractions.IFileSystem), typeof(Core.Abstractions.IFirewall), typeof(Core.Abstractions.IIconExtractor), typeof(Core.Abstractions.IMsiInstaller), typeof(Core.Abstractions.IPackageManager), typeof(Core.Abstractions.IPackageRemover), typeof(Core.Abstractions.IPendingFileRenames), typeof(Core.Abstractions.IRegistry), typeof(Core.Abstractions.IReportFiles), typeof(Core.Abstractions.IReportTransport), typeof(Core.Abstractions.IServiceManager),
                typeof(Core.Abstractions.IShellLauncher), typeof(Core.Abstractions.ISystemChangeMonitor), typeof(Core.Abstractions.ISystemEnvironment),
                typeof(Core.Abstractions.ITaskScheduler), typeof(Core.Abstractions.IUpdateFiles), typeof(Core.Abstractions.IUpdateTransport), typeof(Core.Abstractions.IUserRegistries), typeof(Core.Abstractions.IWindowsFeatures),
            ],
            services.Select(d => d.ServiceType).OrderBy(t => t.Name, StringComparer.Ordinal));
        Assert.All(services, d => Assert.Equal(ServiceLifetime.Singleton, d.Lifetime));
        Assert.Throws<ArgumentNullException>(() => PlatformServiceCollectionExtensions.AddPlatform(null!));
    }
}
