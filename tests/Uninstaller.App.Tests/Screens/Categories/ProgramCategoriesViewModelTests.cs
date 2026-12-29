using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Categories;

/// <summary>F-023 AC-3, AC-9, AC-10, AC-12…AC-16: the menu ViewModel and its wiring into the list. Fakes only (S-17).</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramCategoriesViewModelTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly LocalizationService _l = Localizer(AppLanguage.En);
    private readonly ISettingsStore _settings = Substitute.For<ISettingsStore>();
    private readonly ManualDispatcher _ui = new();
    private readonly ProgramCategoriesViewModel _vm;

    public ProgramCategoriesViewModelTests()
    {
        _settings.Current.Returns(Settings(false));
        _vm = new ProgramCategoriesViewModel(_settings, _l, _ui, new ListLogger<ProgramCategoriesViewModel>());
    }

    public void Dispose()
    {
        _vm.Dispose();
        _culture.Dispose();
    }

    private static AppSettings Settings(bool showSystem) => new() { QuarantineFolder = @"C:\Q", ShowSystemComponents = showSystem };

    private CategoryItem Item(ProgramCategory category) => _vm.Items.Single(i => i.Category == category);

    private static CatalogSnapshot With(params InstalledProgram[] programs) => Snapshot(1, programs);

    [Fact]
    public void Items_AreInTheOrderOfTheSpec_AllIsSelectedAtStart_FR1()
    {
        Assert.Equal(Enum.GetValues<ProgramCategory>(), _vm.Items.Select(i => i.Category));
        Assert.Equal(ProgramCategory.All, _vm.Selected.Category);
        Assert.Equal("All programs", _vm.Title);
    }

    [Fact]
    public void P92_BrokenEntries_InTheMenuOnlyWhenThereAreSome_TheSelectionFallsBackToAll()
    {
        var broken = Item(ProgramCategory.Broken);
        Assert.True(broken.IsAbsent); // nothing read yet: no flicker

        _vm.Recount(With(P("b", "B", traits: ProgramTraits.Broken)));
        Assert.False(broken.IsAbsent);
        _vm.Selected = broken;

        _vm.Recount(With(P("a", "A")));

        Assert.True(broken.IsAbsent);
        Assert.Equal(ProgramCategory.All, _vm.Selected.Category);
    }

    [Fact]
    public void Recount_FillsTheCounters_AC1_AC14()
    {
        _vm.Recount(With(P("a", "A"), P("s", "S", traits: ProgramTraits.System), P("h", "H", traits: ProgramTraits.Hidden), P("big", "Big", size: 1L << 30)));
        Assert.Equal((2, 1, 1, 1), (Item(ProgramCategory.All).Count, Item(ProgramCategory.System).Count, Item(ProgramCategory.Hidden).Count, Item(ProgramCategory.Large).Count));

        _vm.Recount(With(P("a", "A"), P("x", "X", size: 3L << 30), P("big", "Big", size: 1L << 30)));
        Assert.Equal(2, Item(ProgramCategory.Large).Count); // a new snapshot with a size: the counter grew by itself
    }

    [Fact]
    public async Task SettingChangedOnAPoolThread_RecountsAfterTheUiQueueRuns_AC3()
    {
        var s = With(P("a", "A"), P("s", "S", traits: ProgramTraits.System));
        _vm.Recount(s);
        var queryChanged = 0;
        _vm.QueryChanged += (_, _) => queryChanged++;
        Assert.True(_vm.Predicate(s.Programs[0]));
        Assert.False(_vm.Predicate(s.Programs[1]));

        _settings.Current.Returns(Settings(true));
        var args = new SettingsChangedEventArgs(Settings(false), Settings(true));
        await Task.Run(() => _settings.Changed += Raise.Event<EventHandler<SettingsChangedEventArgs>>(_settings, args), TestContext.Current.CancellationToken);

        Assert.Equal(1, Item(ProgramCategory.All).Count); // nothing changes until the UI queue runs
        _ui.RunAll();
        Assert.Equal(2, Item(ProgramCategory.All).Count);
        Assert.True(_vm.Predicate(s.Programs[1]));
        Assert.Equal(1, queryChanged);
    }

    [Fact]
    public void SettingsNotLoadedYet_UseTheDefault_ShowSystemOff()
    {
        _settings.Current.Returns(_ => throw new InvalidOperationException("not loaded"));

        _vm.Recount(With(P("s", "S", traits: ProgramTraits.System)));

        Assert.Equal(0, Item(ProgramCategory.All).Count);
    }

    [Fact]
    public void StoreLoading_ShowsNoCounter_UntilLoaded_AC9()
    {
        var loading = new CatalogSnapshot(1, [], ImmutableDictionary<string, SourceStatus>.Empty.Add("store", new SourceStatus(SourceState.Loading, null)));
        _vm.Recount(loading);
        Assert.True(Item(ProgramCategory.Store).IsLoading);
        Assert.Null(Item(ProgramCategory.Store).Counter);

        _vm.Recount(new CatalogSnapshot(2, [], ImmutableDictionary<string, SourceStatus>.Empty.Add("store", new SourceStatus(SourceState.Loaded, null))));
        Assert.False(Item(ProgramCategory.Store).IsLoading);
        Assert.Equal("0", Item(ProgramCategory.Store).Counter);
    }

    [Fact]
    public void StoreReload_KeepsTheOldNumber_WithoutAnIndicator()
    {
        var store = P("s", "S") with { SourceId = "store" };
        CatalogSnapshot At(long version, SourceState state) =>
            new(version, [store], ImmutableDictionary<string, SourceStatus>.Empty.Add("store", new SourceStatus(state, null)));

        _vm.Recount(At(1, SourceState.Loaded));
        _vm.Recount(At(2, SourceState.Loading));

        Assert.False(Item(ProgramCategory.Store).IsLoading);
        Assert.Equal("1", Item(ProgramCategory.Store).Counter);
    }

    [Fact]
    public void EmptyTexts_GamesStoreFailedAndGeneral_AC7_AC10_FR8()
    {
        _vm.Recount(Snapshot(1));
        _vm.Selected = Item(ProgramCategory.Games);
        Assert.Equal("No games found", _vm.EmptyText);

        _vm.Selected = Item(ProgramCategory.Hidden);
        Assert.Equal("No programs in this category", _vm.EmptyText);

        _vm.Recount(new CatalogSnapshot(2, [], ImmutableDictionary<string, SourceStatus>.Empty.Add("store", new SourceStatus(SourceState.Failed, "x"))));
        _vm.Selected = Item(ProgramCategory.Store);
        Assert.Equal("Could not load Microsoft Store apps", _vm.EmptyText);
        Assert.Equal(0, Item(ProgramCategory.Store).Count);
    }

    [Fact]
    public void Titles_FollowTheLanguage()
    {
        _l.Apply(AppLanguage.Ru);
        _ui.RunAll();

        Assert.Equal("Большие", Item(ProgramCategory.Large).Title);
    }

    // ---- wired into the list ----

    private static InstalledProgram[] Ten() =>
        [.. Enumerable.Range(0, 10).Select(i => P("p" + i, "Prog" + i, size: i == 0 ? 2L << 30 : null, date: i < 3 ? new DateOnly(2026, 12, 1) : null))];

    [Fact]
    public void SearchDoesNotChangeTheCounters_ButTheListAndTheTotal_AC12()
    {
        var model = new ProgramListModel(_l);
        var snapshot = With(Ten());
        _vm.Recount(snapshot);

        model.Apply(snapshot, new ProgramQuery("Prog1 Prog2", SortSpec.Default, _vm.Predicate));
        model.Requery(new ProgramQuery("Prog1", SortSpec.Default, _vm.Predicate));

        Assert.Equal(10, Item(ProgramCategory.All).Count);
        Assert.Single(model.Rows);
        Assert.StartsWith("1 program", SummaryFormatter.Format(model.Rows, _l), StringComparison.Ordinal);
    }

    [Fact]
    public void SwitchingCategory_FiltersTheRows_AndTheSelectionRulesHold_AC13_AC15()
    {
        var model = new ProgramListModel(_l);
        var snapshot = With(Ten());
        _vm.Recount(snapshot);
        model.Apply(snapshot, new ProgramQuery(string.Empty, SortSpec.Default, _vm.Predicate));
        Assert.Equal(10, model.Rows.Count);

        _vm.Selected = Item(ProgramCategory.Large);
        model.Requery(new ProgramQuery(string.Empty, SortSpec.Default, _vm.Predicate));

        Assert.Equal(["Prog0"], model.Rows.Select(r => r.Name).Order());
        Assert.Equal("Large", _vm.Title);
    }

    [Fact]
    [Trait("Category", "Performance")] // CultureCollection runs alone, see BUG-M2-02
    public void SwitchingCategoryOf2000Rows_IsFast_AC16()
    {
        var model = new ProgramListModel(_l);
        var snapshot = With([.. Enumerable.Range(0, 2000).Select(i => P("p" + i, "Prog" + i, size: i * 2_000_000L))]);
        _vm.Recount(snapshot);
        model.Apply(snapshot, new ProgramQuery(string.Empty, SortSpec.Default, _vm.Predicate));
        var toggle = false;

        var best = Best(5, () =>
        {
            _vm.Selected = Item(toggle ? ProgramCategory.All : ProgramCategory.Large);
            toggle = !toggle;
            model.Requery(new ProgramQuery(string.Empty, SortSpec.Default, _vm.Predicate));
        });

        Assert.True(best < TimeSpan.FromMilliseconds(300), $"100 ms budget with ×3 margin, took {best.TotalMilliseconds:0.0} ms");
    }
}
