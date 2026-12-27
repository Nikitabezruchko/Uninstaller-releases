using System.IO;
using System.Text.RegularExpressions;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>P-10: the screen with the coordinator (F-026 AC-17), the category wiring (F-023 AC-13, AC-15) and static checks of the XAML.</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramsScreenRefreshTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly ProgramsRig _rig = new(Localizer(AppLanguage.En));

    public void Dispose()
    {
        _rig.Dispose();
        _culture.Dispose();
    }

    private static ProgramRecord Rec(string id, string name, bool hidden = false, DateOnly? date = null) =>
        new(new ProgramId(id), "registry", null, 0, new ProgramData { DisplayName = name, KeyName = id, InstallDate = date, ParentKeyName = hidden ? "parent" : null }, [id]);

    [Fact]
    public async Task Start_StartsTheCoordinatorOnce_AndSignalsFromThePoolReachTheScreenOnlyThroughTheUiQueue_AC17()
    {
        await _rig.LoadAsync(Rec("a", "A"));
        _rig.Screen.Start(); // again: nothing happens (P-09)
        await _rig.WaitForAsync(() => _rig.Monitor.SubscribeCalls >= 5); // subscribing runs in the pool
        Assert.Equal(5, _rig.Monitor.SubscribeCalls);
        Assert.Equal(1, _rig.Registry.ReadCount);

        _rig.Registry.Records = [Rec("a", "A"), Rec("b", "B")];
        await Task.Run(() => _rig.Monitor.Raise(WatchTarget.UninstallMachine64), TestContext.Current.CancellationToken);
        _rig.Time.Advance(TimeSpan.FromSeconds(1.5));
        await _rig.WaitForAsync(() => _rig.Catalog.Current.Programs.Length == 2);

        Assert.Single(_rig.Screen.Rows); // the new snapshot is queued, not applied on the pool thread
        _rig.Ui.RunAll();
        Assert.Equal(2, _rig.Screen.Rows.Count);
    }

    [Fact]
    public async Task RefreshAndRetry_DoNotWaitForTheRun_AndTheIndicatorFollowsTheCoordinator_AC17()
    {
        await _rig.LoadAsync(Rec("a", "A"));
        _rig.Registry.Hold();

        _rig.Screen.RefreshCommand.Execute(null); // returns although the source is held
        await _rig.WaitForAsync(() => _rig.Registry.ReadCount == 2);
        Assert.False(_rig.Screen.IsRefreshing); // not before the UI queue runs
        _rig.Ui.RunAll();
        Assert.True(_rig.Screen.IsRefreshing);
        Assert.False(_rig.Screen.RefreshCommand.CanExecute(null));

        _rig.Registry.Release();
        await _rig.WaitForAsync(() => !_rig.Coordinator.IsRefreshing);
        _rig.Ui.RunAll();
        Assert.False(_rig.Screen.IsRefreshing);
        Assert.True(_rig.Screen.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task Refresh_ShowsWhatWasInstalledSinceTheStart_SelectionAndSearchStay()
    {
        await _rig.LoadAsync(Rec("a", "Alpha"));
        _rig.Screen.SelectedRow = _rig.Screen.Rows[0];
        _rig.Screen.SearchText = "a";
        _rig.Registry.Records = [Rec("a", "Alpha"), Rec("b", "Beta")];

        _rig.Screen.RefreshCommand.Execute(null);
        await _rig.WaitForAsync(() => _rig.Catalog.Current.Programs.Length == 2 && !_rig.Coordinator.IsRefreshing);
        _rig.Ui.RunAll();

        Assert.Equal(["Alpha", "Beta"], _rig.Screen.Rows.Select(r => r.Name));
        Assert.Equal("Alpha", _rig.Screen.SelectedRow?.Name);
        Assert.Equal("a", _rig.Screen.SearchText);
    }

    [Fact]
    public async Task Refresh_WhileTheStoreIsStillRead_KeepsItsAppsAndNumber()
    {
        var store = new Uninstaller.Testing.Fakes.FakeProgramSource("store")
        {
            Records = [new(new ProgramId("s"), "store", null, 0, new ProgramData { DisplayName = "Store app", KeyName = "s" }, ["s"])],
        };
        using var rig = new ProgramsRig(Localizer(AppLanguage.En), new Uninstaller.Testing.Fakes.FakeProgramSource("registry"), store);
        await rig.LoadAsync(Rec("a", "Alpha"));
        var item = rig.Categories.Items.Single(i => i.Category == ProgramCategory.Store);
        rig.Categories.Selected = item;
        store.Hold();
        rig.Registry.Records = [Rec("a", "Alpha"), Rec("b", "Beta")];

        rig.Screen.RefreshCommand.Execute(null);
        await rig.WaitForAsync(() => store.ReadCount == 2 && rig.Catalog.Current.Programs.Length == 3); // the registry is done, the Store is not
        rig.Ui.RunAll();

        Assert.True(rig.Screen.IsRefreshing);
        Assert.Equal(["Store app"], rig.Screen.Rows.Select(r => r.Name));
        Assert.False(item.IsLoading);
        Assert.Equal("1", item.Counter);

        store.Release();
        await rig.WaitForAsync(() => !rig.Coordinator.IsRefreshing);
        rig.Ui.RunAll();
        Assert.False(rig.Screen.IsRefreshing);
    }

    [Fact]
    public async Task HiddenProgram_IsOnlyInTheHiddenCategory_AC1_AC13_AC15()
    {
        await _rig.LoadAsync(Rec("a", "A"), Rec("h", "H", hidden: true));
        Assert.Equal(["A"], _rig.Screen.Rows.Select(r => r.Name));
        var categories = _rig.Categories;
        _rig.Screen.SelectedRow = _rig.Screen.Rows[0];

        categories.Selected = categories.Items.Single(i => i.Category == ProgramCategory.Hidden);

        Assert.Equal(["H"], _rig.Screen.Rows.Select(r => r.Name));
        Assert.Null(_rig.Selection.Current); // A is not in the new category: no selection
        Assert.Equal("Hidden", _rig.Screen.Title);

        categories.Selected = categories.Items[0];
        Assert.Equal(["A"], _rig.Screen.Rows.Select(r => r.Name));
    }

    [Fact]
    public async Task SelectionStays_WhenTheProgramIsInTheNewCategory_AC13()
    {
        await _rig.LoadAsync(Rec("old", "Old"), Rec("new", "New", date: DateOnly.FromDateTime(_rig.Time.GetLocalNow().DateTime)));
        _rig.Screen.SelectedRow = _rig.Screen.Rows.Single(r => r.Name == "New");

        _rig.Categories.Selected = _rig.Categories.Items.Single(i => i.Category == ProgramCategory.Recent);

        Assert.Equal("New", _rig.Selection.Current?.DisplayName);
    }

    [Fact]
    public async Task EmptyCategory_ShowsItsOwnText_NotTheNoMatchesOne_FR8()
    {
        await _rig.LoadAsync(Rec("a", "A"));

        _rig.Categories.Selected = _rig.Categories.Items.Single(i => i.Category == ProgramCategory.Games);

        Assert.Equal(ProgramsViewState.CategoryEmpty, _rig.Screen.State);
        Assert.Equal("No games found", _rig.Screen.CategoryEmptyText);
    }

    [Fact]
    public void Xaml_HasTheF5Binding_AndEveryInspectorAndCategoryKeyExistsInBothLanguages()
    {
        var window = File.ReadAllText(RepositoryLayout.Combine("src/Uninstaller.App/Shell/MainWindow.xaml"));
        Assert.Matches(@"<KeyBinding\s+Key=""F5""\s+Command=""\{Binding RefreshCommand\}""", window);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in new[] { "Screens/Inspector/InspectorView.xaml", "Screens/Categories/CategoriesView.xaml", "Screens/Programs/ProgramsView.xaml" })
        {
            keys.UnionWith(Regex.Matches(File.ReadAllText(RepositoryLayout.Combine("src/Uninstaller.App/" + file)), @"\{l:Loc ([\w.]+)\}").Select(m => m.Groups[1].Value));
        }

        Assert.Contains("Inspector.Remove", keys);
        foreach (var resource in new[] { "Strings.resx", "Strings.ru.resx" })
        {
            var text = File.ReadAllText(RepositoryLayout.Combine("src/Uninstaller.App/Localization/" + resource));
            Assert.All(keys, k => Assert.Contains($"name=\"{k}\"", text, StringComparison.Ordinal));
        }
    }
}
