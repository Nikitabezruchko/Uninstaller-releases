using Microsoft.Extensions.Logging;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Shell;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-022 AC-11, AC-12, AC-14…AC-17, AC-21; F-024 AC-6, AC-8…AC-10, AC-16. Real catalog on fake sources (S-17).</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramsScreenViewModelTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly ProgramsRig _rig = new(Localizer(AppLanguage.En));

    public void Dispose()
    {
        _rig.Dispose();
        _culture.Dispose();
    }

    private ProgramsScreenViewModel Screen => _rig.Screen;

    private static ProgramRecord[] Records() =>
    [
        Record("discord", "Discord", "Discord Inc.", size: 1L << 30),
        Record("steam", "Steam", "Valve", size: 512L << 20),
        Record("code", "Visual Studio Code", "Microsoft Corporation"),
    ];

    [Fact]
    public async Task Start_ReturnsBeforeTheSourceIsReleased_AndShowsLoading_AC14_AC17()
    {
        _rig.Registry.Hold();
        _rig.Registry.Records = Records();

        Screen.Start(); // returns at once: the catalog loads in the pool

        Assert.Equal(ProgramsViewState.Loading, Screen.State);
        Assert.Empty(Screen.Rows);
        await _rig.WaitForAsync(() => _rig.Registry.ReadCount == 1);
        _rig.Registry.Release();
        await _rig.WaitForAsync(() =>
        {
            _rig.Ui.RunAll();
            return Screen.State == ProgramsViewState.Ready;
        });

        Assert.Equal(ProgramsViewState.Ready, Screen.State);
        Assert.Equal(3, Screen.Rows.Count);
        Assert.Equal("3 programs · 1.5 GB", Screen.Summary);
    }

    [Fact]
    public async Task NoPrograms_AllSourcesLoaded_IsEmpty_AC15()
    {
        await _rig.LoadAsync();

        Assert.Equal(ProgramsViewState.Empty, Screen.State);
    }

    [Fact]
    public async Task FailedRegistry_IsAnError_AndRetryReloads_AC16()
    {
        _rig.Registry.Failure = new InvalidOperationException("no registry");
        await _rig.LoadAsync();
        Assert.Equal(ProgramsViewState.Error, Screen.State);
        Assert.Equal(1, _rig.Registry.ReadCount);

        _rig.Registry.Failure = null;
        _rig.Registry.Records = Records();
        Screen.RetryCommand.Execute(null); // does not wait for the run (F-026)
        // Current is visible a moment before Changed is raised: drain the UI queue until the screen catches up.
        await _rig.WaitForAsync(() =>
        {
            _rig.Ui.RunAll();
            return Screen.State == ProgramsViewState.Ready;
        });

        Assert.Equal(2, _rig.Registry.ReadCount);
    }

    [Fact]
    public async Task SelectedProgramThatChanged_StaysSelected_WithTheNewData_AC11()
    {
        await _rig.LoadAsync(Records());
        var steam = Screen.Rows.Single(r => r.Id.Value == "steam");
        var other = Screen.Rows.Single(r => r.Id.Value == "code");
        Screen.SelectedRow = steam;
        Assert.Same(steam.Program, _rig.Selection.Current);

        _rig.Registry.Records = [.. Records().Select(r => r.Id.Value == "steam" ? r with { Data = r.Data with { Version = "9.9" } } : r)];
        await _rig.Catalog.RefreshAsync(null, TestContext.Current.CancellationToken);
        _rig.Ui.RunAll();

        Assert.Same(steam, Screen.SelectedRow);
        Assert.Equal("9.9", _rig.Selection.Current!.Data.Version);
        Assert.Same(other, Screen.Rows.Single(r => r.Id.Value == "code"));
    }

    [Fact]
    public async Task SelectedProgramThatDisappeared_ClearsTheSelection_AC12()
    {
        await _rig.LoadAsync(Records());
        Screen.SelectedRow = Screen.Rows.Single(r => r.Id.Value == "steam");

        _rig.Registry.Records = [.. Records().Where(r => r.Id.Value != "steam")];
        await _rig.Catalog.RefreshAsync(null, TestContext.Current.CancellationToken);
        _rig.Ui.RunAll();

        Assert.Null(Screen.SelectedRow);
        Assert.Null(_rig.Selection.Current);
    }

    [Fact]
    public async Task KeyboardNavigation_PublishesEveryStep_AC21()
    {
        await _rig.LoadAsync(Records());
        var published = new List<string?>();
        _rig.Selection.PropertyChanged += (_, _) => published.Add(_rig.Selection.Current?.DisplayName);

        for (var i = 0; i < 3; i++) // the list control sets SelectedRow for each Down
        {
            Screen.SelectedRow = Screen.Rows[i];
        }

        Screen.SelectedRow = Screen.Rows[^1]; // End

        Assert.Equal(["Discord", "Steam", "Visual Studio Code"], published.Distinct());
        Assert.Equal("Visual Studio Code", _rig.Selection.Current!.DisplayName);
    }

    [Fact]
    public async Task SnapshotsFromThePool_AreAppliedOnlyOnTheUiQueue_AndCoalesced()
    {
        var store = new FakeProgramSource("store");
        using var rig = new ProgramsRig(Localizer(AppLanguage.En), new FakeProgramSource("registry"), store);
        rig.Registry.Records = Records();
        rig.Screen.Start();
        rig.CountApplications();

        // The coordinator started by Start() loads; two sources publish at least two snapshots.
        await rig.WaitForAsync(() => rig.Catalog.Current.Sources.Count == 2 && rig.Catalog.Current.Sources.Values.All(s => s.State == SourceState.Loaded));

        Assert.Empty(rig.Screen.Rows); // nothing is applied until the UI queue runs
        // One drain for all the snapshots: the screen is applied once (Applied below). The queue also holds the two IsRefreshing posts of the coordinator.
        rig.Ui.RunAll();
        Assert.Equal(1, rig.Applied);
        Assert.Equal(3, rig.Screen.Rows.Count);
    }

    [Fact]
    public async Task Search_IsDebounced_AC6()
    {
        await _rig.LoadAsync(Records());
        _rig.CountApplications();

        Screen.SearchText = "d";
        _rig.Time.Advance(TimeSpan.FromMilliseconds(50));
        Screen.SearchText = "di";
        _rig.Time.Advance(TimeSpan.FromMilliseconds(50));
        Screen.SearchText = "dis";
        _rig.Time.Advance(TimeSpan.FromMilliseconds(149));
        _rig.Ui.RunAll();
        Assert.Equal(0, _rig.Applied);
        Assert.Equal(3, Screen.Rows.Count);

        _rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        _rig.Ui.RunAll();

        Assert.Equal(1, _rig.Applied);
        Assert.Equal(["Discord"], Screen.Rows.Select(r => r.Name));
    }

    [Fact]
    public async Task NoMatches_ShowsTheQuery_AndAZeroTotal_AC8()
    {
        await _rig.LoadAsync(Records());

        Screen.SearchText = "zzzz";
        _rig.Time.Advance(SearchDebouncer.Delay);
        _rig.Ui.RunAll();

        Assert.Equal(ProgramsViewState.NoMatches, Screen.State);
        Assert.Equal("Nothing found for “zzzz”", Screen.NoMatchesText);
        Assert.Equal("0 programs · 0 KB", Screen.Summary);

        Screen.SearchText = new string('q', 60);
        _rig.Time.Advance(SearchDebouncer.Delay);
        _rig.Ui.RunAll();
        Assert.Equal($"Nothing found for “{new string('q', 40)}…”", Screen.NoMatchesText);
    }

    [Fact]
    public async Task Reveal_DropsSearchAndCategory_AndSelectsTheProgram_F078()
    {
        await _rig.LoadAsync(Records());
        _rig.Categories.Selected = _rig.Categories.Items.Single(i => i.Category == ProgramCategory.Games);
        Screen.SearchText = "zzzz";
        _rig.Ui.RunAll();
        var discord = _rig.Catalog.Current.Programs.Single(p => p.DisplayName == "Discord");

        Assert.True(Screen.Reveal(discord.Id));

        Assert.Equal(string.Empty, Screen.SearchText);
        Assert.Equal(ProgramCategory.All, _rig.Categories.Selected.Category);
        Assert.Equal("Discord", Screen.SelectedRow?.Name);
        Assert.False(Screen.Reveal(new ProgramId("nobody")));
    }

    [Fact]
    public async Task SelectionFollowsTheQuery_AC10()
    {
        await _rig.LoadAsync(Records());
        Screen.SelectedRow = Screen.Rows.Single(r => r.Name == "Steam");

        Screen.SearchText = "st";
        _rig.Time.Advance(SearchDebouncer.Delay);
        _rig.Ui.RunAll();
        Assert.Equal("Steam", Screen.SelectedRow?.Name);

        Screen.SearchText = "disc";
        _rig.Time.Advance(SearchDebouncer.Delay);
        _rig.Ui.RunAll();
        Assert.Null(Screen.SelectedRow);
        Assert.Null(_rig.Selection.Current);
    }

    [Fact]
    public async Task SortClicks_ToggleDirection_AndKeepTheSelection_AC16()
    {
        await _rig.LoadAsync(Records());
        var steam = Screen.Rows.Single(r => r.Name == "Steam");
        Screen.SelectedRow = steam;
        var reveals = 0;
        Screen.RevealSelectionRequested += (_, _) => reveals++;

        Screen.SortByCommand.Execute(SortField.Size);
        Assert.Equal(["Discord", "Steam", "Visual Studio Code"], Screen.Rows.Select(r => r.Name)); // biggest first, unknown last
        Screen.SortByCommand.Execute(SortField.Size);
        Assert.Equal(["Steam", "Discord", "Visual Studio Code"], Screen.Rows.Select(r => r.Name));
        Screen.SortByCommand.Execute(SortField.Name);

        Assert.Equal(new SortSpec(SortField.Name, false), Screen.Sort);
        Assert.Same(steam, Screen.SelectedRow);
        Assert.Equal(3, reveals);
        Assert.True(Screen.IsSortedByName);
    }

    [Fact]
    public async Task PartialSource_IsLoggedOnce_AndTheLoadIsLogged()
    {
        _rig.Registry.Status = new SourceStatus(SourceState.Partial, "some keys unreadable");

        await _rig.LoadAsync(Records());
        await _rig.Catalog.RefreshAsync(null, TestContext.Current.CancellationToken);
        _rig.Ui.RunAll();

        Assert.Single(_rig.Log.AtLevel(LogLevel.Warning));
        Assert.Contains(_rig.Log.AtLevel(LogLevel.Information), e => e.Message.StartsWith("Programs: 3, user ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LanguageChange_RebuildsTextsAndOrder()
    {
        await _rig.LoadAsync(Records());
        Assert.Equal("All programs", Screen.Title);

        _rig.L.Apply(AppLanguage.Ru);
        _rig.Ui.RunAll();

        Assert.Equal("Все программы", Screen.Title);
        Assert.StartsWith("3 программы · ", Screen.Summary, StringComparison.Ordinal);
    }

    private static Uninstaller.App.Tests.Ui.ImmediateDispatcher Ui() => new();

    [Fact]
    public async Task MainScreenStarter_ShowsTheListWithoutHistory_AndStartsOnce()
    {
        var navigation = new NavigationService();
        var shell = new ShellViewModel(navigation, Ui(), new Uninstaller.App.Dialogs.DialogHostViewModel());
        using var inspector = new Inspector.InspectorRig(_rig.L);
        var starter = new MainScreenStarter(navigation, Screen, shell, _rig.Categories, inspector.Vm);
        _rig.Registry.Records = Records();

        starter.Start();
        starter.Start();
        await _rig.WaitForAsync(() => _rig.Registry.ReadCount >= 1);
        await _rig.WaitForAsync(() => _rig.Catalog.Current.Programs.Length == 3);

        Assert.Same(_rig.Categories, shell.SidebarContent);
        Assert.Same(inspector.Vm, shell.InspectorContent);
        Assert.Same(Screen, navigation.CurrentScreen);
        Assert.False(navigation.CanGoBack);
        Assert.Equal(1, _rig.Registry.ReadCount);
    }
}
