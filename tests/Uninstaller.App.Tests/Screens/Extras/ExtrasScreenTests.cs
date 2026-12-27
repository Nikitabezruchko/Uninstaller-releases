using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Extras;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Journal;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;
using Uninstaller.Core.WindowsComponents;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Extras;

/// <summary>F-092, F-093: the screen over fakes (S-17). The rules are tested in Core.</summary>
[Collection(CultureCollection.Name)]
public sealed class ExtrasScreenTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly LocalizationService _l = ProgramTestData.Localizer(AppLanguage.En);
    private readonly IDialogService _dialogs = Substitute.For<IDialogService>();
    private readonly FakeProcessRunner _runner = new();
    private readonly UiNotices _notices = new();

    public void Dispose() => _culture.Dispose();

    /// <summary>A Windows with one component that is on; the catalog cannot be loaded, so no folder is offered.</summary>
    internal static ExtrasScreenViewModel CreateScreen(ILocalizer l, IDialogService dialogs, FakeProcessRunner? runner = null, UiNotices? notices = null,
        string component = "WindowsMediaPlayer", IWindowsFeatures? windows = null, ILostProgramRemoval? removal = null)
    {
        var system = FakeSystem.CreateDefault("u");
        if (!system.FileSystem.Exists(@"C:\Windows\System32"))
        {
            system.FileSystem.AddDirectory(@"C:\Windows\System32");
        }

        system.FileSystem.AddFile(@"C:\Windows\System32\dism.exe");
        runner ??= new FakeProcessRunner();
        var features = windows ?? Substitute.For<IWindowsFeatures>();
        if (windows is null)
        {
            features.GetFeaturesAsync(Arg.Any<CancellationToken>())
                .Returns(_ => (IReadOnlyList<WindowsFeature>)[new(component, "Media Player", runner.Calls.Count == 0)]);
        }

        var journal = Substitute.For<IJournal>();
        journal.WriteAsync(Arg.Any<JournalEntry>(), Arg.Any<CancellationToken>()).Returns(JournalWriteResult.Success);
        var catalog = Substitute.For<ICatalogRefresh>();
        catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<CatalogSnapshot>(new InvalidOperationException("incomplete")));
        return new ExtrasScreenViewModel(
            new WindowsComponentSwitch(features, runner, system.FileSystem, system.Environment, journal, NullLogger<WindowsComponentSwitch>.Instance),
            new LostProgramFinder(catalog, Substitute.For<IAnchorService>(), Substitute.For<ISafetyGuard>(), new PathNormalizer(system.Environment, system.FileSystem),
                system.FileSystem, system.Environment, system.Registry, Substitute.For<IUserRegistries>(), new FakeServiceManager(), new FakeTaskScheduler(), new FakeProcessManager(),
                Substitute.For<IFileSignatureReader>(), TimeProvider.System, NullLogger<LostProgramFinder>.Instance),
            removal ?? Substitute.For<ILostProgramRemoval>(), dialogs, l, notices ?? new UiNotices(), NullLogger<ExtrasScreenViewModel>.Instance);
    }

    private async Task<ExtrasScreenViewModel> LoadAsync()
    {
        var screen = CreateScreen(_l, _dialogs, _runner, _notices);
        screen.Refresh();
        await screen.Loading;
        return screen;
    }

    [Fact]
    public async Task IncompleteCatalog_SaysSo_AndOffersNoFolder()
    {
        using var screen = await LoadAsync();

        Assert.Empty(screen.LostRows);
        Assert.Equal(_l["Extras.Lost.Error"], screen.LostText);
        Assert.Equal(("On", "Turn off"), (Assert.Single(screen.ComponentRows).StateText, screen.ComponentRows[0].ActionText));
        Assert.Null(screen.ComponentsText);
    }

    [Fact]
    public async Task Component_ClosedQuestion_ChangesNothing()
    {
        using var screen = await LoadAsync();

        await screen.SwitchCommand.ExecuteAsync(screen.ComponentRows[0]);

        Assert.Empty(_runner.Calls);
    }

    /// <summary>What stops working is named before the component is turned off.</summary>
    [Theory]
    [InlineData("VirtualMachinePlatform", "Docker Desktop")]
    [InlineData("HypervisorPlatform", "Docker Desktop")]
    [InlineData("Microsoft-Windows-Subsystem-Linux", "WSL 2")]
    [InlineData("Printing-Foundation-InternetPrinting-Client", "Printers")]
    [InlineData("Internet-Explorer-Optional-amd64", "Internet Explorer mode")]
    [InlineData("WindowsMediaPlayer", null)]
    public async Task Component_QuestionNamesWhatStopsWorking(string component, string? warning)
    {
        Assert.Contains(component, WindowsComponentSwitch.Allowed);
        ConfirmDialogViewModel? asked = null;
        await _dialogs.ShowAsync(Arg.Do<ConfirmDialogViewModel>(d => asked = d), Arg.Any<CancellationToken>());
        using var screen = CreateScreen(_l, _dialogs, _runner, _notices, component);
        screen.Refresh();
        await screen.Loading;

        await screen.SwitchCommand.ExecuteAsync(screen.ComponentRows[0]);

        var text = asked?.Message ?? string.Empty;
        Assert.StartsWith(_l["Extras.TurnOff.Text"], text, StringComparison.Ordinal);
        Assert.Equal(warning is not null, text.Length > _l["Extras.TurnOff.Text"].Length);
        Assert.Contains(warning ?? string.Empty, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Component_Confirmed_IsTurnedOff_AndTheListIsReadAgain()
    {
        _dialogs.ShowAsync(Arg.Any<ConfirmDialogViewModel>(), Arg.Any<CancellationToken>()).Returns(DialogAck.Instance);
        using var screen = await LoadAsync();

        await screen.SwitchCommand.ExecuteAsync(screen.ComponentRows[0]);

        Assert.Single(_runner.Calls);
        Assert.Equal("Off", Assert.Single(screen.ComponentRows).StateText);
        Assert.Equal("Media Player: done", _notices.Toast);
    }

    [Fact]
    public async Task ComponentsCannotBeRead_SaysSo_AndShowsNone()
    {
        var features = Substitute.For<IWindowsFeatures>();
        features.GetFeaturesAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<WindowsFeature>>(new InvalidOperationException("DISM does not answer")));
        using var screen = CreateScreen(_l, _dialogs, _runner, _notices, windows: features);

        screen.Refresh();
        await screen.Loading;

        Assert.Empty(screen.ComponentRows);
        Assert.Equal(_l["Extras.Components.Error"], screen.ComponentsText);
        Assert.False(screen.IsComponentsBusy);
    }

    [Fact]
    public async Task Component_AnErrorWhileSwitching_IsSaid_AndTheListStaysUsable()
    {
        _dialogs.ShowAsync(Arg.Any<ConfirmDialogViewModel>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<DialogAck?>(new InvalidOperationException("no window")));
        using var screen = await LoadAsync();

        await screen.SwitchCommand.ExecuteAsync(screen.ComponentRows[0]);

        Assert.Equal(_l.Format("Extras.Result.Failed", "Media Player"), _notices.Toast);
        Assert.Empty(_runner.Calls);
        Assert.True(screen.SwitchCommand.CanExecute(screen.ComponentRows[0]));
    }

    [Fact]
    public async Task Clean_GivesTheFolderToTheRemoval_AndNothingElseStartsMeanwhile()
    {
        var gate = new TaskCompletionSource();
        var removal = Substitute.For<ILostProgramRemoval>();
        removal.ExecuteLostAsync(Arg.Any<LostProgram>()).Returns(gate.Task);
        using var screen = CreateScreen(_l, _dialogs, _runner, _notices, removal: removal);
        screen.Refresh();
        await screen.Loading;
        var orphan = new LostProgram("Orphan", @"C:\Program Files\Orphan", 1, DateTimeOffset.UnixEpoch);

        var cleaning = screen.CleanCommand.ExecuteAsync(new LostProgramRow(orphan, "1 KB"));

        Assert.False(screen.SearchLostCommand.CanExecute(null));
        Assert.False(screen.CleanCommand.CanExecute(null));
        gate.SetResult();
        await cleaning;
        await removal.Received(1).ExecuteLostAsync(orphan);
        Assert.True(screen.SearchLostCommand.CanExecute(null));
    }

    [Fact]
    public async Task AnotherLanguage_RewritesTheRows()
    {
        using var screen = await LoadAsync();
        var renamed = 0;
        screen.PropertyChanged += (_, e) => renamed += e.PropertyName == nameof(screen.Title) ? 1 : 0;

        _l.Apply(AppLanguage.Ru);

        Assert.Equal((_l["Extras.State.On"], _l["Extras.TurnOff"]), (screen.ComponentRows[0].StateText, screen.ComponentRows[0].ActionText));
        Assert.NotEqual("On", screen.ComponentRows[0].StateText);
        Assert.Equal(1, renamed);
    }

    /// <summary>The view with rows of both kinds is laid out without binding a missing resource.</summary>
    [Fact]
    public async Task View_ShowsBothLists()
    {
        using var screen = await LoadAsync();
        screen.LostRows = [new LostProgramRow(new LostProgram("Orphan", @"C:\Program Files\Orphan", 1, DateTimeOffset.UnixEpoch), "1 KB")];

        WpfHost.Run(() =>
        {
            var view = new ExtrasView { DataContext = screen };
            WpfHost.Layout(view, 500, 600);
            var texts = WpfHost.Descendants<System.Windows.Controls.TextBlock>(view).Select(t => t.Text).ToList();
            Assert.Contains("Orphan", texts);
            Assert.Contains("Media Player", texts);
        });
    }
}
