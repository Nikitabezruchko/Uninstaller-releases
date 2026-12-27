using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Uninstall;
using static Uninstaller.Core.Tests.Uninstall.WorkflowFixture;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-057: removal without the uninstaller = the scenario of F-054 without the native run. Fakes only (S-17): nothing touches a system.</summary>
public sealed class ForcedUninstallTests
{
    private readonly WorkflowFixture _f = new();

    private static CatalogSnapshot Catalog(long version, InstalledProgram program) =>
        new(version, [program], ImmutableDictionary<string, SourceStatus>.Empty);

    private JournalEntry Last(JournalActionKind kind) => _f.Journal.Entries.Last(e => e.Kind == kind);

    [Fact]
    public async Task AC1_ForcedRun_PreparesAndSearches_WithoutAnyCallOfTheNativeMethodOrQuestion()
    {
        _f.Plugins.Add(new TestStep("restore-point", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));

        var (session, result) = await _f.RunAsync(forced: true);

        Assert.NotNull(result.Scan);
        Assert.Equal(["Refresh", "Capture", "BuildIndex", "Step", "Refresh", "BuildIndex", "Scan"], _f.Calls);
        await _f.Method.DidNotReceive().IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>());
        await _f.Method.DidNotReceive().RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>());
        await _f.Interaction.DidNotReceive().AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.Contains(("uninstaller", StepState.Skipped), _f.Transitions);
        Assert.DoesNotContain(("uninstaller", StepState.Running), _f.Transitions);
        Assert.Equal("forced", Last(JournalActionKind.WorkflowStarted).Data["mode"]);
        Assert.Equal("skipped", Last(JournalActionKind.WorkflowStarted).Data["uninstaller"]);
        await session.DeclineAsync();
    }

    [Fact]
    public async Task AC1_NoNativeMethodAtAll_DoesNotPreventTheForcedPreparation()
    {
        _f.Method.IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(false);

        var (session, result) = await _f.RunAsync(forced: true);

        Assert.NotNull(result.Scan);
        Assert.Null(result.Finished);
        await session.DeclineAsync();
    }

    [Fact]
    public async Task AC1_TheOrdinaryRunWithoutAMethodStillEndsWithUninstallerNotFound()
    {
        _f.Method.IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(false);

        var (_, result) = await _f.RunAsync();

        Assert.Equal(WorkflowEnd.UninstallerNotFound, result.Finished!.End);
        Assert.False(result.Finished.Forced);
    }

    [Fact]
    public async Task AC3_SystemComponent_IsRefusedBeforeAnyChangeOrScan()
    {
        var system = _f.Program with { Traits = ProgramTraits.NoLeftoverSearch };
        _f.Fresh = Catalog(2, system);
        _f.Plugins.Add(new TestStep("restore-point", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));
        var session = _f.Create().TryStart(_f.Request(system, forced: true))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal("Forced.Protected", result.Finished!.Code);
        Assert.Equal(WorkflowEnd.Failed, result.Finished.End);
        Assert.True(result.Finished.Forced);
        Assert.Equal(["Refresh"], _f.Calls); // no anchors, no restore point, no scan
        Assert.Equal("forced", Last(JournalActionKind.WorkflowFinished).Data["mode"]);
    }

    [Fact]
    public async Task AC3_TemporarilyUnavailableStorePackage_IsRefused()
    {
        var store = _f.Program with { Data = _f.Program.Data with { InstallerType = InstallerType.Store, PackageFamilyName = "Zeph_abc", PackageFullName = "Zeph_1_x64__abc" } };
        _f.Fresh = Catalog(2, store);
        _f.Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(new UninstallerCheck(null, NativeReason.PackageUnavailable));
        var session = _f.Create().TryStart(_f.Request(store, forced: true))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal("Forced.StoreUnavailable", result.Finished!.Code);
        Assert.Equal(["Refresh"], _f.Calls);
    }

    [Fact]
    public async Task AC3_TargetWithNothingToSearchBy_IsRefusedBeforeTheChangingSteps()
    {
        _f.Anchored = false;
        _f.Plugins.Add(new TestStep("restore-point", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));

        var (_, result) = await _f.RunAsync(forced: true);

        Assert.Equal("Forced.NotIdentifiable", result.Finished!.Code);
        Assert.Equal(["Refresh", "Capture"], _f.Calls);
    }

    [Fact]
    public async Task AC3_TheOwnerChangesBetweenTheChoiceAndTheExecution_NothingIsExecuted()
    {
        var (session, scan) = await _f.RunAsync(forced: true);
        Assert.NotNull(scan.Scan);
        // Between the selection and the execution the entry was replaced by another one (other keys): not the program the user chose.
        _f.Fresh = Catalog(3, _f.Program with { Data = _f.Program.Data with { ProductCode = "{22222222-2222-2222-2222-222222222222}" } });

        var result = await session.ExecuteAsync(scan.Scan!.DefaultSelection, Ct);

        Assert.Equal("Forced.Stale", result.Summary!.Code);
        Assert.Equal(WorkflowEnd.Failed, result.Summary.End);
        await _f.Executor.DidNotReceive().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AC3_ForcedRequestWithoutTheGuard_IsRefused()
    {
        var workflow = new UninstallWorkflow([_f.Method], [], _f.Anchors, _f.Catalog, _f.Scanner, _f.Executor, _f.Journal, TimeProvider.System,
            new Uninstaller.Testing.ListLogger<UninstallWorkflow>());
        var session = workflow.TryStart(_f.Request(forced: true))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal("ForcedUnavailable", result.Finished!.Code);
        Assert.Empty(_f.Calls);
    }

    [Fact]
    public async Task AC4_OnlyTheSelectedSafeFinding_GoesToQuarantine_ConflictAndLowAreNotSelected_NoFalseUninstallerSuccess()
    {
        var (session, scan) = await _f.RunAsync(forced: true);
        var all = scan.Scan!.All;
        var selection = scan.Scan.DefaultSelection;

        var high = all.Single(f => f.IsSelectable && f.IsSelectedByDefault);
        Assert.Equal(selection, [scan.Scan.IdOf(high)]);                    // Low is off by default
        Assert.Contains(all, f => f.IsSelectable && !f.IsSelectedByDefault); // Low exists, is selectable, is not selected
        var conflict = all.Single(f => !f.IsSelectable);
        var refused = await session.ExecuteAsync(new HashSet<FindingId> { scan.Scan.IdOf(conflict) }, Ct);
        Assert.Equal(ExecuteRejection.NotSelectable, refused.Rejection);
        await _f.Executor.DidNotReceive().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>());

        var done = await session.ExecuteAsync(selection, Ct);

        var summary = done.Summary!;
        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.True(summary.Forced);
        Assert.Null(summary.Native); // no uninstaller outcome is invented
        Assert.False(summary.RebootRequired);
        var plan = (RemovalPlan)_f.Executor.ReceivedCalls().Single().GetArguments()[0]!;
        Assert.Equal(QuarantineMode.Quarantine, plan.Mode);
        Assert.Equal([high], plan.Selected);
        Assert.Equal(["Refresh", "Capture", "BuildIndex", "Refresh", "BuildIndex", "Scan", "Refresh", "BuildIndex", "Execute"], _f.Calls); // S-14: a fresh index before the executor
        Assert.All(_f.Journal.Entries, e => Assert.True(e.Kind is JournalActionKind.WorkflowStarted or JournalActionKind.WorkflowFinished));
        var end = Last(JournalActionKind.WorkflowFinished);
        Assert.Equal(("forced", "skipped"), (end.Data["mode"], end.Data["uninstaller"]));
    }

    [Fact]
    public async Task AC4_DecliningTheSelection_ExecutesNothing_AndIsMarkedForced()
    {
        var (session, _) = await _f.RunAsync(forced: true);

        var summary = await session.DeclineAsync();

        Assert.Equal(WorkflowEnd.Completed, summary!.End);
        Assert.True(summary.Forced);
        Assert.Null(summary.Removal);
        await _f.Executor.DidNotReceive().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task Guard_NativeAvailability_IsReportedForTheWarning(bool found, bool expected)
    {
        _f.Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>())
            .Returns(found ? new UninstallerCheck(@"C:\x\u.exe", null) : new UninstallerCheck(null, NativeReason.MissingFile));

        var assessment = await new ForcedUninstallGuard(_f.Check).AssessAsync(_f.Program, _f.Snapshot, Ct);

        Assert.Null(assessment.Refusal);
        Assert.Equal(expected, assessment.NativeAvailable);
    }

    /// <summary>Unknown is not "absent": a read error, a contradictory entry, a source nobody answers for.</summary>
    [Theory]
    [InlineData(NativeReason.CheckError)]
    [InlineData(NativeReason.UnknownRegistration)]
    [InlineData(NativeReason.UnsupportedSource)]
    [InlineData(NativeReason.VerificationFailed)]
    public async Task Guard_UnclearAnswer_IsRefused(NativeReason reason)
    {
        _f.Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(new UninstallerCheck(null, reason));

        Assert.Equal(new ForcedAssessment(ForcedRefusal.Unclear, false), await new ForcedUninstallGuard(_f.Check).AssessAsync(_f.Program, _f.Snapshot, Ct));
    }

    [Fact]
    public async Task Guard_FailingCheck_OrAMissingFileOnAnUnreadableDrive_IsRefused()
    {
        _f.Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(new UninstallerCheck(null, NativeReason.MissingFile));
        var unplugged = _f.Program with { PathState = InstallPathState.NotVerified };
        var guard = new ForcedUninstallGuard(_f.Check);
        Assert.Equal(ForcedRefusal.Unclear, (await guard.AssessAsync(unplugged, Catalog(2, unplugged), Ct)).Refusal);

        _f.Check.CheckAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(Task.FromException<UninstallerCheck>(new TimeoutException()));
        Assert.Equal(ForcedRefusal.Unclear, (await guard.AssessAsync(_f.Program, _f.Snapshot, Ct)).Refusal);
    }
}
