using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>
/// F-054 unit world: every service of the workflow is a fake (NSubstitute) that appends to one <see cref="Calls"/> log, so the order of
/// the calls is checked. Findings are built against the targets the fake anchor service captured (S-17: nothing touches a system).
/// </summary>
internal sealed class WorkflowFixture
{
    internal const string Roaming = @"C:\Users\u\AppData\Roaming\Zephyr";

    private readonly Lock _gate = new();
    private readonly List<string> _calls = [];
    private readonly List<WorkflowEvent> _events = [];
    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");

    internal WorkflowFixture()
    {
        Normalizer = new PathNormalizer(_system.Environment, _system.FileSystem);
        var data = new ProgramData { DisplayName = "Zephyr", KeyName = "Zephyr", Version = "1.0", Publisher = "Vendor" };
        Program = new InstalledProgram(new ProgramId("zephyr"), "Zephyr", "registry", data, [], ProgramTraits.None, InstallPathState.Present);
        Snapshot = new CatalogSnapshot(1, [Program], ImmutableDictionary<string, SourceStatus>.Empty);
        Fresh = Snapshot with { Version = 2 };

        Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(_ => new UninstallerCheck(@"C:\Zephyr\unins000.exe", null));
        Method.IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(_ => Log("IsAvailable", true));
        Method.RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("Run", Native(RunOutcome)));
        Method.RecheckAsync(Arg.Any<NativeResult>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("Recheck", call.Arg<NativeResult>() with { Outcome = RecheckOutcomes.Dequeue() }));

        Anchors.CaptureTargetsAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<ProgramId>(), Arg.Any<IReadOnlyList<ProgramId>>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("Capture", Targets = CreateTargets(call.Arg<ProgramId>(), call.Arg<IReadOnlyList<ProgramId>>())));
        Anchors.BuildIndexAsync(Arg.Any<CatalogSnapshot>(), Arg.Any<RemovalTargets>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("BuildIndex", new ForeignInstallIndex(call.Arg<RemovalTargets>(), call.Arg<CatalogSnapshot>().Version, [], PathTrie.Build([]), [])));
        Catalog.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ => Log("Refresh", Fresh));
        Scanner.ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("Scan", Scan(call.Arg<ScanRequest>().Targets)));
        Executor.ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(call => Log("Execute", Summary(call.Arg<RemovalPlan>(), cancelled: false)));
        Interaction.AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>())
            .Returns(_ => Log("Ask", Answers.Count > 0 ? Answers.Dequeue() : UninstallerResultAnswer.Finish));
    }

    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    internal PathNormalizer Normalizer { get; }

    internal InstalledProgram Program { get; private set; }

    /// <summary>Gives the program an Uninstall key, in the shown and in the fresh catalog alike.</summary>
    internal void Link(string key)
    {
        Program = Program with { LinkedKeys = [key] };
        Snapshot = Snapshot with { Programs = [Program] };
        Fresh = Snapshot with { Version = 2 };
    }

    internal CatalogSnapshot Snapshot { get; set; }

    internal CatalogSnapshot Fresh { get; set; }

    internal ProgramTraits Traits { get; set; }

    internal RemovalTargets? Targets { get; private set; }

    /// <summary>F-057: the captured anchors have something to search by (false = an unidentifiable target).</summary>
    internal bool Anchored { get; set; } = true;

    /// <summary>F-057 FR-2: the check of the program's own uninstaller used by the guard (found by default).</summary>
    internal IUninstallerCheck Check { get; } = Substitute.For<IUninstallerCheck>();

    internal NativeOutcome RunOutcome { get; set; } = NativeOutcome.Removed;

    internal Queue<NativeOutcome> RecheckOutcomes { get; } = new();

    internal Queue<UninstallerResultAnswer> Answers { get; } = new();

    internal INativeUninstallMethod Method { get; } = Substitute.For<INativeUninstallMethod>();

    internal IAnchorService Anchors { get; } = Substitute.For<IAnchorService>();

    internal ICatalogRefresh Catalog { get; } = Substitute.For<ICatalogRefresh>();

    internal ILeftoverScanner Scanner { get; } = Substitute.For<ILeftoverScanner>();

    internal IRemovalExecutor Executor { get; } = Substitute.For<IRemovalExecutor>();

    internal IUninstallInteraction Interaction { get; } = Substitute.For<IUninstallInteraction>();

    internal RecordingJournal Journal { get; } = new();

    internal List<IUninstallStep> Plugins { get; } = [];

    internal IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

    internal IReadOnlyList<WorkflowEvent> Events
    {
        get
        {
            lock (_gate)
            {
                return [.. _events];
            }
        }
    }

    internal IReadOnlyList<(string Step, StepState State)> Transitions =>
        [.. Events.OfType<StepStateChanged>().Select(e => (e.Step.Id, e.State))];

    /// <summary>F-055: the settings store given to the workflow (null = the question is never asked).</summary>
    internal Core.Settings.ISettingsStore? Settings { get; set; }

    internal UninstallWorkflow? Workflow { get; private set; }

    /// <summary>F-069: the planner of additional targets (null = none).</summary>
    internal IAdditionalTargetPlanner? Library { get; set; }

    internal UninstallWorkflow Create() => Workflow = new(
        [Method], Plugins, Anchors, Catalog, Scanner, Executor, Journal, TimeProvider.System, new ListLogger<UninstallWorkflow>(), Settings, _system.FileSystem,
        new ForcedUninstallGuard(Check), Library);

    internal UninstallRequest Request(InstalledProgram? program = null, bool forced = false) =>
        new(program ?? Program, Snapshot, Interaction, new SyncProgress<WorkflowEvent>(e =>
        {
            lock (_gate)
            {
                _events.Add(e);
            }
        }), forced);

    internal UninstallSession Start(bool forced = false)
    {
        var session = (Workflow ?? Create()).TryStart(Request(forced: forced));
        Assert.NotNull(session);
        return session;
    }

    internal Uninstaller.Testing.Fakes.FakeFileSystem Files => _system.FileSystem;

    /// <summary>Phase 1 of a new session.</summary>
    internal async Task<(UninstallSession Session, PhaseOneResult Result)> RunAsync(bool forced = false)
    {
        var session = Start(forced);
        return (session, await session.RunUntilScanAsync(Ct));
    }

    internal T Log<T>(string call, T value)
    {
        lock (_gate)
        {
            _calls.Add(call);
        }

        return value;
    }

    internal int Count(string call) => Calls.Count(c => c == call);

    internal NativeResult Native(NativeOutcome outcome) =>
        new(Guid.NewGuid(), Program, outcome, TimeSpan.FromSeconds(1), outcome is NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired,
            outcome == NativeOutcome.Error ? 1603 : 0, SystemError: outcome == NativeOutcome.StartFailed ? 193 : null);

    internal RemovalTargets CreateTargets(ProgramId id, IReadOnlyList<ProgramId>? additional = null)
    {
        ProgramAnchors Anchor(ProgramId program, string name) => new(program, name, Traits, [], [], Anchored ? ["{11111111-1111-1111-1111-111111111111}"] : [], [], [], [], NameProfile.Create("Zephyr", null, []), [], []);
        return new RemovalTargets(Anchor(id, Program.DisplayName), (additional ?? []).Select(g => Anchor(g, g.Value)));
    }

    /// <summary>Three findings: High (selected by default), Low (selectable, not selected), S-06 conflict (not selectable).</summary>
    internal ScanResult Scan(RemovalTargets targets)
    {
        var owner = targets.Primary;
        Finding Make(string path, EvidenceKind kind, Confidence confidence) =>
            Finding.Create(new Candidate(new FileSystemTarget(Normalizer.Normalize(path, PathInputKind.Literal).Value!, true), FindingGroup.Files,
                [new Evidence(kind, confidence, owner.Program, path)]), owner, targets);
        var high = Make(Roaming, EvidenceKind.PathInsideInstallRoot, Confidence.High);
        var low = Make(@"C:\Users\u\AppData\Local\Zeph", EvidenceKind.NameToken, Confidence.Low);
        var other = new ProgramId("other");
        var conflict = Make(@"C:\ProgramData\Zephyr", EvidenceKind.PathInsideInstallRoot, Confidence.High)
            .WithSkipReason(SkipReason.PossiblyOwnedBy([new ConflictingProgram(other, "Other",
                [new Evidence(EvidenceKind.PathInsideInstallRoot, Confidence.High, other, "x")])]));
        return new ScanResult(ScanStatus.Completed, [high, low, conflict], [], [], [], false, new ScanSummary(2, 0, 1));
    }

    internal static RemovalSummary Summary(RemovalPlan plan, bool cancelled) => new(
        [.. plan.Selected.Select(f => new RemovalItemResult(f, cancelled ? RemovalStatus.NotExecuted : RemovalStatus.Quarantined))],
        new RemovalTotals(new Dictionary<RemovalStatus, int>(), 0), new Dictionary<RemovalTarget, RemovalTotals>(), cancelled);

    /// <summary>A pluggable step with a scripted body.</summary>
    internal sealed class TestStep(string id, Func<UninstallStepContext, CancellationToken, Task<StepOutcome>> run) : IUninstallStep
    {
        public string Id { get; } = id;

        public Task<StepOutcome> RunAsync(UninstallStepContext context, CancellationToken ct) => run(context, ct);
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to a context).</summary>
    internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
