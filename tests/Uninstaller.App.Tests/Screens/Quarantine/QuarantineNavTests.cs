using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Extras;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Screens.Extras;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>F-043 FR-1: the side-panel item, the inspector swap and the shared close guard.</summary>
[Collection(CultureCollection.Name)]
public sealed class QuarantineNavTests : IDisposable
{
    private sealed class Programs : ScreenViewModel;

    private readonly CultureScope _culture = new();
    private readonly QuarantineRig _rig = new();
    private readonly NavigationService _navigation = new();
    private readonly ShellViewModel _shell;
    private readonly ProgramCategoriesViewModel _categories;
    private readonly QuarantineScreenViewModel _screen;
    private readonly QuarantineNavViewModel _nav;
    private readonly object _programsInspector = new();

    public QuarantineNavTests()
    {
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\Q" });
        var ui = new ImmediateDispatcher();
        _shell = new ShellViewModel(_navigation, ui, new DialogHostViewModel());
        _categories = new ProgramCategoriesViewModel(settings, TimeProvider.System, _rig.L, ui, new ListLogger<ProgramCategoriesViewModel>());
        _screen = new QuarantineScreenViewModel(_rig.Store, _rig.Restore, _rig.Catalog, _rig.Dialogs, _rig.L, NullLogger<QuarantineScreenViewModel>.Instance);
        _nav = new QuarantineNavViewModel(_navigation, _shell, _screen, new QuarantineInspectorViewModel(_screen), _categories, _rig.L);
        _navigation.NavigateTo(new Programs(), addToHistory: false);
        _shell.InspectorContent = _programsInspector;
    }

    public void Dispose()
    {
        _nav.Dispose();
        _categories.Dispose();
        _culture.Dispose();
    }

    [Fact]
    public void Open_ShowsScreenAndItsInspector_ClickOnTheSelectedCategory_RestoresTheProgramsInspector()
    {
        _nav.OpenCommand.Execute(null);

        Assert.Same(_screen, _navigation.CurrentScreen);
        Assert.IsType<QuarantineInspectorViewModel>(_shell.InspectorContent);
        Assert.True(_nav.IsOpen);

        _categories.Choose(_categories.Selected);

        Assert.IsType<Programs>(_navigation.CurrentScreen);
        Assert.Same(_programsInspector, _shell.InspectorContent);
        Assert.False(_nav.IsOpen);
    }

    /// <summary>F-092, F-093: the other item of the same footer; from one screen to the other the way back stays the programs.</summary>
    [Fact]
    public void Extras_AfterTheQuarantine_CategoryRestoresTheProgramsInspector()
    {
        var extras = ExtrasScreenTests.CreateScreen(_rig.L, _rig.Dialogs);
        using var nav = new QuarantineNavViewModel(_navigation, _shell, _screen, new QuarantineInspectorViewModel(_screen), _categories, _rig.L, extras: extras);

        nav.OpenCommand.Execute(null);
        nav.OpenExtrasCommand.Execute(null);
        Assert.Same(extras, _navigation.CurrentScreen);
        Assert.IsType<ExtrasInspectorViewModel>(_shell.InspectorContent);
        Assert.Equal((false, true), (nav.IsOpen, nav.IsExtrasOpen));

        // The clean-up of a lost program takes the place and gives it back.
        var panel = _shell.InspectorContent;
        var flow = new object();
        _shell.InspectorContent = flow;
        _navigation.NavigateTo(new Programs(), addToHistory: false);
        Assert.Same(flow, _shell.InspectorContent);
        _shell.InspectorContent = panel;
        _navigation.NavigateTo(extras, addToHistory: false);

        _categories.Choose(_categories.Selected);
        Assert.IsType<Programs>(_navigation.CurrentScreen);
        Assert.Same(_programsInspector, _shell.InspectorContent);
    }

    [Fact]
    public void ChoosingAnotherCategory_LeavesTheScreen()
    {
        _nav.OpenCommand.Execute(null);

        _categories.Selected = _categories.Items[1];

        Assert.IsType<Programs>(_navigation.CurrentScreen);
        Assert.Same(_programsInspector, _shell.InspectorContent);
    }

    [Fact]
    public async Task CloseGuard_AsksBothGuards_QuarantineScreenNeedsNoQuestion_UninstallStillAsked()
    {
        var other = Substitute.For<IWindowCloseGuard>();
        other.NeedsConfirmation.Returns(true);
        other.ConfirmCloseAsync().Returns(false);
        IWindowCloseGuard guard = new CompositeWindowCloseGuard(other, _screen);

        Assert.True(guard.NeedsConfirmation);
        Assert.False(await guard.ConfirmCloseAsync());
        Assert.False(((IWindowCloseGuard)_screen).NeedsConfirmation); // idle: no question of its own
    }
}
