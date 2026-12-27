using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Localization;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Testing;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Tests.Screens.Categories;

public sealed class NewProgramsTests
{
    private readonly ISeenProgramsStore _store = Substitute.For<ISeenProgramsStore>();

    private async Task<NewPrograms> Started(params string[]? previous)
    {
        _store.Load().Returns(previous);
        var tracker = new NewPrograms(_store);
        await tracker.Loaded;
        return tracker;
    }

    [Fact]
    public async Task FirstStart_NothingIsNew_ListIsRemembered()
    {
        var tracker = await Started(null);

        Assert.Empty(tracker.Observe(Built(SourceState.Loaded, "a")));
        await tracker.Saving;

        _store.Received(1).Save(Arg.Is<IReadOnlyCollection<string>>(ids => ids.Single() == "a"));
    }

    [Fact]
    public async Task NewSinceThePreviousRun_StaysNewUntilTheApplicationCloses()
    {
        var tracker = await Started("a");

        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));
        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));
        await tracker.Saving;

        _store.Received(1).Save(Arg.Any<IReadOnlyCollection<string>>());
    }

    [Fact]
    public async Task InstalledWhileTheApplicationRuns_IsNewAfterARefresh_EarlierMarksStay()
    {
        var tracker = await Started("a");
        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));

        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loading, "a", "b"))); // the refresh is running
        var after = tracker.Observe(Built(SourceState.Loaded, "a", "b", "c"));

        Assert.Equal([new ProgramId("b"), new ProgramId("c")], after.OrderBy(i => i.Value));
    }

    [Fact]
    public async Task SourceStillLoading_NothingSaved_FailedSourceKeepsPrevious()
    {
        var tracker = await Started("a", "store-app");

        tracker.Observe(Built(SourceState.Loading, "a"));
        await tracker.Saving;
        _store.DidNotReceive().Save(Arg.Any<IReadOnlyCollection<string>>());

        tracker.Observe(Built(SourceState.Failed, "a"));
        await tracker.Saving;
        _store.Received(1).Save(Arg.Is<IReadOnlyCollection<string>>(ids => ids.Contains("store-app")));
    }

    [Fact]
    public async Task FirstStartWithAFailedSource_NothingIsRemembered()
    {
        var tracker = await Started(null);

        tracker.Observe(Built(SourceState.Failed, "a"));
        await tracker.Saving;

        _store.DidNotReceive().Save(Arg.Any<IReadOnlyCollection<string>>());
    }

    [Fact]
    public async Task DeadEntry_IsNeitherNewNorRemembered()
    {
        var tracker = await Started("a");
        var built = Built(SourceState.Loaded, "a");
        var dead = ProgramTestData.P("dead", "Dead", traits: ProgramTraits.Broken);

        Assert.Empty(tracker.Observe(built with { Programs = built.Programs.Add(dead) }));
        await tracker.Saving;

        _store.Received(1).Save(Arg.Is<IReadOnlyCollection<string>>(ids => ids.Single() == "a"));
    }

    [Fact]
    public async Task Rules_CountAndMembershipAgree_HiddenExcluded_MenuItemAppearsAndSelectionFallsBack()
    {
        _store.Load().Returns(["a"]);
        var tracker = new NewPrograms(_store);
        await tracker.Loaded;
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\Q" });
        using var culture = new CultureScope();
        using var vm = new ProgramCategoriesViewModel(settings, TimeProvider.System, ProgramTestData.Localizer(AppLanguage.En),
            new ManualDispatcher(), new ListLogger<ProgramCategoriesViewModel>(), tracker);
        var item = vm.Items.Single(i => i.Category == ProgramCategory.New);
        Assert.True(item.IsAbsent);

        var built = Built(SourceState.Loaded, "a", "b");
        var hidden = ProgramTestData.P("h", "H", traits: ProgramTraits.Hidden);
        vm.Recount(built with { Programs = built.Programs.Add(hidden) });
        Assert.Equal((1, false), (item.Count, item.IsAbsent));
        vm.Selected = item;
        Assert.Equal(["b"], built.Programs.Add(hidden).Where(vm.Predicate).Select(p => p.Id.Value));

        var queries = 0;
        vm.QueryChanged += (_, _) => queries++;
        vm.Recount(Built(SourceState.Loaded, "a"));
        Assert.Equal((ProgramCategory.All, 0), (vm.Selected.Category, queries));
    }

    [Fact]
    public async Task RemovedAndInstalledAgainWhileRunning_IsNew_UntilClose_BUG_023_01()
    {
        var tracker = await Started("a", "b");
        Assert.Empty(tracker.Observe(Built(SourceState.Loaded, "a", "b")));

        Assert.Empty(tracker.Observe(Built(SourceState.Loaded, "a")));
        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));
        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));
        await tracker.Saving;

        // The next start: it is remembered again, so it is not new.
        _store.Received().Save(Arg.Is<IReadOnlyCollection<string>>(ids => ids.Contains("b")));
    }

    [Fact]
    public async Task RemovedAndInstalledAgain_OnTheVeryFirstStart_IsNewToo()
    {
        var tracker = await Started(null);
        tracker.Observe(Built(SourceState.Loaded, "a", "b"));
        tracker.Observe(Built(SourceState.Loaded, "a"));

        Assert.Equal([new ProgramId("b")], tracker.Observe(Built(SourceState.Loaded, "a", "b")));
    }

    [Theory]
    [InlineData(SourceState.Loading)]
    [InlineData(SourceState.Failed)]
    [InlineData(SourceState.Partial)]
    public async Task MissingWhileItsSourceIsNotFullyRead_IsNotARemoval(SourceState state)
    {
        var tracker = await Started("a", "b");
        tracker.Observe(Built(SourceState.Loaded, "a", "b"));
        tracker.Observe(Built(state, "a"));

        Assert.Empty(tracker.Observe(Built(SourceState.Loaded, "a", "b")));
    }

    [Fact]
    public async Task LeftAsADeadEntry_ThenInstalledAgain_IsNew()
    {
        var tracker = await Started("a", "b");
        var built = Built(SourceState.Loaded, "a", "b");
        tracker.Observe(built);

        // The uninstaller left its record behind: the program is in the list, but not installed.
        var dead = ProgramTestData.P("b", "b", traits: ProgramTraits.Broken);
        Assert.Empty(tracker.Observe(built with { Programs = [built.Programs[0], dead] }));

        Assert.Equal([new ProgramId("b")], tracker.Observe(built));
    }

    [Fact]
    public async Task TheReReadAfterARemovalInTheApplication_DropsTheProgram_AndAReinstallIsNew()
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.En));
        var tracker = await Started("a", "b");
        var records = new[] { ProgramTestData.Record("a", "Alpha"), ProgramTestData.Record("b", "Beta") };
        await rig.LoadAsync(records);
        tracker.Observe(rig.Catalog.Current);
        var reread = new ProgramCatalogRefresh(rig.Catalog, new ListLogger<ProgramCatalogRefresh>()); // what the uninstall session calls

        rig.Registry.Records = [records[0]];
        var after = await reread.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal(["a"], after.Programs.Select(p => p.Id.Value));
        tracker.Observe(rig.Catalog.Current);

        rig.Registry.Records = records;
        await reread.RefreshAsync(TestContext.Current.CancellationToken);

        Assert.Equal([new ProgramId("b")], tracker.Observe(rig.Catalog.Current));
    }

    private static CatalogSnapshot Built(SourceState state, params string[] ids)
    {
        var built = ProgramTestData.Snapshot(1, [.. ids.Select(id => ProgramTestData.P(id, id))]);
        return built with { Sources = built.Sources.Clear().Add("registry", new SourceStatus(state, null)) };
    }
}
