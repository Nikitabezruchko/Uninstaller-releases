using System.Collections.Specialized;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Tests.Localization;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-022 AC-1, AC-2, AC-11, AC-18, AC-19; F-024 AC-1…AC-5, AC-7, AC-10…AC-16, AC-18.</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramListModelTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly LocalizationService _ru = Localizer(AppLanguage.Ru);

    public void Dispose() => _culture.Dispose();

    private static ProgramQuery Q(string text = "", SortSpec? sort = null, Func<InstalledProgram, bool>? category = null) => new(text, sort ?? SortSpec.Default, category);

    private IReadOnlyList<string> Names(ProgramListModel model) => [.. model.Rows.Select(r => r.Name)];

    private static InstalledProgram[] Three() =>
    [
        P("discord", "Discord", "Discord Inc."),
        P("steam", "Steam", "Valve"),
        P("code", "Visual Studio Code", "Microsoft Corporation"),
    ];

    [Fact]
    public void HiddenPrograms_AreHiddenByTheCategoryOnly_AC1()
    {
        var model = new ProgramListModel(_ru);

        model.Apply(Snapshot(1, P("a", "A"), P("b", "B"), P("c", "C"), P("d", "D"), P("h", "Hidden", traits: ProgramTraits.Hidden)), Q(category: p => !p.Traits.HasFlag(ProgramTraits.Hidden)));

        Assert.Equal(4, model.Rows.Count);
        Assert.Equal(5, model.CatalogCount); // F-023: rows exist for every program, the category decides what is visible
        Assert.StartsWith("4 программы · ", SummaryFormatter.Format(model.Rows, _ru), StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultOrder_FollowsTheCultureAndThePublisher_AC2()
    {
        var model = new ProgramListModel(_ru);

        model.Apply(Snapshot(1, P("1", "beta"), P("2", "Alpha", "B"), P("3", "Ёлка"), P("4", "Яблоко"), P("5", "alpha", "A")), Q());

        // The script order (Latin before Cyrillic or the reverse) belongs to the culture data of the machine: ICU ru-RU puts Cyrillic first,
        // Windows NLS puts Latin first. What the spec fixes holds on both: the publisher breaks the tie, each script is sorted by itself.
        var latin = model.Rows.Where(r => r.Letter is "A" or "B").Select(r => r.Id.Value).ToList();
        var cyrillic = model.Rows.Where(r => r.Letter is "Ё" or "Я").Select(r => r.Id.Value).ToList();
        Assert.Equal(["5", "2", "1"], latin);
        Assert.Equal(["3", "4"], cyrillic);
        Assert.Equal(5, model.Rows.Count);
        var ids = model.Rows.Select(r => r.Id.Value).ToList();
        Assert.True(ids.SequenceEqual(["5", "2", "1", "3", "4"]) || ids.SequenceEqual(["3", "4", "5", "2", "1"]), string.Join(",", ids));
    }

    [Fact]
    public void ChangedProgram_KeepsItsRow_AndOthersKeepTheirs_AC11()
    {
        var model = new ProgramListModel(_ru);
        var a = P("a", "A");
        var b = P("b", "B");
        model.Apply(Snapshot(1, a, b), Q());
        var rowA = model.Rows[0];
        var rowB = model.Rows[1];

        model.Apply(Snapshot(2, a, b with { Data = b.Data with { Version = "2.0" } }), Q());

        Assert.Same(rowA, model.Rows[0]);
        Assert.Same(rowB, model.Rows[1]);
        Assert.Equal("2.0", rowB.Program.Data.Version);
    }

    [Fact]
    public void AMissedSnapshot_IsCaughtUpByTheDiff()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, P("a", "A")), Q());

        model.Apply(Snapshot(5, P("a", "A"), P("b", "B")), Q()); // snapshots 2…4 never reached the list

        Assert.Equal(["A", "B"], Names(model));
        model.Apply(Snapshot(6, P("b", "B")), Q());
        Assert.Equal(["B"], Names(model));
    }

    [Fact]
    public void MassChange_IsOneReset_AFewChanges_AreSingleNotifications()
    {
        var model = new ProgramListModel(_ru);
        var events = new List<NotifyCollectionChangedAction>();
        model.Rows.CollectionChanged += (_, e) => events.Add(e.Action);
        var programs = Enumerable.Range(0, 300).Select(i => P($"p{i:000}", $"Name {i:000}", size: i)).ToList();

        var first = model.Apply(Snapshot(1, programs), Q());
        Assert.True(first.Reset);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);

        events.Clear();
        var one = model.Apply(Snapshot(2, programs.Append(P("zz", "Name 0005 new"))), Q());
        Assert.False(one.Reset);
        Assert.Equal([NotifyCollectionChangedAction.Add], events);

        events.Clear();
        var resort = model.Requery(Q(sort: new SortSpec(SortField.Size, true)));
        Assert.True(resort.Reset); // a total reordering: far more than 64 moves
        Assert.Equal("Name 0005 new", model.Rows[^1].Name); // unknown size: last
        Assert.Equal("Name 299", model.Rows[0].Name);
    }

    [Theory]
    [InlineData("disc", "Discord")]
    [InlineData("VALVE", "Steam")]
    [InlineData("code microsoft", "Visual Studio Code")]
    [InlineData("code valve", "")]
    [InlineData("  disc   ", "Discord")]
    [InlineData("   ", "Discord,Steam,Visual Studio Code")]
    [InlineData("*", "")]
    public void Search_FR1_FR2(string text, string expected)
    {
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, Three()), Q());

        model.Requery(Q(text));

        Assert.Equal(expected, string.Join(',', Names(model)));
    }

    [Fact]
    public void Search_DoesNotConfuseYoAndYe_AC5()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, P("1", "Ёлка"), P("2", "Елка")), Q());

        model.Requery(Q("ёлка"));

        Assert.Equal(["Ёлка"], Names(model));
    }

    [Fact]
    public void QueryKeepsTheTextWhenOnlyTheCategoryChanges_AC7()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, P("1", "Discord", traits: ProgramTraits.New), P("2", "Discord PTB"), P("3", "Steam")), Q());

        model.Requery(new ProgramQuery("disc", SortSpec.Default, p => p.Traits.HasFlag(ProgramTraits.New)));
        Assert.Equal(["Discord"], Names(model));

        model.Requery(new ProgramQuery("disc", SortSpec.Default));
        Assert.Equal(["Discord", "Discord PTB"], Names(model));
    }

    [Fact]
    public void NewSnapshot_IsFilteredByTheActiveQuery_AC11F024()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, Three()), Q("disc"));

        model.Apply(Snapshot(2, Three().Append(P("ptb", "Discord PTB"))), Q("disc"));

        Assert.Equal(["Discord", "Discord PTB"], Names(model));
    }

    [Fact]
    public void SortBySize_PutsUnknownLast_InBothDirections_AC12()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(
            Snapshot(1, P("a", "Alpha", size: 5L << 30), P("b", "Beta"), P("c", "Gamma", size: 1L << 20), P("d", "Delta", size: 7, sizeState: SizeState.Calculating)),
            Q(sort: SortSpec.FirstClick(SortField.Size)));

        Assert.Equal(["Alpha", "Gamma", "Beta", "Delta"], Names(model));

        model.Requery(Q(sort: SortSpec.FirstClick(SortField.Size).Click(SortField.Size)));

        Assert.Equal(["Gamma", "Alpha", "Beta", "Delta"], Names(model));
    }

    [Fact]
    public void SortByDateAndPublisher_PutUnknownLast_AC13_AC14()
    {
        var model = new ProgramListModel(_ru);
        model.Apply(
            Snapshot(1, P("a", "A", "Valve", date: new DateOnly(2024, 1, 1)), P("b", "B", date: null), P("c", "C", "Adobe", date: new DateOnly(2025, 6, 1))),
            Q(sort: SortSpec.FirstClick(SortField.InstallDate)));

        Assert.Equal(["C", "A", "B"], Names(model));

        model.Requery(Q(sort: SortSpec.FirstClick(SortField.Publisher)));

        Assert.Equal(["C", "A", "B"], Names(model)); // Adobe, Valve, no publisher
    }

    [Fact]
    public void EqualKeys_FallBackToNameThenId_AndAreStable_AC15()
    {
        var model = new ProgramListModel(_ru);
        var snapshot = Snapshot(1, P("1", "Beta", size: 100), P("2", "Alpha", size: 100), P("3", "Alpha", size: 100));
        var size = Q(sort: SortSpec.FirstClick(SortField.Size));

        model.Apply(snapshot, size);
        var first = model.Rows.Select(r => r.Id.Value).ToList();
        model.Apply(Snapshot(2, snapshot.Programs), size);

        Assert.Equal(["2", "3", "1"], first);
        Assert.Equal(first, model.Rows.Select(r => r.Id.Value));
    }

    [Fact]
    public void NewSizeReordersTheList_AC16()
    {
        var model = new ProgramListModel(_ru);
        var a = P("a", "A", size: 1 << 20);
        var x = P("x", "X", size: 1 << 10);
        var size = Q(sort: SortSpec.FirstClick(SortField.Size));
        model.Apply(Snapshot(1, a, x), size);
        Assert.Equal("A", model.Rows[0].Name);

        model.Apply(Snapshot(2, a, x with { Data = x.Data with { SizeBytes = 10L << 30 } }), size);

        Assert.Equal("X", model.Rows[0].Name);
    }

    [Fact]
    public void StateOf_FollowsTheSourcesAndCounts()
    {
        var loading = new SourceStatus(SourceState.Loading, null);
        var failed = new SourceStatus(SourceState.Failed, "x");
        var loaded = new SourceStatus(SourceState.Loaded, null);
        CatalogSnapshot S(long v, params (string, SourceStatus)[] sources) =>
            new(v, [], sources.ToImmutableDictionaryOf());

        Assert.Equal(ProgramsViewState.Loading, ProgramListModel.StateOf(CatalogSnapshot.Empty, 0, 0));
        Assert.Equal(ProgramsViewState.Loading, ProgramListModel.StateOf(S(1, ("registry", loaded), ("store", loading)), 0, 0));
        Assert.Equal(ProgramsViewState.Error, ProgramListModel.StateOf(S(1, ("registry", failed), ("store", loaded)), 0, 0));
        Assert.Equal(ProgramsViewState.Empty, ProgramListModel.StateOf(S(1, ("registry", loaded)), 0, 0));
        Assert.Equal(ProgramsViewState.Ready, ProgramListModel.StateOf(S(1, ("registry", failed)), 3, 3));
        Assert.Equal(ProgramsViewState.NoMatches, ProgramListModel.StateOf(S(1, ("registry", loaded)), 3, 0));
    }

    [Fact]
    [Trait("Category", "Performance")] // CultureCollection runs alone, see BUG-M2-02
    public void Timing_Build2000_Diff20_Filter_Sort()
    {
        var programs = Enumerable.Range(0, 2000).Select(i => P($"id{i:0000}", $"Program {(i * 7919) % 2000:0000}", $"Publisher {i % 50}", size: i * 1000L, date: new DateOnly(2020, 1, 1).AddDays(i))).ToArray();
        var changed = programs.Select((p, i) => i % 100 == 0 ? p with { Data = p.Data with { SizeBytes = (p.Data.SizeBytes ?? 0) + 5 } } : p).ToArray();

        // F-022 AC-18: build 2000 rows from a snapshot.
        var build = Best(5, () => new ProgramListModel(_ru).Apply(Snapshot(1, programs), Q()));
        Assert.True(build < TimeSpan.FromMilliseconds(100), $"build {build.TotalMilliseconds:0} ms");

        // F-022 AC-19: a diff of 20 changes.
        var model = new ProgramListModel(_ru);
        model.Apply(Snapshot(1, programs), Q());
        var next = Snapshot(2, changed);
        var back = Snapshot(3, programs);
        var diff = TimeSpan.MaxValue;
        for (var i = 0; i < 6; i++)
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            model.Apply(i % 2 == 0 ? next : back, Q());
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
            diff = elapsed < diff ? elapsed : diff;
        }

        Assert.True(diff < TimeSpan.FromMilliseconds(20), $"diff {diff.TotalMilliseconds:0} ms");

        // F-024 AC-18 (NFR-1, NFR-3): filter and re-sort 2000.
        var filter = Best(5, () => model.Requery(Q("program 12 publisher 7")));
        var sort = Best(5, () => model.Requery(Q(sort: new SortSpec(SortField.Size, true))));
        Assert.True(filter < TimeSpan.FromMilliseconds(50), $"filter {filter.TotalMilliseconds:0} ms");
        Assert.True(sort < TimeSpan.FromMilliseconds(50), $"sort {sort.TotalMilliseconds:0} ms");
    }
}

internal static class SourceDictionaryExtensions
{
    public static System.Collections.Immutable.ImmutableDictionary<string, SourceStatus> ToImmutableDictionaryOf(this (string Id, SourceStatus Status)[] sources) =>
        System.Collections.Immutable.ImmutableDictionary.CreateRange(sources.Select(s => KeyValuePair.Create(s.Id, s.Status)));
}
