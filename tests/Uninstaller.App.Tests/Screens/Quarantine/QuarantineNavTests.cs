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
using Uninstaller.Core.Quarantine;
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
        _categories = new ProgramCategoriesViewModel(settings, _rig.L, ui, new ListLogger<ProgramCategoriesViewModel>());
        _screen = new QuarantineScreenViewModel(_rig.Store, _rig.Restore, _rig.Requarantine, _rig.Catalog, _rig.Dialogs, _rig.L, NullLogger<QuarantineScreenViewModel>.Instance);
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
    public async Task P92_SwitchedOffAndEmpty_NoItem_OpenScreenGivesWayToAllPrograms_TheSummaryStillLeadsThere()
    {
        var (on, off) = (new AppSettings { QuarantineFolder = @"C:\Q" }, new AppSettings { QuarantineFolder = @"C:\Q", UseFileQuarantine = false });
        using var nav = WithSettings(on, out var switchTo);
        await _screen.LoadAsync();
        Assert.True(nav.IsAvailable); // switched on: also when empty

        _categories.Selected = _categories.Items[1];
        nav.OpenCommand.Execute(null);
        switchTo(off);

        Assert.False(nav.IsAvailable);
        Assert.IsType<Programs>(_navigation.CurrentScreen);
        Assert.Same(_programsInspector, _shell.InspectorContent);
        Assert.Same(_categories.Items[0], _categories.Selected);

        await nav.HandleAsync(new QuarantineRequest([], false));
        Assert.Same(_screen, _navigation.CurrentScreen);

        switchTo(on);
        Assert.True(nav.IsAvailable);
    }

    [Fact]
    public async Task P92_SwitchedOff_TheItemStaysWhileSomethingCanBeDone_AndGoesWithTheLastRecord()
    {
        var off = new AppSettings { QuarantineFolder = @"C:\Q", UseFileQuarantine = false };
        var op = Guid.NewGuid();
        QuarantineRecord Stored(QuarantineItemState state) => QuarantineRig.Record(op, "Tool", DateTimeOffset.UnixEpoch,
            items: QuarantineRig.Item(op, 1, QuarantineItemKind.File, @"C:\a", state));
        using var nav = WithSettings(off, out _);
        Assert.True(nav.IsAvailable); // not read yet

        _rig.Records.Add(Stored(QuarantineItemState.InQuarantine));
        await _screen.LoadAsync();
        Assert.True(nav.IsAvailable);
        nav.OpenCommand.Execute(null);

        // P-94: what was restored keeps the item too, but is not counted as held.
        _rig.Records[0] = Stored(QuarantineItemState.Restored);
        await _screen.LoadAsync();
        Assert.True(nav.IsAvailable);
        Assert.Equal(0, nav.Count);
        Assert.Null(nav.HeldText);

        _rig.Records[0] = Stored(QuarantineItemState.Dismissed);
        await _screen.LoadAsync();

        Assert.False(nav.IsAvailable);
        Assert.IsType<Programs>(_navigation.CurrentScreen);

        _rig.Store.EnumerateAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<QuarantineRecord>>>(_ => throw new InvalidOperationException("unreadable"));
        await _screen.LoadAsync();
        Assert.True(nav.IsAvailable);
    }

    private QuarantineNavViewModel WithSettings(AppSettings initial, out Action<AppSettings> switchTo)
    {
        var current = initial;
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(_ => current);
        switchTo = next =>
        {
            var previous = current;
            current = next;
            settings.Changed += Raise.EventWith(settings, new SettingsChangedEventArgs(previous, next));
        };
        return new QuarantineNavViewModel(_navigation, _shell, _screen, new QuarantineInspectorViewModel(_screen), _categories, _rig.L,
            settings: settings, ui: new ImmediateDispatcher());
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
