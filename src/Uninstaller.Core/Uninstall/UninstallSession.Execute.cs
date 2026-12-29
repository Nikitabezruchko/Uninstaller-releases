using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;

namespace Uninstaller.Core.Uninstall;

public sealed partial class UninstallSession
{
    /// <summary>Phase 2 (FR-12..FR-14): an empty selection removes nothing; otherwise a fresh index (S-14) and F-049 in quarantine
    /// mode (S-12). Cancelling the step stops the executor between items.</summary>
    private async Task<ExecuteResult> PhaseTwoAsync(ImmutableArray<Finding> selected, CancellationToken abort)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(abort, LifetimeToken);
        try
        {
            if (selected.IsEmpty)
            {
                return new ExecuteResult(await DeclineCoreAsync().ConfigureAwait(false), null);
            }

            return new ExecuteResult(await RemoveAsync(selected, phase.Token).ConfigureAwait(false), null);
        }
        catch (Exception ex)
        {
            return new ExecuteResult(await FailUnexpectedAsync(ex).ConfigureAwait(false), null);
        }
    }

    /// <summary>P-77: the only source of a permanent deletion is the switched-off file quarantine - the setting is the consent of the
    /// user, nothing is asked. Every other way out is quarantine.</summary>
    private PermanentDeleteConsent? ConsentForErasing(ImmutableArray<Finding> selected, CancellationToken ct)
    {
        // F-093: whose a lost folder is, is only a guess: it must stay restorable whatever the settings say.
        if (_request.IsLost || _workflow.Settings is not { } settings || _workflow.Files is null)
        {
            return null;
        }

        try
        {
            var assessment = PermanentDeleteGate.Assess(selected, !settings.Current.UseFileQuarantine);

            // Only what was recorded before the list was shown. No record (switched off after the scan, unreadable) = the files
            // stay in quarantine.
            return ct.IsCancellationRequested ? null : PermanentDeleteGate.TryConsent(selected, assessment, _scanIdentities ?? []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Settings not loaded: the conservative way — quarantine.
            _log.LogWarning(ex, "Uninstall workflow {Id}: the quarantine setting cannot be read; quarantine is used.", Id);
            return null;
        }
    }

    private async Task<UninstallSummary> RemoveAsync(ImmutableArray<Finding> selected, CancellationToken abort)
    {
        EndStep(_selection, StepState.Done);
        var ct = BeginStep(_removal, abort);
        var targets = _targets!;
        _gameFindings = selected.Count(f => f.Owner.IsAdditional); // F-069 FR-10
        var plan = new RemovalPlan(targets, selected, QuarantineMode.Quarantine);
        if (ConsentForErasing(selected, ct) is { } consent)
        {
            plan = new RemovalPlan(targets, selected, QuarantineMode.PermanentByUserChoice) { Consent = consent };
        }

        if (ct.IsCancellationRequested)
        {
            // F-055 FR-2: a cancelled scenario is not "no answer": nothing is executed.
            return await FinishAsync(WorkflowEnd.Cancelled, _removal, StepState.Cancelled, null).ConfigureAwait(false);
        }

        CatalogSnapshot fresh;
        ForeignInstallIndex index;
        var code = "CatalogRefreshFailed";
        try
        {
            fresh = WithKept(await _workflow.Catalog.RefreshAsync(ct).ConfigureAwait(false));
            if (await ReassessForcedAsync(fresh, ct).ConfigureAwait(false) is { } refusal)
            {
                // F-057 FR-2: the owner or the traits changed between the choice and the execution: nothing is executed.
                return await RefusedAsync(refusal, _removal).ConfigureAwait(false);
            }

            if (_request.StillLost is { } stillLost)
            {
                code = "LostCheckFailed";
                if (!await stillLost(fresh, ct).ConfigureAwait(false))
                {
                    _log.LogWarning("Uninstall workflow {Id}: {Program} has an owner now or is in use; nothing is removed.", Id, Program.Id);
                    return await FinishAsync(WorkflowEnd.Failed, _removal, StepState.Failed, "LostHasOwner").ConfigureAwait(false);
                }
            }

            code = "IndexBuildFailed";
            index = await _workflow.Anchors.BuildIndexAsync(fresh, targets, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _removal, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // S-14 fail-closed: no executor without a fresh index.
            _log.LogError(ex, "Uninstall workflow {Id}: no fresh index before the removal ({Code}).", Id, code);
            return await FinishAsync(WorkflowEnd.Failed, _removal, StepState.Failed, code).ConfigureAwait(false);
        }

        var progress = new Relay<RemovalProgress>(p => Emit(new RemovalProgressed(p)));
        RemovalSummary summary;
        try
        {
            summary = await _workflow.Executor.ExecuteAsync(plan, index, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _removal, StepState.Cancelled, null).ConfigureAwait(false);
        }

        _removalSummary = summary;
        if (summary.Cancelled)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _removal, StepState.Cancelled, null).ConfigureAwait(false);
        }

        if (summary.FailureCode is { } failure)
        {
            return await FinishAsync(WorkflowEnd.Failed, _removal, StepState.Failed, failure).ConfigureAwait(false);
        }

        EndStep(_removal, StepState.Done);
        return await FinishAsync(WorkflowEnd.Completed, null, null, null).ConfigureAwait(false);
    }
}
