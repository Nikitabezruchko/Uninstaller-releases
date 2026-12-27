using System.Collections.Concurrent;
using System.Diagnostics;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-017 snapshot/diff/pipeline behaviour. Sources are fakes (S-17).</summary>
public sealed class ProgramCatalogTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly FakeProgramSource _registry = new("registry");
    private readonly FakeProgramSource _store = new("store");
    private readonly ListLogger<ProgramCatalog> _log = new();
    private readonly ConcurrentQueue<CatalogChangedEventArgs> _events = new();

    private ProgramCatalog Catalog(IEnumerable<IProgramEnricher>? enrichers = null, IEnumerable<IProgramClassifier>? classifiers = null, params IProgramSource[] sources)
    {
        var checker = new InstallPathChecker(
            new PathNormalizer(_system.Environment, _system.FileSystem), _system.Environment, _system.FileSystem, new ListLogger<InstallPathChecker>());
        var catalog = new ProgramCatalog(
            sources.Length == 0 ? [_registry, _store] : sources,
            enrichers ?? [],
            classifiers ?? [new BuiltInProgramClassifier()],
            checker,
            TestClock.Create(),
            _log);
        catalog.Changed += (_, e) => _events.Enqueue(e);
        return catalog;
    }

    private static ProgramRecord Rec(string id, string name, string source = "registry", string? mergeKey = null, string? version = null) =>
        new(new ProgramId(id), source, mergeKey, 0, new ProgramData { DisplayName = name, Version = version, KeyName = id }, [id]);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the catalog.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task TwoLoadsOfUnchangedSources_GiveSameIdsAndEmptyDiff() // AC-4
    {
        _registry.Records = [Rec("reg:1", "One"), Rec("reg:2", "Two")];
        var catalog = Catalog();

        await catalog.LoadAsync(CancellationToken.None);
        var ids = catalog.Current.Programs.Select(p => p.Id.Value).ToList();
        _events.Clear();
        await catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(ids, catalog.Current.Programs.Select(p => p.Id.Value));
        Assert.NotEmpty(_events);
        Assert.All(_events, e => Assert.True(e.Diff.IsEmpty));
    }

    [Fact]
    public async Task FailingSource_IsReported_OthersArePublished() // AC-19
    {
        _registry.Records = [Rec("reg:1", "One")];
        _store.Failure = new InvalidOperationException("store broke");
        var catalog = Catalog();

        await catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(["reg:1"], catalog.Current.Programs.Select(p => p.Id.Value));
        Assert.Equal(new SourceStatus(SourceState.Failed, "store broke"), catalog.Current.Sources["store"]);
        Assert.Equal(SourceState.Loaded, catalog.Current.Sources["registry"].State);
        Assert.Contains(_log.Errors, e => e.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task FailedSource_KeepsLastGoodRecords_AndIsRetriedOnNextRefresh() // FR-16
    {
        _store.Records = [Rec("pfn:S", "Store app", "store")];
        var catalog = Catalog();
        await catalog.LoadAsync(CancellationToken.None);

        _store.Failure = new InvalidOperationException("later failure");
        await catalog.LoadAsync(CancellationToken.None);

        Assert.NotNull(catalog.Current.Find(new ProgramId("pfn:S")));
        Assert.Equal(SourceState.Failed, catalog.Current.Sources["store"].State);

        _store.Failure = null;
        await catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(SourceState.Loaded, catalog.Current.Sources["store"].State);
        Assert.Equal(3, _store.ReadCount);
    }

    [Fact]
    public async Task RegistrySnapshot_ComesBeforeSlowSource_ThenDiffAddsItsPrograms() // AC-20
    {
        _registry.Records = [Rec("reg:1", "One")];
        _store.Records = [Rec("pfn:A", "A", "store"), Rec("pfn:B", "B", "store")];
        _store.Hold();
        var catalog = Catalog();

        var load = catalog.LoadAsync(CancellationToken.None);
        await WaitForAsync(() => catalog.Current.Programs.Length == 1);

        Assert.Equal(SourceState.Loading, catalog.Current.Sources["store"].State);
        Assert.False(load.IsCompleted);
        _events.Clear();
        _store.Release();
        await load;

        var last = _events.Last();
        Assert.Equal(2, last.Diff.Added.Length);
        Assert.Empty(last.Diff.Removed);
        Assert.Equal(3, catalog.Current.Programs.Length);
    }

    [Fact]
    public async Task PublishedSnapshots_AreImmutable_AndDiffNamesChangedProgram() // AC-21
    {
        _registry.Records = [Rec("reg:X", "X", version: "1.0"), Rec("reg:Y", "Y")];
        var catalog = Catalog();
        await catalog.LoadAsync(CancellationToken.None);
        var s1 = catalog.Current;

        _registry.Records = [Rec("reg:X", "X", version: "2.0"), Rec("reg:Y", "Y")];
        _events.Clear();
        await catalog.LoadAsync(CancellationToken.None);

        Assert.Equal("1.0", s1.Find(new ProgramId("reg:X"))!.Data.Version);
        Assert.Equal("2.0", catalog.Current.Find(new ProgramId("reg:X"))!.Data.Version);
        var changed = _events.SelectMany(e => e.Diff.Changed).Select(i => i.Value).Distinct().ToList();
        Assert.Equal(["reg:X"], changed);
        Assert.All(_events, e => Assert.Empty(e.Diff.Added.Concat(e.Diff.Removed)));
    }

    [Fact]
    public async Task RefreshOfOneSource_DoesNotTouchOthers() // AC-22
    {
        _registry.Records = [Rec("reg:X", "X"), Rec("reg:Y", "Y")];
        _store.Records = [Rec("pfn:S", "S", "store")];
        var catalog = Catalog();
        await catalog.LoadAsync(CancellationToken.None);
        _registry.Records = [Rec("reg:X", "X")];
        _events.Clear();

        await catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);

        Assert.Equal(["reg:Y"], _events.SelectMany(e => e.Diff.Removed).Select(i => i.Value));
        Assert.DoesNotContain(_events.SelectMany(e => e.Diff.Added.Concat(e.Diff.Changed)), i => i.Value == "pfn:S");
        Assert.Equal(1, _store.ReadCount);
        Assert.NotNull(catalog.Current.Find(new ProgramId("pfn:S")));
    }

    [Fact]
    public async Task Events_ComeInVersionOrder()
    {
        _registry.Records = [Rec("reg:1", "One")];
        _store.Records = [Rec("pfn:A", "A", "store")];
        var catalog = Catalog();

        await catalog.LoadAsync(CancellationToken.None);

        var versions = _events.Select(e => e.Snapshot.Version).ToList();
        Assert.Equal(versions.Order(), versions);
        Assert.Equal(versions.Count, versions.Distinct().Count());
        Assert.Equal(versions[^1], catalog.Current.Version);
    }

    [Fact]
    public async Task CustomClassifier_AddsTraitWithoutCatalogChanges() // AC-23
    {
        _registry.Records = [Rec("reg:G", "Game"), Rec("reg:O", "Other")];
        var catalog = Catalog(classifiers: [new BuiltInProgramClassifier(), new GameClassifier("reg:G")]);

        await catalog.LoadAsync(CancellationToken.None);

        Assert.True(catalog.Current.Find(new ProgramId("reg:G"))!.Traits.HasFlag(ProgramTraits.Game));
        Assert.False(catalog.Current.Find(new ProgramId("reg:O"))!.Traits.HasFlag(ProgramTraits.Game));
    }

    [Fact]
    public async Task Enricher_PatchesData_UnknownIdIgnored_FailureIsLoggedOthersContinue()
    {
        _registry.Records = [Rec("reg:1", "One")];
        var good = new FakeEnricher("size", [new ProgramPatch(new ProgramId("reg:1"), d => d with { SizeBytes = 42 }), new ProgramPatch(new ProgramId("reg:gone"), d => d)]);
        var bad = new FakeEnricher("bad", failure: new InvalidOperationException("boom"));
        var catalog = Catalog([bad, good]);

        await catalog.LoadAsync(CancellationToken.None);

        Assert.Equal(42, catalog.Current.Find(new ProgramId("reg:1"))!.Data.SizeBytes);
        Assert.Single(catalog.Current.Programs);
        Assert.Contains(_log.Errors, e => e.Exception?.Message == "boom");
    }


    [Fact]
    public async Task ClassifierReturningNone_CannotClearNoLeftoverSearch() // S-15 invariant (T-3)
    {
        _registry.Records = [Rec("reg:S", "Ordinary") with { Data = new ProgramData { DisplayName = "Ordinary", SystemComponent = true } }];
        var catalog = Catalog(classifiers: [new BuiltInProgramClassifier(), new GameClassifier("none")]);

        await catalog.LoadAsync(CancellationToken.None);

        Assert.True(catalog.Current.Programs.Single().Traits.HasFlag(ProgramTraits.NoLeftoverSearch));
    }

    [Fact]
    public async Task EnricherRenamingSystemComponent_KeepsNoLeftoverSearch() // T-4
    {
        _registry.Records = [Rec("reg:S", "Hidden thing") with { Data = new ProgramData { DisplayName = "Hidden thing", SystemComponent = true } }];
        var rename = new FakeEnricher("rename", [new ProgramPatch(new ProgramId("reg:S"), d => d with { DisplayName = "Nice Name" })]);
        var catalog = Catalog([rename]);

        await catalog.LoadAsync(CancellationToken.None);

        var program = catalog.Current.Programs.Single();
        Assert.Equal("Nice Name", program.DisplayName);
        Assert.True(program.Traits.HasFlag(ProgramTraits.NoLeftoverSearch));
    }

    [Fact]
    public async Task CancelledRefresh_DoesNotLeaveSourceLoading() // R1-3
    {
        _registry.Records = [Rec("reg:1", "One")];
        var catalog = Catalog();
        await catalog.LoadAsync(CancellationToken.None);
        _store.Hold();
        using var cts = new CancellationTokenSource();

        var refresh = catalog.RefreshAsync(new HashSet<string> { "store" }, cts.Token);
        await WaitForAsync(() => _store.ReadCount >= 2); // the first read was the initial load; this one is held
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
        await catalog.RefreshAsync(new HashSet<string> { "registry" }, CancellationToken.None);
        Assert.NotEqual(SourceState.Loading, catalog.Current.Sources["store"].State);
    }
    [Fact]
    public async Task Cancellation_ThrowsAndKeepsPublishedSnapshots()
    {
        _registry.Records = [Rec("reg:1", "One")];
        var catalog = Catalog();
        await catalog.LoadAsync(CancellationToken.None);
        var before = catalog.Current;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.LoadAsync(cts.Token));

        Assert.Same(before, catalog.Current);
    }

    private sealed class GameClassifier(string id) : IProgramClassifier
    {
        public ProgramClassification Classify(InstalledProgram program, ClassificationContext context) =>
            new(program.Id.Value == id ? ProgramTraits.Game : ProgramTraits.None);
    }

    private sealed class FakeEnricher(string id, IReadOnlyList<ProgramPatch>? patches = null, Exception? failure = null) : IProgramEnricher
    {
        public string Id { get; } = id;

        public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
        {
            if (failure is not null)
            {
                throw failure;
            }

            sink.Submit(patches ?? []);
            return Task.CompletedTask;
        }
    }
}
