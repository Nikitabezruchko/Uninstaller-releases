using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Uninstall;

public sealed partial class UninstallSession
{
    private enum NativeAction
    {
        Proceed,
        Ask,
        Fail,
    }

    /// <summary>FR-7: the outcome table of F-044.</summary>
    private static NativeAction Classify(NativeOutcome outcome) => outcome switch
    {
        NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired or NativeOutcome.AlreadyRemoved => NativeAction.Proceed,
        NativeOutcome.Unconfirmed or NativeOutcome.PendingReboot or NativeOutcome.UserCancelled or NativeOutcome.Error
            or NativeOutcome.WaitStopped => NativeAction.Ask,
        _ => NativeAction.Fail,
    };

    /// <summary>FR-7. Cancelling the step = "stop waiting" (ADR-002 p.4: no process is killed). Questions get only the abort token;
    /// after an abort no question is asked.</summary>
    private async Task<UninstallSummary?> UninstallAsync(CancellationToken abort)
    {
        var ct = BeginStep(_uninstaller, abort);
        var waiting = new Relay<UninstallerProgress>(p => Emit(new UninstallerWaiting(p.Elapsed, p.HasWindow, p.ByHand)));
        NativeResult result;
        if (ct.IsCancellationRequested)
        {
            // F-076 R1-1: a stop / abort that came before the uninstaller started never starts it.
            return await FinishAsync(WorkflowEnd.Cancelled, _uninstaller, StepState.Cancelled, null).ConfigureAwait(false);
        }

        // F-057 FR-5: from before the run a "stop" is remembered, so none is lost between the end of the uninstaller and a removal
        // without a selection.
        var follows = CanFollowRefusal();
        lock (_gate)
        {
            _holdStop = follows;
        }

        try
        {
            result = await _method!.RunAsync(Program, waiting, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _uninstaller, StepState.Cancelled, null).ConfigureAwait(false);
        }

        // F-057 FR-7: a refusal takes the place of the question, once (a later "check again" never comes back here).
        var refusal = follows && !abort.IsCancellationRequested && UninstallRefusal.IsRefusal(result);

        // From here on the step cannot be cancelled: "stop waiting" is over.
        lock (_gate)
        {
            _stepCts = null;
        }

        _native = result;
        if (!refusal)
        {
            ReleaseStop(); // the ordinary way: a question or the list, nothing is removed by itself
        }
        else
        {
            if (ct.IsCancellationRequested || StopAsked)
            {
                return await CancelledByStopAsync(_uninstaller).ConfigureAwait(false);
            }

            var (handled, ended) = await AfterRefusalAsync(result, abort).ConfigureAwait(false);
            if (handled)
            {
                return ended;
            }

            ReleaseStop();
        }

        while (true)
        {
            _native = result;
            switch (Classify(result.Outcome))
            {
                case NativeAction.Proceed:
                    EndStep(_uninstaller, StepState.Done);
                    return null;
                case NativeAction.Fail:
                    return await FinishAsync(WorkflowEnd.Failed, _uninstaller, StepState.Failed, result.Outcome.ToString()).ConfigureAwait(false);
            }

            if (abort.IsCancellationRequested)
            {
                return await FinishAsync(WorkflowEnd.Cancelled, _uninstaller, StepState.Cancelled, null).ConfigureAwait(false);
            }

            var answer = await AskConservativeAsync(_request.Interaction, new UninstallerResultQuestion(result), abort).ConfigureAwait(false);
            if (abort.IsCancellationRequested)
            {
                return await FinishAsync(WorkflowEnd.Cancelled, _uninstaller, StepState.Cancelled, null).ConfigureAwait(false);
            }

            switch (answer)
            {
                // F-091 FR-4: while the package manager may still have the package, its folder is not ours to look into.
                case UninstallerResultAnswer.SearchLeftovers when !Program.Data.InstallerType.IsPackage():
                    EndStep(_uninstaller, StepState.Done);
                    return null;
                case UninstallerResultAnswer.RecheckEntry:
                    try
                    {
                        result = await _method.RecheckAsync(result, abort).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (abort.IsCancellationRequested)
                    {
                        return await FinishAsync(WorkflowEnd.Cancelled, _uninstaller, StepState.Cancelled, null).ConfigureAwait(false);
                    }

                    break;
                default:
                    // Conservative (FR-4, US-3): no search for a program that may still be installed.
                    return await FinishAsync(WorkflowEnd.FinishedByUser, _uninstaller, StepState.Done, null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>F-057 FR-2: the guard against the given fresh catalog; null for the ordinary mode and when nothing is refused.</summary>
    private async Task<ForcedRefusal?> ReassessForcedAsync(Programs.CatalogSnapshot fresh, CancellationToken ct)
    {
        if (_refused is not null)
        {
            // F-057 FR-11: the files of the uninstaller may be gone by now - that alone never refuses the list.
            return fresh.Find(Program.Id) is { } current && IsSameAfterRefusal(current, Program) ? null : ForcedRefusal.Stale;
        }

        if (!_request.Forced)
        {
            return null;
        }

        if (_workflow.Forced is not { } guard)
        {
            return ForcedRefusal.Stale; // cannot happen after the preparation; fail-closed anyway
        }

        var assessment = await guard.AssessAsync(Program, fresh, ct).ConfigureAwait(false);

        // F-057 FR-17: the list was built as for a program without an uninstaller; one that is there again changes the program.
        return assessment.Refusal
            ?? (!assessment.UninstallerMissing && _targets!.Primary.Anchors.IsUninstallerUnusable ? ForcedRefusal.Stale : null);
    }

    /// <summary>FR-8, FR-9: S-15 → no search; otherwise a fresh snapshot and a rebuilt index (fail-closed), then the scan.</summary>
    private async Task<UninstallSummary?> ScanAsync(CancellationToken abort)
    {
        if (_isSystem)
        {
            _scanState = ScanState.SkippedSystemComponent;
            SetState(_scanStep, StepState.Skipped);
            return await FinishAsync(WorkflowEnd.Completed, null, null, null).ConfigureAwait(false);
        }

        var ct = BeginStep(_scanStep, abort);
        var targets = _targets!;
        Programs.CatalogSnapshot fresh;
        Anchors.ForeignInstallIndex index;
        string code = "CatalogRefreshFailed";
        try
        {
            // F-076: the batch has just refreshed the catalog to decide whose leftovers are searched.
            fresh = _request.Leftovers is null ? await _workflow.Catalog.RefreshAsync(ct).ConfigureAwait(false) : WithKept(_request.Snapshot);
            if (await ReassessForcedAsync(fresh, ct).ConfigureAwait(false) is { } refusal)
            {
                // F-057 FR-2: the plugins ran, but the program or its owner changed since: nothing is scanned.
                _scanState = ScanState.NotRun;
                return await RefusedAsync(refusal, _scanStep).ConfigureAwait(false);
            }

            code = "IndexBuildFailed";
            // The targets are excluded by ProgramId and related programs even if their entry is still listed (AC-7).
            index = await _workflow.Anchors.BuildIndexAsync(fresh, targets, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _scanState = ScanState.Cancelled;
            return await FinishAsync(WorkflowEnd.Cancelled, _scanStep, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: no fresh index before the scan ({Code}).", Id, code);
            _scanState = ScanState.Failed;
            return await FinishAsync(WorkflowEnd.Failed, _scanStep, StepState.Failed, code).ConfigureAwait(false);
        }

        ScanResult result;
        try
        {
            var progress = new Relay<ScanProgress>(p => Emit(new ScanProgressed(p)));
            result = await _workflow.Scanner.ScanAsync(new ScanRequest(targets, index, fresh), progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _scanState = ScanState.Cancelled;
            return await FinishAsync(WorkflowEnd.Cancelled, _scanStep, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: the scan failed.", Id);
            _scanState = ScanState.Failed;
            return await FinishAsync(WorkflowEnd.Failed, _scanStep, StepState.Failed, "ScanFailed").ConfigureAwait(false);
        }

        switch (result.Status)
        {
            case ScanStatus.Cancelled:
                _scanState = ScanState.Cancelled;
                return await FinishAsync(WorkflowEnd.Cancelled, _scanStep, StepState.Cancelled, null).ConfigureAwait(false);
            case ScanStatus.NotRunSystemComponent:
                _scanState = ScanState.SkippedSystemComponent;
                return await FinishAsync(WorkflowEnd.Completed, _scanStep, StepState.Skipped, null).ConfigureAwait(false);
        }

        _scanState = result.Status == ScanStatus.Incomplete ? ScanState.Incomplete : ScanState.Completed;
        _unchecked = result.UncheckedGroups.IsDefault ? [] : result.UncheckedGroups;
        var scan = new WorkflowScan(result);
        try
        {
            RecordFoundContent(scan, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _scanState = ScanState.Cancelled;
            return await FinishAsync(WorkflowEnd.Cancelled, _scanStep, StepState.Cancelled, null).ConfigureAwait(false);
        }

        EndStep(_scanStep, StepState.Done);
        if (_refused is not null)
        {
            var (list, ended) = await RemoveRefusedAsync(scan, index, abort).ConfigureAwait(false);
            if (ended is not null)
            {
                return ended;
            }

            scan = list!;
        }

        SetState(_selection, StepState.Running);
        lock (_gate)
        {
            _scan = scan;
            _phase = Phase.AwaitingSelection;
        }

        return null;
    }

    /// <summary>F-076 FR-6: a program of the batch that is not confirmed as removed is still foreign, even if its entry has disappeared.</summary>
    private Programs.CatalogSnapshot WithKept(Programs.CatalogSnapshot snapshot)
    {
        var missing = _request.KeepAsForeign.Where(p => snapshot.Find(p.Id) is null && _targets!.Find(p.Id) is null).ToList();
        return missing.Count == 0
            ? snapshot
            : snapshot with { Programs = [.. snapshot.Programs.Concat(missing).OrderBy(p => p.Id.Value, StringComparer.Ordinal)] };
    }

    /// <summary>P-77, file quarantine off: the composition of everything that can be chosen, recorded BEFORE the user sees the list.
    /// What appears later is not erased. Any failure = no record = the files stay in quarantine.</summary>
    private void RecordFoundContent(WorkflowScan scan, CancellationToken ct)
    {
        try
        {
            if (_workflow.Settings?.Current.UseFileQuarantine == false && _workflow.Files is { } files)
            {
                _scanIdentities = PermanentDeleteGate.CaptureIdentities([.. scan.All], files, ct.ThrowIfCancellationRequested);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Uninstall workflow {Id}: the found content cannot be recorded; its files stay in quarantine.", Id);
        }
    }
}
