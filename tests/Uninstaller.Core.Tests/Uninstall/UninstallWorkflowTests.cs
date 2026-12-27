using System.Diagnostics;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NSubstitute.Extensions;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using static Uninstaller.Core.Tests.Uninstall.WorkflowFixture;

namespace Uninstaller.Core.Tests.Uninstall;

public sealed class UninstallWorkflowTests
{
    private readonly WorkflowFixture _f = new();

    private static string[] PhaseOneCalls(params string[] steps) =>
        ["IsAvailable", "Capture", "BuildIndex", .. steps, "Run", "Refresh", "BuildIndex", "Scan"];

    [Fact]
    public async Task AC01_PhaseOneOrder_AnchorsBeforeAnyChangingStep_TargetsFrozen()
    {
        _f.Plugins.Add(new TestStep("restore-point", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));
        var (_, result) = await _f.RunAsync();

        Assert.NotNull(result.Scan);
        Assert.Null(result.Finished);
        Assert.Equal(PhaseOneCalls("Step"), _f.Calls);
        await _f.Scanner.Received(1).ScanAsync(
            Arg.Is<ScanRequest>(r => ReferenceEquals(r.Targets, _f.Targets) && ReferenceEquals(r.Index!.Targets, _f.Targets) && r.Catalog == _f.Fresh),
            Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>());
        await _f.Anchors.Received(1).BuildIndexAsync(_f.Snapshot, _f.Targets!, Arg.Any<CancellationToken>());
        await _f.Anchors.Received(1).BuildIndexAsync(_f.Fresh, _f.Targets!, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(NativeOutcome.Removed, false)]
    [InlineData(NativeOutcome.RemovedRebootRequired, true)]
    [InlineData(NativeOutcome.AlreadyRemoved, false)]
    public async Task AC03_04_12_ConfirmedOutcome_SearchesWithoutQuestion(NativeOutcome outcome, bool reboot)
    {
        _f.RunOutcome = outcome;
        var (session, result) = await _f.RunAsync();

        Assert.NotNull(result.Scan);
        Assert.Equal(0, _f.Count("Ask"));
        var summary = await session.DeclineAsync();
        Assert.Equal(reboot, summary!.RebootRequired);
        Assert.Equal(outcome, summary.Native!.Outcome);
        Assert.Equal(ScanState.Completed, summary.Scan);
    }

    [Theory]
    [InlineData(NativeOutcome.Unconfirmed, false)]
    [InlineData(NativeOutcome.PendingReboot, false)]
    [InlineData(NativeOutcome.UserCancelled, false)]
    [InlineData(NativeOutcome.Error, false)]
    [InlineData(NativeOutcome.WaitStopped, false)]
    [InlineData(NativeOutcome.Unconfirmed, true)]
    [InlineData(NativeOutcome.WaitStopped, true)]
    public async Task AC05_08_09_DoubtfulOutcome_AsksAndFinishOrClosedQuestionEndsWithoutSearch(NativeOutcome outcome, bool closed)
    {
        _f.RunOutcome = outcome;
        if (closed)
        {
            _f.Interaction.Configure().AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new OperationCanceledException());
        }

        var (_, result) = await _f.RunAsync();

        await _f.Interaction.Received(1).AskAsync(
            Arg.Is<UninstallQuestion<UninstallerResultAnswer>>(q => q is UninstallerResultQuestion && ((UninstallerResultQuestion)q).Result.Outcome == outcome
                && q.Conservative == UninstallerResultAnswer.Finish),
            Arg.Any<CancellationToken>());
        var summary = result.Finished!;
        Assert.Equal(WorkflowEnd.FinishedByUser, summary.End);
        Assert.Equal(WorkflowStep.UninstallerId, summary.EndStep!.Id);
        Assert.Equal(0, _f.Count("Scan"));
        Assert.Equal(0, _f.Count("Refresh"));
        Assert.Equal(ScanState.NotRun, summary.Scan);
        Assert.Equal(outcome == NativeOutcome.PendingReboot, summary.RebootRequired);
        var end = _f.Journal.Entries[^1];
        Assert.Equal(JournalActionKind.WorkflowFinished, end.Kind);
        Assert.Equal("FinishedByUser", end.Data["end"]);
        Assert.Equal(WorkflowStep.UninstallerId, end.Data["step"]);
        Assert.Equal(JournalResult.Cancelled, end.Result);
    }

    [Fact]
    public async Task AC06_RecheckEntry_GoneSearchesWithoutRestart_PresentAsksAgain()
    {
        _f.RunOutcome = NativeOutcome.Unconfirmed;
        _f.Answers.Enqueue(UninstallerResultAnswer.RecheckEntry);
        _f.Answers.Enqueue(UninstallerResultAnswer.RecheckEntry);
        _f.RecheckOutcomes.Enqueue(NativeOutcome.Unconfirmed);
        _f.RecheckOutcomes.Enqueue(NativeOutcome.Removed);

        var (session, result) = await _f.RunAsync();

        Assert.NotNull(result.Scan);
        Assert.Equal(1, _f.Count("Run"));
        Assert.Equal(2, _f.Count("Ask"));
        Assert.Equal(2, _f.Count("Recheck"));
        Assert.Equal(NativeOutcome.Removed, (await session.DeclineAsync())!.Native!.Outcome);
    }

    [Fact]
    public async Task AC07_SearchLeftoversAfterError_SearchesAndKeepsUninstallerOutcome()
    {
        _f.RunOutcome = NativeOutcome.Error;
        _f.Answers.Enqueue(UninstallerResultAnswer.SearchLeftovers);
        var (session, result) = await _f.RunAsync();

        Assert.NotNull(result.Scan);
        Assert.Equal(["IsAvailable", "Capture", "BuildIndex", "Run", "Ask", "Refresh", "BuildIndex", "Scan"], _f.Calls);
        var summary = (await session.DeclineAsync())!;
        Assert.Equal(1603, summary.Native!.ExitCode);
        Assert.Equal(StepState.Done, summary.Steps.Single(s => s.Step.Id == WorkflowStep.UninstallerId).State);
    }

    [Fact]
    public async Task AC10_NoUninstallMethod_NothingElseRuns()
    {
        _f.Plugins.Add(new TestStep("processes", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));
        _f.Method.Configure().IsAvailableAsync(Arg.Any<InstalledProgram>(), Arg.Any<CancellationToken>()).Returns(false);

        var (_, result) = await _f.RunAsync();

        Assert.Equal(WorkflowEnd.UninstallerNotFound, result.Finished!.End);
        Assert.Equal(WorkflowStep.PrepareId, result.Finished.EndStep!.Id);
        Assert.Empty(_f.Calls);
        await _f.Method.DidNotReceiveWithAnyArgs().RunAsync(default!, default, Ct);
        Assert.All(result.Finished.Steps.Skip(1), s => Assert.Equal(StepState.Skipped, s.State));
    }

    [Theory]
    [InlineData(NativeOutcome.StartFailed)]
    [InlineData(NativeOutcome.NotFound)]
    [InlineData(NativeOutcome.Busy)]
    public async Task AC11_StartFailedOrNotFound_EndsWithoutSearchWithSystemCode(NativeOutcome outcome)
    {
        _f.RunOutcome = outcome;
        var (_, result) = await _f.RunAsync();

        var summary = result.Finished!;
        Assert.Equal(WorkflowEnd.Failed, summary.End);
        Assert.Equal(outcome.ToString(), summary.Code);
        Assert.Equal(outcome == NativeOutcome.StartFailed ? 193 : null, summary.Native!.SystemError);
        Assert.Equal(StepState.Failed, summary.Steps.Single(s => s.Step.Id == WorkflowStep.UninstallerId).State);
        Assert.Equal(0, _f.Count("Scan"));
        Assert.Equal(0, _f.Count("Ask"));
    }

    [Fact]
    public async Task AC13_SystemComponent_UninstallerRunsButNoSearch()
    {
        _f.Traits = ProgramTraits.System | ProgramTraits.NoLeftoverSearch;
        var (_, result) = await _f.RunAsync();

        Assert.Equal(["IsAvailable", "Capture", "BuildIndex", "Run"], _f.Calls);
        Assert.Equal(WorkflowEnd.Completed, result.Finished!.End);
        Assert.Equal(ScanState.SkippedSystemComponent, result.Finished.Scan);
        Assert.Null(result.Finished.Removal);
    }

    [Fact]
    public async Task AC14_SecondStepStops_FirstRanUninstallerDidNot_StepsKnownBeforeStart()
    {
        _f.Plugins.Add(new TestStep("restore-point", (_, _) => Task.FromResult(_f.Log("First", StepOutcome.Continue))));
        _f.Plugins.Add(new TestStep("processes", (_, _) => Task.FromResult(_f.Log("Second", StepOutcome.Stop("ProcessesRunning")))));
        var session = _f.Start();

        Assert.Equal(["prepare", "restore-point", "processes", "uninstaller", "scan", "selection", "removal"], session.Steps.Select(s => s.Id));
        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(["IsAvailable", "Capture", "BuildIndex", "First", "Second"], _f.Calls);
        Assert.Equal(WorkflowEnd.StoppedByStep, result.Finished!.End);
        Assert.Equal("processes", result.Finished.EndStep!.Id);
        Assert.Equal("ProcessesRunning", result.Finished.Code);
        Assert.Equal([StepState.Done, StepState.Done, StepState.Cancelled, StepState.Skipped], result.Finished.Steps.Take(4).Select(s => s.State));
    }

    [Theory]
    [InlineData(YesNo.Yes, true)]
    [InlineData(YesNo.No, false)]
    public async Task AC15_StepQuestion_AskedBeforeUninstaller_AnswerDecides(YesNo answer, bool proceeds)
    {
        var interaction = _f.Interaction;
        interaction.AskAsync(Arg.Any<UninstallQuestion<YesNo>>(), Arg.Any<CancellationToken>()).Returns(_ => _f.Log("StepAsk", answer));
        _f.Plugins.Add(new TestStep("restore-point", async (context, ct) =>
            await context.AskAsync(new YesNoQuestion(), ct) == YesNo.Yes ? StepOutcome.Continue : StepOutcome.Stop("Declined")));

        var (_, result) = await _f.RunAsync();

        Assert.Equal(proceeds ? PhaseOneCalls("StepAsk") : ["IsAvailable", "Capture", "BuildIndex", "StepAsk"], _f.Calls);
        Assert.Equal(proceeds, result.Scan is not null);
    }

    [Fact]
    public async Task AC15_StepQuestionClosed_IsConservative()
    {
        _f.Interaction.Configure().AskAsync(Arg.Any<UninstallQuestion<YesNo>>(), Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException());
        YesNo? seen = null;
        _f.Plugins.Add(new TestStep("restore-point", async (context, ct) =>
        {
            seen = await context.AskAsync(new YesNoQuestion(), ct);
            return StepOutcome.Skipped;
        }));

        var (_, result) = await _f.RunAsync();

        Assert.Equal(YesNo.No, seen);
        Assert.NotNull(result.Scan);
    }

    [Fact]
    public async Task AC16_CaptureThrows_PrepareFailed_NothingChangingRuns()
    {
        _f.Plugins.Add(new TestStep("processes", (_, _) => Task.FromResult(_f.Log("Step", StepOutcome.Continue))));
        _f.Anchors.Configure().CaptureTargetsAsync(default!, default!, default!, Ct).ReturnsForAnyArgs<RemovalTargets>(_ => throw new InvalidOperationException("x"));

        var (_, result) = await _f.RunAsync();

        Assert.Equal(WorkflowEnd.Failed, result.Finished!.End);
        Assert.Equal("PrepareFailed", result.Finished.Code);
        Assert.Equal(WorkflowStep.PrepareId, result.Finished.EndStep!.Id);
        Assert.Equal(["IsAvailable"], _f.Calls);
        await _f.Method.DidNotReceiveWithAnyArgs().RunAsync(default!, default, Ct);
        await _f.Executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default, null, Ct);
    }

    [Fact]
    public async Task AC17_CancelWhileWaitingForUninstaller_AsksTheQuestion()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.Method.Configure().RunAsync(Arg.Any<InstalledProgram>(), Arg.Any<IProgress<UninstallerProgress>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith(_ => { }, TaskScheduler.Default);
            return _f.Native(NativeOutcome.WaitStopped);
        });
        var session = _f.Start();
        var phase = session.RunUntilScanAsync(Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        session.CancelCurrentStep();
        var result = await phase.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(1, _f.Count("Ask"));
        Assert.Equal(WorkflowEnd.FinishedByUser, result.Finished!.End);
        Assert.Equal(NativeOutcome.WaitStopped, result.Finished.Native!.Outcome);
    }

    [Fact]
    public async Task AC18_CancelDuringScan_ScanCancelled_PhaseTwoRefused()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.Scanner.Configure().ScanAsync(Arg.Any<ScanRequest>(), Arg.Any<IProgress<ScanProgress>?>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith(_ => { }, TaskScheduler.Default);
            return new ScanResult(ScanStatus.Cancelled, [], [], [], [], false, ScanSummary.Empty);
        });
        var session = _f.Start();
        var phase = session.RunUntilScanAsync(Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        session.CancelCurrentStep();
        var result = await phase.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        Assert.Equal(WorkflowEnd.Cancelled, result.Finished!.End);
        Assert.Equal(WorkflowStep.ScanId, result.Finished.EndStep!.Id);
        Assert.Equal(ScanState.Cancelled, result.Finished.Scan);
        var execute = await session.ExecuteAsync(new HashSet<FindingId> { new(0) }, Ct);
        Assert.Equal(ExecuteRejection.NotAwaitingSelection, execute.Rejection);
        await _f.Executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default, null, Ct);
    }

    [Fact]
    public async Task AC19_ScanThrows_ScanFailed_NoExecutor()
    {
        _f.Scanner.Configure().ScanAsync(default!, default, Ct).ReturnsForAnyArgs<ScanResult>(_ => throw new InvalidOperationException("boom"));

        var (session, result) = await _f.RunAsync();

        Assert.Equal(WorkflowEnd.Failed, result.Finished!.End);
        Assert.Equal("ScanFailed", result.Finished.Code);
        Assert.Equal(ScanState.Failed, result.Finished.Scan);
        Assert.Equal(ExecuteRejection.NotAwaitingSelection, (await session.ExecuteAsync(new HashSet<FindingId>(), Ct)).Rejection);
        await _f.Executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default, null, Ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FR08_NoFreshIndexBeforeScan_FailsClosed(bool refreshFails)
    {
        var session = _f.Start();
        if (refreshFails)
        {
            _f.Catalog.Configure().RefreshAsync(Ct).ReturnsForAnyArgs<CatalogSnapshot>(_ => throw new CatalogRefreshException("x"));
        }
        else
        {
            _f.Anchors.Configure().BuildIndexAsync(_f.Fresh, Arg.Any<RemovalTargets>(), Arg.Any<CancellationToken>())
                .Returns<ForeignInstallIndex>(_ => throw new InvalidOperationException("x"));
        }

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(refreshFails ? "CatalogRefreshFailed" : "IndexBuildFailed", result.Finished!.Code);
        Assert.Equal(WorkflowStep.ScanId, result.Finished.EndStep!.Id);
        await _f.Scanner.DidNotReceiveWithAnyArgs().ScanAsync(default!, default, Ct);
    }

    [Fact]
    public async Task AC20_DefaultSelection_ExecutorGetsExactlyThoseWithOwnersInQuarantineMode()
    {
        var (session, result) = await _f.RunAsync();
        var scan = result.Scan!;
        var high = Assert.Single(scan.DefaultSelection);
        Assert.Equal(0, high.Value);
        Assert.Equal(3, scan.All.Count);

        var execute = await session.ExecuteAsync(scan.DefaultSelection, Ct);

        Assert.Null(execute.Rejection);
        Assert.Equal(WorkflowEnd.Completed, execute.Summary!.End);
        Assert.Equal([.. PhaseOneCalls(), "Refresh", "BuildIndex", "Execute"], _f.Calls);
        await _f.Executor.Received(1).ExecuteAsync(
            Arg.Is<RemovalPlan>(p => p.Mode == QuarantineMode.Quarantine && ReferenceEquals(p.Targets, _f.Targets)
                && p.Selected.Length == 1 && ReferenceEquals(p.Selected[0], scan.All[0]) && ReferenceEquals(p.Selected[0].Owner, _f.Targets!.Primary)),
            Arg.Is<ForeignInstallIndex?>(i => i!.CatalogVersion == _f.Fresh.Version && ReferenceEquals(i.Targets, _f.Targets)),
            Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>());
        Assert.NotNull(execute.Summary.Removal);
    }

    [Theory]
    [InlineData(2, ExecuteRejection.NotSelectable)]
    [InlineData(99, ExecuteRejection.UnknownFinding)]
    [InlineData(-1, ExecuteRejection.UnknownFinding)]
    public async Task AC21_InvalidSelection_RefusedWhole_StillAwaiting(int bad, ExecuteRejection expected)
    {
        var (session, result) = await _f.RunAsync();

        var refused = await session.ExecuteAsync(new HashSet<FindingId> { new(0), new(bad) }, Ct);

        Assert.Equal(expected, refused.Rejection);
        Assert.Null(refused.Summary);
        Assert.Equal(0, _f.Count("Execute"));
        Assert.Equal(PhaseOneCalls(), _f.Calls);
        var retry = await session.ExecuteAsync(new HashSet<FindingId> { new(0), new(1) }, Ct);
        Assert.Equal(WorkflowEnd.Completed, retry.Summary!.End);
        Assert.Equal(1, _f.Count("Execute"));
        Assert.Equal(result.Scan!.All.Take(2), retry.Summary.Removal!.Items.Select(i => i.Finding));
    }

    [Fact]
    public async Task AC22_PhaseTwoTwice_SecondRefused()
    {
        var (session, result) = await _f.RunAsync();
        await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct);

        var again = await session.ExecuteAsync(result.Scan.DefaultSelection, Ct);

        Assert.Equal(ExecuteRejection.NotAwaitingSelection, again.Rejection);
        Assert.Null(await session.DeclineAsync());
        Assert.Equal(1, _f.Count("Execute"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AC23_EmptySelectionOrDecline_NothingRemoved(bool decline)
    {
        var (session, _) = await _f.RunAsync();

        var summary = decline ? await session.DeclineAsync() : (await session.ExecuteAsync(new HashSet<FindingId>(), Ct)).Summary;

        Assert.Equal(WorkflowEnd.Completed, summary!.End);
        Assert.Null(summary.Removal);
        Assert.Equal(StepState.Skipped, summary.Steps[^1].State);
        Assert.Equal(StepState.Done, summary.Steps[^2].State);
        Assert.Equal(0, _f.Count("Execute"));
        Assert.Equal(1, _f.Count("Refresh"));
        Assert.Equal(JournalActionKind.WorkflowFinished, _f.Journal.Entries[^1].Kind);
        Assert.Equal("Completed", _f.Journal.Entries[^1].Data["end"]);
    }

    [Fact]
    public async Task AC25_RefreshFailsBeforeRemoval_NoExecutor()
    {
        var (session, result) = await _f.RunAsync();
        _f.Catalog.Configure().RefreshAsync(Ct).ReturnsForAnyArgs<CatalogSnapshot>(_ => throw new CatalogRefreshException("x"));

        var execute = await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct);

        Assert.Equal(WorkflowEnd.Failed, execute.Summary!.End);
        Assert.Equal(WorkflowStep.RemovalId, execute.Summary.EndStep!.Id);
        Assert.Equal("CatalogRefreshFailed", execute.Summary.Code);
        Assert.Null(execute.Summary.Removal);
        await _f.Executor.DidNotReceiveWithAnyArgs().ExecuteAsync(default!, default, null, Ct);
    }

    [Fact]
    public async Task AC26_OneWorkflowAtATime_SecondRefusedWithoutSideEffects_SlotFreedAtEnd()
    {
        var workflow = _f.Create();
        var first = workflow.TryStart(_f.Request())!;
        var other = _f.Program with { Id = new ProgramId("other"), DisplayName = "Other" };

        Assert.True(workflow.IsActive);
        Assert.Null(workflow.TryStart(_f.Request(other)));
        Assert.Empty(_f.Calls);
        Assert.Empty(_f.Journal.Entries);

        var result = await first.RunUntilScanAsync(Ct);
        Assert.Null(workflow.TryStart(_f.Request(other)));
        await first.DeclineAsync();
        Assert.False(workflow.IsActive);
        await _f.Anchors.DidNotReceive().CaptureTargetsAsync(Arg.Any<CatalogSnapshot>(), new ProgramId("other"),
            Arg.Any<IReadOnlyList<ProgramId>>(), Arg.Any<CancellationToken>());

        var unused = workflow.TryStart(_f.Request(other))!;
        await unused.DisposeAsync();
        Assert.False(workflow.IsActive);
        Assert.NotNull(result.Scan);
    }

    [Fact]
    public async Task DisposeWhileAwaitingSelection_Declines()
    {
        var (session, _) = await _f.RunAsync();

        await session.DisposeAsync();

        Assert.False(_f.Workflow!.IsActive);
        Assert.Equal(0, _f.Count("Execute"));
        Assert.Equal("Completed", _f.Journal.Entries[^1].Data["end"]);
        Assert.Equal(ExecuteRejection.NotAwaitingSelection, (await session.ExecuteAsync(new HashSet<FindingId>(), Ct)).Rejection);
    }

    [Fact]
    public async Task DisposalRejectsPublicPhasesWhileStillAwaitingSelection()
    {
        var (session, result) = await _f.RunAsync();
        var cancelling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var hold = new ManualResetEventSlim();
        using var registration = session.LifetimeToken.Register(() =>
        {
            cancelling.TrySetResult();
            hold.Wait(Ct);
        });

        var disposal = session.DisposeAsync().AsTask();
        try
        {
            await cancelling.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.False(disposal.IsCompleted);
            Assert.Null(await session.DeclineAsync());
            Assert.Equal(ExecuteRejection.NotAwaitingSelection, (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Rejection);
            Assert.Null(_f.Workflow!.TryStart(_f.Request()));
        }
        finally
        {
            hold.Set();
            await disposal.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        Assert.False(_f.Workflow.IsActive);
        Assert.Single(_f.Journal.Entries, entry => entry.Kind == JournalActionKind.WorkflowFinished);
    }

    [Fact]
    public async Task DisposalWaitsForActiveRemovalAndRejectsOtherPhases()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.Executor.Configure().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                started.SetResult();
                await hold.Task;
                return Summary(call.Arg<RemovalPlan>(), cancelled: true);
            });
        var (session, result) = await _f.RunAsync();
        var phase = session.ExecuteAsync(result.Scan!.DefaultSelection, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var disposal = session.DisposeAsync().AsTask();
        Assert.False(disposal.IsCompleted);
        Assert.Null(_f.Workflow!.TryStart(_f.Request()));
        Assert.Null(await session.DeclineAsync());
        Assert.Equal(ExecuteRejection.NotAwaitingSelection, (await session.ExecuteAsync(result.Scan.DefaultSelection, Ct)).Rejection);
        hold.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(phase.IsCompletedSuccessfully);
        Assert.False(_f.Workflow.IsActive);
    }

    [Fact]
    public async Task AC29_CancelDuringRemoval_PartialResultCancelledOnRemoval()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _f.Executor.Configure().ExecuteAsync(Arg.Any<RemovalPlan>(), Arg.Any<ForeignInstallIndex?>(), Arg.Any<IProgress<RemovalProgress>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                started.SetResult();
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith(_ => { }, TaskScheduler.Default);
                return Summary(call.Arg<RemovalPlan>(), cancelled: true);
            });
        var (session, result) = await _f.RunAsync();
        var phase = session.ExecuteAsync(result.Scan!.DefaultSelection, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);

        session.CancelCurrentStep();
        var summary = (await phase.WaitAsync(TimeSpan.FromSeconds(5), Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Cancelled, summary.End);
        Assert.Equal(WorkflowStep.RemovalId, summary.EndStep!.Id);
        Assert.True(summary.Removal!.Cancelled);
        Assert.Equal(StepState.Cancelled, summary.Steps[^1].State);
    }

    [Fact]
    public async Task AC30_TransitionsInOrder_NoStepLeftRunning()
    {
        var (session, result) = await _f.RunAsync();
        await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct);

        Assert.Equal(
            [("prepare", StepState.Running), ("prepare", StepState.Done), ("uninstaller", StepState.Running), ("uninstaller", StepState.Done),
             ("scan", StepState.Running), ("scan", StepState.Done), ("selection", StepState.Running), ("selection", StepState.Done),
             ("removal", StepState.Running), ("removal", StepState.Done)],
            _f.Transitions);

        var finish = new WorkflowFixture { RunOutcome = NativeOutcome.Unconfirmed };
        var (_, ended) = await finish.RunAsync();
        Assert.Equal(
            [("prepare", StepState.Running), ("prepare", StepState.Done), ("uninstaller", StepState.Running), ("uninstaller", StepState.Done),
             ("scan", StepState.Skipped), ("selection", StepState.Skipped), ("removal", StepState.Skipped)],
            finish.Transitions);
        Assert.DoesNotContain(ended.Finished!.Steps, s => s.State is StepState.Running or StepState.Pending);
    }

    [Fact]
    public async Task FR17_ExecutorThrows_FailedOnRemoval()
    {
        _f.Executor.Configure().ExecuteAsync(default!, default, null, Ct).ReturnsForAnyArgs<RemovalSummary>(_ => throw new InvalidOperationException("boom"));
        var (session, result) = await _f.RunAsync();

        var summary = (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Failed, summary.End);
        Assert.Equal("Unexpected", summary.Code);
        Assert.Equal(WorkflowStep.RemovalId, summary.EndStep!.Id);
        Assert.False(_f.Workflow!.IsActive);
    }

    [Fact]
    public async Task FR16_JournalUnavailableAtStart_NothingRuns()
    {
        _f.Journal.Fail = true;

        var (_, result) = await _f.RunAsync();

        Assert.Equal(WorkflowEnd.Failed, result.Finished!.End);
        Assert.Equal("JournalUnavailable", result.Finished.Code);
        Assert.Empty(_f.Calls);
    }

    [Fact]
    public async Task FR16_StartAndEndJournaled()
    {
        var (session, _) = await _f.RunAsync();
        await session.DeclineAsync();

        var entries = _f.Journal.Entries;
        Assert.Equal([JournalActionKind.WorkflowStarted, JournalActionKind.WorkflowFinished], entries.Select(e => e.Kind));
        Assert.Equal("full", entries[0].Data["mode"]);
        Assert.Equal(session.Id, entries[0].OperationId);
        Assert.Equal(session.Id, entries[1].OperationId);
        Assert.Equal(new JournalProgram("Zephyr", "1.0", "Vendor"), entries[0].Program);
    }

    [Theory]
    [InlineData("scan")]
    [InlineData("dup")]
    [InlineData(" ")]
    public void PluginIds_MustBeUniqueAndNotReserved(string id)
    {
        _f.Plugins.Add(new TestStep("dup", (_, _) => Task.FromResult(StepOutcome.Continue)));
        _f.Plugins.Add(new TestStep(id, (_, _) => Task.FromResult(StepOutcome.Continue)));

        Assert.Throws<ArgumentException>(() => _f.Create());
    }

    [Fact]
    public async Task RunUntilScan_OnlyOnce()
    {
        var (session, _) = await _f.RunAsync();

        Assert.Throws<InvalidOperationException>(() => { _ = session.RunUntilScanAsync(Ct); });
    }

    public enum YesNo
    {
        No = 0,
        Yes,
    }

    private sealed record YesNoQuestion() : UninstallQuestion<YesNo>(YesNo.No);
}

[Collection(PerformanceCollection.Name)]
public sealed class UninstallWorkflowPerformanceTests
{
    [Fact]
    public async Task NFR3_OverheadOfBothPhases_Within200Ms()
    {
        var warmup = new WorkflowFixture();
        var (warm, warmResult) = await warmup.RunAsync();
        await warm.ExecuteAsync(warmResult.Scan!.DefaultSelection, Ct);

        var f = new WorkflowFixture();
        var clock = Stopwatch.StartNew();
        var (session, result) = await f.RunAsync();
        var summary = (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Summary!;
        clock.Stop();

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.True(clock.ElapsedMilliseconds <= 200, $"{clock.ElapsedMilliseconds} ms");
    }
}
