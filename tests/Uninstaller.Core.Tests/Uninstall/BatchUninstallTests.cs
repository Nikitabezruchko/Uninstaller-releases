using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-076 (P-62): the batch on the real <see cref="UninstallWorkflow"/> over the fakes of <see cref="WorkflowFixture"/> (S-17).</summary>
public sealed class BatchUninstallTests
{
    private readonly WorkflowFixture _f = new();
    private readonly FakeUi _ui = new();
    private readonly FakeHost _host;
    private readonly Dictionary<string, CatalogSnapshot> _captured = [];
    private readonly Dictionary<string, NativeOutcome> _outcomes = [];
    private readonly HashSet<string> _noMethod = [];
    private readonly List<(string Id, ImmutableArray<Finding> Selected, QuarantineMode Mode)> _plans = [];
    private readonly List<CatalogSnapshot> _commonIndexes = []; // the snapshots the common search and removal were checked against
    private bool _common;
    private BatchRun? _run;

    public BatchUninstallTests()
    {
        _host = new FakeHost(_ui, _f);
        _f.Method.IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>())
            .Returns(call => !_noMethod.Contains(call.Arg<InstalledProgram>().Id.Value));
        _f.Method.RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var p = call.Arg<InstalledProgram>();
            _f.Log("Run:" + p.Id.Value, 0);
            _ui.OnRun?.Invoke(p);
            var outcome = _outcomes.GetValueOrDefault(p.Id.Value, NativeOutcome.Removed);
            if (outcome is NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired)
            {
                RemoveFromCatalog(p.Id.Value);
            }

            return new NativeResult(Guid.NewGuid(), p, outcome, TimeSpan.FromSeconds(1),
                outcome is NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired, outcome == NativeOutcome.Error ? 1603 : 0);
        });
        _f.Anchors.CaptureTargetsAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Any<IReadOnlyList<ProgramId>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var id = call.Arg<ProgramId>().Value;
                _f.Log("Capture:" + id, 0);
                _captured[id] = call.Arg<CatalogSnapshot>();
                return _f.CreateTargets(call.Arg<ProgramId>(), call.Arg<IReadOnlyList<ProgramId>>());
            });
        _f.Executor.ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<Uninstaller.Core.Anchors.ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var plan = call.Arg<RemovalPlan>();
                _f.Log("Execute:" + Ids(plan.Targets), 0);
                _plans.Add((Ids(plan.Targets), plan.Selected, plan.Mode));
                return ExecResult?.Invoke(plan) ?? WorkflowFixture.Summary(plan, cancelled: false);
            });
        _f.Scanner.ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => _f.Log("Scan:" + Ids(call.Arg<ScanRequest>().Targets), Scan(call.Arg<ScanRequest>().Targets)));
        _f.Anchors.BuildIndexAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<RemovalTargets>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            if (_common)
            {
                _commonIndexes.Add(call.Arg<CatalogSnapshot>());
            }

            return new Uninstaller.Core.Anchors.ForeignInstallIndex(call.Arg<RemovalTargets>(), call.Arg<CatalogSnapshot>().Version, [], Uninstaller.Core.Anchors.PathTrie.Build([]), []);
        });
        _host.OnLeftovers = programs =>
        {
            _common = true;
            _f.Log("Leftovers:" + string.Join(',', programs.Select(p => p.Id.Value)), 0);
        };
    }

    private static string Ids(RemovalTargets targets) => string.Join(',', targets.All.Select(t => t.Program.Value));

    private void RemoveFromCatalog(string id) =>
        _f.Fresh = _f.Fresh with { Programs = [.. _f.Fresh.Programs.Where(p => p.Id.Value != id)] };

    /// <summary>For every target: one High finding (selected by default) and one Low.</summary>
    private ScanResult Scan(RemovalTargets targets)
    {
        Finding Make(RemovalTarget owner, string folder, Confidence confidence) =>
            Finding.Create(new Candidate(new FileSystemTarget(_f.Normalizer.Normalize($@"C:\ProgramData\{folder}", Uninstaller.Core.Paths.PathInputKind.Literal).Value!, true),
                FindingGroup.Files, [new Evidence(EvidenceKind.PathInsideInstallRoot, confidence, owner.Program, folder)]), owner, targets);
        return new ScanResult(ScanStatus.Completed,
            [.. targets.All.SelectMany(t => new[] { Make(t, t.Program.Value, Confidence.High), Make(t, t.Program.Value + "-low", Confidence.Low) })],
            [], [], [], false, new ScanSummary(targets.All.Count, 0, targets.All.Count));
    }

    private Func<RemovalPlan, RemovalSummary>? ExecResult { get; set; }

    private static InstalledProgram Make(string id, ProgramTraits traits = ProgramTraits.None) =>
        new(new ProgramId(id), id.ToUpperInvariant(), "registry",
            new ProgramData { DisplayName = id.ToUpperInvariant(), KeyName = id, Version = "1.0", Publisher = "Vendor" }, [], traits, InstallPathState.Present);

    private BatchUninstaller NewBatch(params InstalledProgram[] programs)
    {
        _f.Snapshot = new CatalogSnapshot(1, [.. programs.OrderBy(p => p.Id.Value, StringComparer.Ordinal)], ImmutableDictionary<string, SourceStatus>.Empty);
        _f.Fresh = _f.Snapshot with { Version = 2 };
        _queue = programs;
        return new BatchUninstaller(_f.Workflow ?? _f.Create(), _f.Catalog, _f.Journal, NullLogger<BatchUninstaller>.Instance);
    }

    private InstalledProgram[] _queue = [];

    private Task<BatchSummary> RunAsync(BatchUninstaller batch)
    {
        _run = batch.Create(_queue, _host)!;
        _ui.Run = _run;
        return _run.RunAsync(TestContext.Current.CancellationToken);
    }

    private IEnumerable<string> Calls(string prefix) => _f.Calls.Where(c => c.StartsWith(prefix, StringComparison.Ordinal));

    // AC-1 (FR-1, FR-2)
    [Fact]
    public void AC1_SelectAll_SkipsSystemComponentsAndStopsAtLimit()
    {
        var all = Enumerable.Range(0, 25).Select(i => Make("p" + i, i == 3 ? ProgramTraits.NoLeftoverSearch : ProgramTraits.None)).ToList();
        var selection = new BatchSelection();
        Assert.Equal(20, selection.SelectVisible(all, busy: false));
        Assert.False(selection.Contains(all[3].Id));
        Assert.Equal(BatchRefusal.SystemComponent, selection.TryAdd(all[3], busy: false));
        Assert.Equal(BatchRefusal.LimitReached, selection.TryAdd(all[24], busy: false));
        Assert.Equal(20, selection.Count);
    }

    [Fact]
    public void AC1_SelectAll_TakesOnlyVisibleRows_AndRefusesWhileBusy()
    {
        var all = Enumerable.Range(0, 25).Select(i => Make("p" + i)).ToList();
        var selection = new BatchSelection();
        Assert.Equal(10, selection.SelectVisible(all.Take(10), busy: false));
        Assert.Equal(10, selection.Count);
        Assert.Equal(BatchRefusal.Busy, selection.TryAdd(all[20], busy: true));
    }

    // F-090 FR-9: the own program that reached a batch past the catalog is refused by its session.
    [Fact]
    public async Task F090_TheOwnProgramInABatch_IsNotRunAndNothingIsRemoved()
    {
        var own = Make("reg:HKLM:64:" + InstallerIdentity.UninstallKeyName);

        await RunAsync(NewBatch(own));

        Assert.Empty(Calls("Run:"));
        Assert.Empty(Calls("Execute:"));
    }

    // FR-4: the queue follows the order of the list, not the order of the clicks
    [Fact]
    public void AC1_QueueFollowsTheListOrder()
    {
        var all = Enumerable.Range(0, 6).Select(i => Make("p" + i)).ToList();
        var selection = new BatchSelection();
        selection.TryAdd(all[5], busy: false);
        selection.TryAdd(all[2], busy: false);
        Assert.Equal([all[2].Id, all[5].Id], selection.BuildQueue(all).Select(p => p.Id));
    }

    // AC-2 (FR-3): nothing happens before the run is started
    [Fact]
    public void AC2_CreatingARunTouchesNothing_AndBadQueuesAreRefused()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        var run = batch.Create(_queue, _host);
        Assert.NotNull(run);
        Assert.Empty(_f.Calls);
        Assert.Empty(_f.Journal.Entries);
        Assert.Null(batch.Create(_queue, _host)); // one batch at a time
        Assert.Throws<ArgumentException>(() => batch.Create([Make("s", ProgramTraits.NoLeftoverSearch)], _host));
        Assert.Throws<ArgumentException>(() => batch.Create([Make("a"), Make("a")], _host));
    }

    // AC-3 (FR-4, FR-5): all uninstallers one after another, then one search, one list, one removal
    [Fact]
    public async Task AC3_AllProgramsAreUninstalled_ThenOneCommonSearchAndRemoval()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _ui.Choose = scan => scan.DefaultSelection;
        var summary = await RunAsync(batch);
        Assert.Equal(BatchEnd.Completed, summary.End);
        Assert.Equal(["Capture:a", "Run:a", "Capture:b", "Run:b", "Capture:c", "Run:c", "Leftovers:a,b,c", "Scan:a,b,c", "Execute:a,b,c"],
            _f.Calls.Where(c => c.Contains(':', StringComparison.Ordinal)));
        Assert.Equal(["a", "b", "c"], _host.Opened);
        Assert.All(_host.ActiveWhenOpened, active => Assert.False(active)); // the previous scenario was over before the next one started
        Assert.All(summary.Items, i => Assert.Equal(BatchItemStatus.Removed, i.Status));
        Assert.Equal(["a", "b", "c"], summary.Items.Select(i => Assert.Single(i.Summary!.Removal!.Items).Finding.Owner.Program.Value));
        Assert.All(summary.Items, i => Assert.Equal(ScanState.Completed, i.Summary!.Scan));
    }

    // AC-4 (FR-5, S-11, S-12): only what the user chose, only quarantine; every program has the ordinary default selection
    [Fact]
    public async Task AC4_OnlyTheUsersChoiceIsExecuted_InQuarantineMode()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _ui.Choose = scan =>
        {
            Assert.Equal(["a", "b"], scan.DefaultSelection.Select(id => scan.All[id.Value].Owner.Program.Value).Order(StringComparer.Ordinal));
            return scan.DefaultSelection.Where(id => scan.All[id.Value].Owner.Program.Value == "b").ToHashSet();
        };
        var summary = await RunAsync(batch);
        var plan = Assert.Single(_plans);
        Assert.Equal("b", Assert.Single(plan.Selected).Owner.Program.Value);
        Assert.Equal(QuarantineMode.Quarantine, plan.Mode);
        Assert.Null(summary.Items[0].Summary!.Removal);
        Assert.NotNull(summary.Items[1].Summary!.Removal);
        Assert.All(summary.Items, i => Assert.Equal(BatchItemStatus.Removed, i.Status));
    }

    [Fact]
    public async Task AC4_NoAnswerRemovesNothing()
    {
        var summary = await RunAsync(NewBatch(Make("a"), Make("b")));
        Assert.Empty(_plans);
        Assert.Equal(BatchEnd.Completed, summary.End);
        Assert.Null(summary.Code);
    }

    [Fact]
    public async Task AC4_AFailingChoiceScreenRemovesNothing()
    {
        var batch = NewBatch(Make("a"));
        _ui.Choose = _ => throw new InvalidOperationException("dialog failed");
        var summary = await RunAsync(batch);
        Assert.Empty(_plans);
        Assert.Equal(BatchItemStatus.Removed, summary.Items[0].Status);
    }

    // AC-5 / AC-13 (FR-6, S-05/S-06): the others of the queue are in the fresh snapshot of every scenario
    [Fact]
    public async Task AC5_EveryScenarioGetsTheFreshSnapshotWithTheOtherProgramsOfTheQueue()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        var summary = await RunAsync(batch);
        Assert.Equal(3, summary.Items.Count(i => i.Status == BatchItemStatus.Removed));
        foreach (var id in new[] { "a", "b", "c" })
        {
            var snapshot = _captured[id];
            Assert.Equal(2, snapshot.Version); // the snapshot of the refresh, not the one of the confirmation
            Assert.All(new[] { "a", "b", "c" }.Where(other => string.CompareOrdinal(other, id) >= 0), other => Assert.NotNull(snapshot.Find(new ProgramId(other))));
        }
    }

    // AC-6 (FR-6)
    [Fact]
    public async Task AC6_AProgramRemovedByAnEarlierOneIsNotUninstalledAgain()
    {
        var batch = NewBatch(Make("l"), Make("g"), Make("c"));
        _ui.OnRun = p =>
        {
            if (p.Id.Value == "l")
            {
                RemoveFromCatalog("g");
            }
        };
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.AlreadyRemoved, BatchItemStatus.Removed], summary.Items.Select(i => i.Status));
        Assert.DoesNotContain("Run:g", _f.Calls);
        Assert.DoesNotContain("Capture:g", _f.Calls);
        Assert.Contains("Scan:l,c", _f.Calls);
    }

    // FR-5, FR-6 (S-05/S-06): a program whose removal is not confirmed is never a target of the common search. It stays foreign,
    // even if its entry has disappeared.
    [Theory]
    [InlineData(NativeOutcome.Error, false)]
    [InlineData(NativeOutcome.Error, true)]
    [InlineData(NativeOutcome.Unconfirmed, true)]
    public async Task FR6_AProgramNotConfirmedAsRemoved_StaysForeign(NativeOutcome outcome, bool entryGone)
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _outcomes["b"] = outcome;
        _ui.Answer = UninstallerResultAnswer.SearchLeftovers; // even then
        _host.Continue = BatchContinueAnswer.Continue;
        _ui.OnRun = p =>
        {
            if (entryGone && p.Id.Value == "b")
            {
                RemoveFromCatalog("b");
            }
        };
        _ui.Choose = scan => scan.DefaultSelection;

        var summary = await RunAsync(batch);

        Assert.Contains("Scan:a,c", _f.Calls);
        Assert.Equal(BatchItemStatus.Failed, summary.Items[1].Status);
        Assert.True(summary.Items[1].LeftoversNotSearched);
        Assert.Null(summary.Items[1].Summary!.Removal);
        Assert.Equal(2, _commonIndexes.Count); // the search and the re-check before the removal (S-14)
        Assert.All(_commonIndexes, snapshot =>
        {
            Assert.NotNull(snapshot.Find(new ProgramId("b")));
            Assert.Null(snapshot.Find(new ProgramId("a")));
        });
    }

    // FR-6: the uninstaller of c put a back
    [Fact]
    public async Task FR6_AProgramInstalledAgain_IsNotSearched()
    {
        var a = Make("a");
        var batch = NewBatch(a, Make("c"));
        _ui.OnRun = p =>
        {
            if (p.Id.Value == "c")
            {
                _f.Fresh = _f.Fresh with { Programs = [a, .. _f.Fresh.Programs] };
            }
        };
        var summary = await RunAsync(batch);
        Assert.Contains("Scan:c", _f.Calls);
        Assert.Equal([true, false], summary.Items.Select(i => i.StillInstalled));
        Assert.All(_commonIndexes, snapshot => Assert.NotNull(snapshot.Find(a.Id)));
    }

    // FR-11: a failed search changes nothing about the removed programs, but it is told
    [Fact]
    public async Task FR11_AFailedCommonSearch_IsReported()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _f.Scanner.ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>())
            .Returns<ScanResult>(_ => throw new InvalidOperationException("scan"));
        var summary = await RunAsync(batch);
        Assert.Equal("LeftoversFailed", summary.Code);
        Assert.Equal(BatchEnd.Completed, summary.End);
        Assert.All(summary.Items, i => Assert.Equal((BatchItemStatus.Removed, ScanState.Failed), (i.Status, i.Summary!.Scan)));
        Assert.Empty(_plans);
        Assert.False(batch.IsActive);
        Assert.False(_f.Workflow!.IsActive);
    }

    // AC-8 (FR-8)
    [Theory]
    [InlineData("continue", BatchItemStatus.Removed, BatchEnd.Completed)]
    [InlineData("stop", BatchItemStatus.NotProcessed, BatchEnd.Stopped)]
    [InlineData("closed", BatchItemStatus.NotProcessed, BatchEnd.Stopped)]
    public async Task AC8_AFailedProgramAsksWhetherToContinue(string answer, BatchItemStatus nextStatus, BatchEnd end)
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _outcomes["b"] = NativeOutcome.Error;
        switch (answer)
        {
            case "continue":
                _host.Continue = BatchContinueAnswer.Continue;
                break;
            case "closed":
                _host.ThrowOnContinue = true;
                break;
        }

        var summary = await RunAsync(batch);
        Assert.Equal(BatchItemStatus.Failed, summary.Items[1].Status);
        Assert.Equal(1, _host.ContinueAsked);
        Assert.Equal(nextStatus, summary.Items[2].Status);
        Assert.Equal(end, summary.End);
        Assert.Equal(nextStatus == BatchItemStatus.Removed, _f.Calls.Contains("Run:c"));
    }

    [Fact]
    public async Task AC8_NoQuestionAfterTheLastProgram()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _outcomes["b"] = NativeOutcome.Error;
        var summary = await RunAsync(batch);
        Assert.Equal(0, _host.ContinueAsked);
        Assert.Equal(BatchEnd.Completed, summary.End);
    }

    // AC-9 (FR-8)
    [Fact]
    public async Task AC9_NoUninstallerMeansSkippedWithoutQuestion()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _noMethod.Add("b");
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Skipped, BatchItemStatus.Removed], summary.Items.Select(i => i.Status));
        Assert.Equal(0, _host.ContinueAsked);
    }

    // AC-10 (FR-9): stopped while b is being uninstalled - c is not started, the leftovers of a are still offered
    [Fact]
    public async Task AC10_StopDuringAnUninstaller_StillOffersTheLeftoversOfTheRemovedPrograms()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _outcomes["b"] = NativeOutcome.WaitStopped;
        _ui.OnRun = p =>
        {
            if (p.Id.Value == "b")
            {
                _run!.Stop();
            }
        };
        _ui.Choose = scan => scan.DefaultSelection;
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Cancelled, BatchItemStatus.NotProcessed], summary.Items.Select(i => i.Status));
        Assert.Equal(BatchEnd.Stopped, summary.End);
        Assert.Contains("Execute:a", _f.Calls);
        Assert.NotNull(summary.Items[0].Summary!.Removal);
        Assert.Equal(0, _host.ContinueAsked);
    }

    // AC-10 (FR-9): stopped during the common search - nothing is removed
    [Fact]
    public async Task AC10_StopDuringTheCommonSearch_RemovesNothing()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _ui.Choose = scan => scan.DefaultSelection;
        _f.Scanner.ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            _run!.Stop();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
            return _f.Scan(call.Arg<ScanRequest>().Targets);
        });
        var summary = await RunAsync(batch);
        Assert.Equal(BatchEnd.Stopped, summary.End);
        Assert.Null(summary.Code);
        Assert.All(summary.Items, i => Assert.Equal((BatchItemStatus.Removed, ScanState.Cancelled), (i.Status, i.Summary!.Scan)));
        Assert.Empty(_plans);
    }

    [Fact]
    public async Task AC10_StopDuringTheChoice_RemovesNothing()
    {
        var batch = NewBatch(Make("a"));
        _ui.Choose = scan =>
        {
            _run!.Stop();
            return scan.DefaultSelection;
        };
        var summary = await RunAsync(batch);
        Assert.Equal(BatchEnd.Stopped, summary.End);
        Assert.Empty(_plans);
    }

    // R1-1 (FR-9): a stop that comes before the next program's first step never starts its uninstaller
    [Fact]
    public async Task R11_StopDuringTheCatalogRefresh_StartsNothingForTheNextProgram()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        var armed = false;
        _ui.OnRun = p => armed |= p.Id.Value == "a"; // after a's uninstaller the next refresh is the one of the batch for b
        _f.Catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (armed)
            {
                armed = false;
                _run!.Stop();
            }

            return _f.Fresh;
        });
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.NotProcessed, BatchItemStatus.NotProcessed], summary.Items.Select(i => i.Status));
        Assert.Equal(BatchEnd.Stopped, summary.End);
        Assert.DoesNotContain("Run:b", _f.Calls);
        Assert.DoesNotContain("Capture:b", _f.Calls);
        Assert.Equal(1, _f.Journal.Entries.Count(e => e.Kind == JournalActionKind.WorkflowStarted));
    }

    [Fact]
    public async Task R11_StopBeforeTheSessionStarts_StartsNothing()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _host.OnOpen = id =>
        {
            if (id == "b")
            {
                _run!.Stop();
            }
        };
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.NotProcessed], summary.Items.Select(i => i.Status));
        Assert.DoesNotContain("Capture:b", _f.Calls);
        Assert.Equal(1, _f.Journal.Entries.Count(e => e.Kind == JournalActionKind.WorkflowStarted));
    }

    [Fact]
    public async Task R11_StopBetweenAStepAndTheUninstaller_NeverStartsTheUninstaller()
    {
        _f.Plugins.Add(new WorkflowFixture.TestStep("stopper", (ctx, _) =>
        {
            if (ctx.Program.Id.Value == "b")
            {
                _run!.Stop();
            }

            return Task.FromResult(StepOutcome.Continue);
        }));
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Removed, BatchItemStatus.Cancelled, BatchItemStatus.NotProcessed], summary.Items.Select(i => i.Status));
        Assert.DoesNotContain("Run:b", _f.Calls);
        Assert.DoesNotContain("Run:c", _f.Calls);
        Assert.Equal(BatchEnd.Stopped, summary.End);
        Assert.Equal(0, _host.ContinueAsked);
    }

    // AC-11 (FR-11)
    [Fact]
    public async Task AC11_SummaryCountsOnlyWhatExists()
    {
        var batch = NewBatch(Make("a"), Make("b"), Make("c"));
        _outcomes["a"] = NativeOutcome.RemovedRebootRequired;
        _noMethod.Add("c");
        _ui.Choose = scan => scan.DefaultSelection;
        ExecResult = plan => new RemovalSummary([.. plan.Selected.Select(f => f.Owner.Program.Value == "b"
            ? new RemovalItemResult(f, RemovalStatus.Failed, "Busy")
            : new RemovalItemResult(f, RemovalStatus.Quarantined, MovedBytes: 2048))],
            new RemovalTotals(new Dictionary<RemovalStatus, int>(), 2048), new Dictionary<RemovalTarget, RemovalTotals>(), false);
        var summary = await RunAsync(batch);
        Assert.Equal(3, summary.Items.Length);
        Assert.Equal((1, 1, 1), (summary.Removed, summary.WithErrors, summary.Skipped));
        Assert.True(summary.RebootRequired);
        Assert.Equal(2048, summary.QuarantinedBytes);
        Assert.Null(summary.Items[2].Summary!.Removal);
        Assert.Equal(0, summary.Items[2].QuarantinedBytes);
    }

    // P-77: what was deleted permanently is never reported as "in quarantine"
    [Fact]
    public async Task P77_QuarantinedBytesExcludePermanentlyDeleted()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _ui.Choose = scan => scan.DefaultSelection;
        ExecResult = plan => new RemovalSummary(
            [new RemovalItemResult(plan.Selected[0], RemovalStatus.DeletedPermanently, MovedBytes: 1000),
                new RemovalItemResult(plan.Selected[1], RemovalStatus.PendingReboot, MovedBytes: 700)],
            new RemovalTotals(new Dictionary<RemovalStatus, int>(), 1700),
            new Dictionary<RemovalTarget, RemovalTotals>(), false, null, 2, 1, 200)
        {
            Erasure = new Dictionary<RemovalTarget, ErasureTotals> { [plan.Selected[1].Owner] = new(2, 1, 200) },
        };

        var summary = await RunAsync(batch);

        Assert.Equal([0L, 500L], summary.Items.Select(i => i.QuarantinedBytes));
        Assert.Equal([(0, 0), (2, 1)], summary.Items.Select(i => (i.Summary!.Removal!.KeptInQuarantine, i.Summary.Removal.ErasedAfterReboot)));
    }

    // AC-12 (FR-12, S-18)
    [Theory]
    [InlineData(false, "Completed")]
    [InlineData(true, "Stopped")]
    public async Task AC12_JournalHasTheBatchAroundThePrograms(bool stop, string end)
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _host.OnOpen = id =>
        {
            if (stop && id == "b")
            {
                _run!.Stop();
            }
        };
        await RunAsync(batch);
        var kinds = _f.Journal.Entries.Select(e => e.Kind)
            .Where(k => k is JournalActionKind.BatchStarted or JournalActionKind.BatchFinished or JournalActionKind.WorkflowStarted or JournalActionKind.WorkflowFinished)
            .ToList();
        List<JournalActionKind> expected = stop
            ? [JournalActionKind.BatchStarted, JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished, JournalActionKind.BatchFinished]
            : [JournalActionKind.BatchStarted, JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished,
                JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished, JournalActionKind.BatchFinished];
        Assert.Equal(expected, kinds);
        Assert.Equal(end, _f.Journal.Entries[^1].Data["end"]);
        Assert.Equal("2", _f.Journal.Entries.First(e => e.Kind == JournalActionKind.BatchStarted).Data["count"]);
    }

    [Fact]
    public async Task AC12_IfTheStartCannotBeJournaledNothingIsTouched()
    {
        var batch = NewBatch(Make("a"));
        _f.Journal.Fail = true;
        var summary = await RunAsync(batch);
        Assert.Equal(BatchEnd.Failed, summary.End);
        Assert.Equal(BatchItemStatus.NotProcessed, summary.Items[0].Status);
        Assert.Empty(_f.Calls);
    }

    // FR-6: fail-closed
    [Fact]
    public async Task NoFreshCatalog_MeansFailedAndTheOldSnapshotIsNeverUsed()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _f.Catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns<CatalogSnapshot>(_ => throw new CatalogRefreshException("down"));
        var summary = await RunAsync(batch);
        Assert.Equal([BatchItemStatus.Failed, BatchItemStatus.NotProcessed], summary.Items.Select(i => i.Status));
        Assert.Empty(Calls("Capture:"));
        Assert.Equal(1, _host.ContinueAsked);
    }

    [Fact]
    public async Task ClosingTheWindowAbortsAndTheRestIsNotRun()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        using var abort = new CancellationTokenSource();
        _ui.OnRun = _ => abort.Cancel();
        _run = batch.Create(_queue, _host)!;
        var summary = await _run.RunAsync(abort.Token);
        Assert.Equal(BatchEnd.Cancelled, summary.End);
        Assert.Equal(BatchItemStatus.NotProcessed, summary.Items[1].Status);
        Assert.DoesNotContain("Run:b", _f.Calls);
        Assert.Empty(Calls("Scan:")); // the window is closed: nothing more is searched or removed
        Assert.Equal(0, _host.ContinueAsked);
        Assert.Equal(JournalActionKind.BatchFinished, _f.Journal.Entries[^1].Kind);
    }

    // R1-4: the screen could not be shown — the place of the only batch must not stay taken
    [Fact]
    public async Task AnAbandonedRun_FreesThePlace_AStartedOneKeepsItToTheEnd()
    {
        var batch = NewBatch(Make("a"));
        var abandoned = batch.Create(_queue, _host)!;
        Assert.Null(batch.Create(_queue, _host));
        abandoned.Abandon();
        Assert.False(batch.IsActive);

        var active = false;
        _ui.OnRun = _ =>
        {
            _run!.Abandon();
            active = batch.IsActive;
        };
        await RunAsync(batch);

        Assert.True(active);
        Assert.False(batch.IsActive);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _run!.RunAsync(TestContext.Current.CancellationToken)); // a run is used once
        Assert.Single(Calls("Run:"));
    }

    [Fact]
    public async Task AnUnexpectedErrorInOneProgram_IsItsFailure_TheOthersGoOn()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        _host.OnOpen = id => _ = id == "a" ? throw new InvalidOperationException("the screen of the program") : id;
        _host.Continue = BatchContinueAnswer.Continue;

        var summary = await RunAsync(batch);

        Assert.Equal([BatchItemStatus.Failed, BatchItemStatus.Removed], summary.Items.Select(i => i.Status));
        Assert.Equal(["Run:b"], Calls("Run:"));
        Assert.Equal(1, _host.ContinueAsked);
    }

    /// <summary>Who only watches the batch cannot stop it.</summary>
    [Fact]
    public async Task AWatcherThatThrows_ChangesNothing()
    {
        var batch = NewBatch(Make("a"), Make("b"));
        batch.ActiveChanged += (_, _) => throw new InvalidOperationException("a window");
        var events = Substitute.For<IProgress<BatchEvent>>();
        events.When(e => e.Report(Arg.Any<BatchEvent>())).Do(_ => throw new InvalidOperationException("a list"));

        var summary = await batch.Create(_queue, _host, events)!.RunAsync(TestContext.Current.CancellationToken);

        Assert.Equal((BatchEnd.Completed, 2), (summary.End, summary.Removed));
        Assert.False(batch.IsActive);
    }

    // The pure mapping (FR-8, FR-11)
    [Theory]
    [InlineData(WorkflowEnd.Completed, NativeOutcome.Removed, BatchItemStatus.Removed)]
    [InlineData(WorkflowEnd.Completed, NativeOutcome.PendingReboot, BatchItemStatus.Removed)]
    [InlineData(WorkflowEnd.Completed, NativeOutcome.Unconfirmed, BatchItemStatus.Failed)]
    [InlineData(WorkflowEnd.FinishedByUser, NativeOutcome.Error, BatchItemStatus.Failed)]
    [InlineData(WorkflowEnd.UninstallerNotFound, null, BatchItemStatus.Skipped)]
    [InlineData(WorkflowEnd.Cancelled, null, BatchItemStatus.Cancelled)]
    [InlineData(WorkflowEnd.Failed, null, BatchItemStatus.Failed)]
    [InlineData(WorkflowEnd.StoppedByStep, null, BatchItemStatus.Failed)]
    public void OutcomeMapping(WorkflowEnd end, NativeOutcome? native, BatchItemStatus expected)
    {
        var program = Make("a");
        var result = native is { } o ? new NativeResult(Guid.NewGuid(), program, o, TimeSpan.Zero) : null;
        var summary = new UninstallSummary(Guid.NewGuid(), program, [], result, ScanState.NotRun, [], null, false, end, null, null);
        Assert.Equal(expected, BatchOutcome.Map(summary));
    }

    private sealed class FakeUi : IBatchLeftoversUi
    {
        public Func<WorkflowScan, IReadOnlySet<FindingId>?>? ChooseCore { get; set; }

        public UninstallerResultAnswer? Answer { get; set; }

        public Action<InstalledProgram>? OnRun { get; set; }

        public BatchRun? Run { get; set; }

        public InstalledProgram Current { get; set; } = null!;

        /// <summary>Default: the screen is closed — nothing is removed.</summary>
        public Func<WorkflowScan, IReadOnlySet<FindingId>?> Choose
        {
            set => ChooseCore = value;
        }

        public Task<TAnswer> AskAsync<TAnswer>(UninstallQuestion<TAnswer> question, CancellationToken ct) where TAnswer : struct, Enum =>
            Task.FromResult(question is UninstallerResultQuestion && Answer is { } answer ? (TAnswer)(object)answer : question.Conservative);

        public void Report(WorkflowEvent value)
        {
        }

        public Task<IReadOnlySet<FindingId>?> ChooseFindingsAsync(WorkflowScan scan, CancellationToken ct) =>
            Task.FromResult(ChooseCore?.Invoke(scan));
    }

    private sealed class FakeHost(FakeUi ui, WorkflowFixture fixture) : IBatchHost
    {
        public List<string> Opened { get; } = [];

        public List<bool> ActiveWhenOpened { get; } = [];

        public BatchContinueAnswer Continue { get; set; } = BatchContinueAnswer.Stop;

        public bool ThrowOnContinue { get; set; }

        public int ContinueAsked { get; private set; }

        public Action<string>? OnOpen { get; set; }

        public Action<IReadOnlyList<InstalledProgram>>? OnLeftovers { get; set; }

        public IBatchLeftoversUi OpenLeftovers(IReadOnlyList<InstalledProgram> programs)
        {
            OnLeftovers?.Invoke(programs);
            return ui;
        }

        public IBatchProgramUi Open(InstalledProgram program, int index, int count)
        {
            Opened.Add(program.Id.Value);
            OnOpen?.Invoke(program.Id.Value);
            ActiveWhenOpened.Add(fixture.Workflow!.IsActive);
            ui.Current = program;
            return ui;
        }

        public Task<BatchContinueAnswer> AskContinueAsync(BatchFailure failure, CancellationToken ct)
        {
            ContinueAsked++;
            return ThrowOnContinue ? throw new OperationCanceledException() : Task.FromResult(Continue);
        }
    }
}
