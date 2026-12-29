using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

public sealed partial class UninstallSession
{
    private ForeignInstallIndex? _prepareIndex;

    // F-069: what the library question decided (FR-10). Written in the preparation and by the steps, read by the summary.
    private int _offeredGames;
    private IReadOnlyList<LibraryGame> _requestedGames = [];
    private IReadOnlyList<LibraryGame> _chosenGames = [];
    private ImmutableArray<LibraryGame> _captured = []; // the chosen games that became additional targets
    private UninstallStepContext? _stepContext;
    private int _gameFindings;

    /// <summary>Phase 1: preparation → pluggable steps → uninstaller → fresh index → scan (FR-2). Ends with the scan or a summary.</summary>
    private async Task<PhaseOneResult> PhaseOneAsync(CancellationToken abort)
    {
        using var phase = CancellationTokenSource.CreateLinkedTokenSource(abort, LifetimeToken);
        var token = phase.Token;
        try
        {
            if (_request.Leftovers is not null)
            {
                if (_request.IsLost && !await _journal.StartedAsync(Id, Program, forced: true).ConfigureAwait(false))
                {
                    return Ended(await FinishAsync(WorkflowEnd.Failed, _scanStep, StepState.Failed, "JournalUnavailable").ConfigureAwait(false));
                }

                return await ScanAsync(token).ConfigureAwait(false) is { } over ? Ended(over) : new PhaseOneResult(_scan, null);
            }

            // S-18: the start is journaled before anything else (a barrier: nothing was touched if it fails).
            if (!await _journal.StartedAsync(Id, Program, _request.Forced).ConfigureAwait(false))
            {
                SetState(_prepare, StepState.Running);
                return Ended(await FinishAsync(WorkflowEnd.Failed, _prepare, StepState.Failed, "JournalUnavailable").ConfigureAwait(false));
            }

            // F-090 FR-9: the application is never removed by its own scenarios, however the program got here.
            if (InstallerIdentity.IsOwn(Program))
            {
                SetState(_prepare, StepState.Running);
                return Ended(await FinishAsync(WorkflowEnd.Failed, _prepare, StepState.Failed, "SelfProtected").ConfigureAwait(false));
            }

            var prepare = _request.Forced ? PrepareForcedAsync(token) : PrepareAsync(token);
            var ended = await prepare.ConfigureAwait(false)
                ?? await RunPluginsAsync(token).ConfigureAwait(false)
                ?? (_request.Forced ? SkipNative() : await UninstallAsync(token).ConfigureAwait(false))
                ?? (_request.UninstallOnly
                    ? await FinishAsync(WorkflowEnd.Completed, null, null, null).ConfigureAwait(false)
                    : await ScanAsync(token).ConfigureAwait(false));
            return ended is null ? new PhaseOneResult(_scan, null) : Ended(ended);
        }
        catch (Exception ex)
        {
            return Ended(await FailUnexpectedAsync(ex).ConfigureAwait(false));
        }
    }

    private static PhaseOneResult Ended(UninstallSummary summary) => new(null, summary);

    /// <summary>FR-5: nothing here changes the system. Anchors and the index are taken BEFORE any changing step (ADR-003 p.10).</summary>
    private async Task<UninstallSummary?> PrepareAsync(CancellationToken abort)
    {
        var ct = BeginStep(_prepare, abort);
        try
        {
            foreach (var method in _workflow.Methods)
            {
                if (await method.IsAvailableAsync(Program, ct).ConfigureAwait(false))
                {
                    _method = method;
                    break;
                }
            }

            if (_method is null)
            {
                _log.LogInformation("Uninstall workflow {Id}: no native uninstall method for {Program}.", Id, Program.Id);
                return await FinishAsync(WorkflowEnd.UninstallerNotFound, _prepare, StepState.Failed, null).ConfigureAwait(false);
            }

            // F-069 FR-2: the additional targets are chosen here, before the capture (before the anchors are taken). Frozen afterwards.
            var additional = await ChooseAdditionalAsync(ct).ConfigureAwait(false);
            var targets = await _workflow.Anchors.CaptureTargetsAsync(_request.Snapshot, Program.Id, additional, ct).ConfigureAwait(false);
            var isSystem = targets.Primary.Anchors.Traits.HasFlag(ProgramTraits.NoLeftoverSearch);
            var index = await _workflow.Anchors.BuildIndexAsync(_request.Snapshot, targets, ct).ConfigureAwait(false);
            _targets = targets;
            _captured = [.. targets.Additional.Select(t => _chosenGames.FirstOrDefault(g => g.Id == t.Program)).OfType<LibraryGame>()];
            _isSystem = isSystem;
            _prepareIndex = index;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _prepare, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: the preparation failed.", Id);
            return await FinishAsync(WorkflowEnd.Failed, _prepare, StepState.Failed, "PrepareFailed").ConfigureAwait(false);
        }

        EndStep(_prepare, StepState.Done);
        return null;
    }

    /// <summary>F-069: the planner's choice. Any failure of the planner or of the dialog is "keep the games" (the conservative answer).</summary>
    private async Task<IReadOnlyList<ProgramId>> ChooseAdditionalAsync(CancellationToken ct)
    {
        if (_workflow.Library is not { } planner)
        {
            return [];
        }

        try
        {
            var plan = await planner.PlanAsync(Program, _request.Snapshot, _request.Interaction, ct).ConfigureAwait(false);
            _offeredGames = plan.Offered;
            _requestedGames = plan.Chosen; // FR-10: what the user chose, even if it is filtered out below

            // FR-5, S-15: whatever the planner returned, a system component (or an unknown record, or the primary) never becomes a target.
            _chosenGames = [.. plan.Chosen.Where(g =>
            {
                var ok = g.Id != Program.Id && _request.Snapshot.Find(g.Id) is { } p && (p.Traits & ProgramTraits.NoLeftoverSearch) == 0;
                if (!ok)
                {
                    _log.LogWarning("Uninstall workflow {Id}: {Program} is not accepted as an additional target (S-15 or unknown).", Id, g.Id);
                }

                return ok;
            })];
            return [.. _chosenGames.Select(g => g.Id)];
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: the library question failed; the games are kept.", Id);
            return [];
        }
    }

    /// <summary>
    /// F-057 FR-2, FR-3: the same preparation without a native method (its absence does not matter). The program is compared with a FRESH catalog
    /// before anything is changed, the anchors and the index are taken from that same snapshot (ADR-003 p.10). A refusal changes nothing.
    /// </summary>
    private async Task<UninstallSummary?> PrepareForcedAsync(CancellationToken abort)
    {
        var ct = BeginStep(_prepare, abort);
        var code = "PrepareFailed";
        try
        {
            if (_workflow.Forced is not { } guard)
            {
                _log.LogError("Uninstall workflow {Id}: a forced request without the forced-removal guard is refused.", Id);
                return await FinishAsync(WorkflowEnd.Failed, _prepare, StepState.Failed, "ForcedUnavailable").ConfigureAwait(false);
            }

            code = "CatalogRefreshFailed";
            var fresh = await _workflow.Catalog.RefreshAsync(ct).ConfigureAwait(false);
            code = "PrepareFailed";
            var assessment = await guard.AssessAsync(Program, fresh, ct).ConfigureAwait(false);
            if (assessment.Refusal is { } refusal)
            {
                return await RefusedAsync(refusal).ConfigureAwait(false);
            }

            IReadOnlyList<ProgramId> additional = [];
            var targets = await _workflow.Anchors.CaptureTargetsAsync(fresh, Program.Id, additional, ct).ConfigureAwait(false);
            var anchors = targets.Primary.Anchors;
            if (targets.Primary.Program != Program.Id || (anchors.Roots.IsEmpty && anchors.Executables.IsEmpty && anchors.ProductCodes.IsEmpty
                && anchors.UpgradeCodes.IsEmpty && anchors.PackageFamilyNames.IsEmpty && anchors.UninstallKeys.IsEmpty))
            {
                // Nothing to search by: a name alone is never enough to decide what belongs to the program.
                return await RefusedAsync(ForcedRefusal.NotIdentifiable).ConfigureAwait(false);
            }

            // F-057 FR-17: the uninstaller is certainly gone - the narrow rules of a refusal act, for the list only.
            if (assessment.UninstallerMissing && UninstallRefusal.Covers(Program))
            {
                targets = targets.WithUnusableUninstaller(RecordedChromiumFolder(anchors));
            }

            code = "IndexBuildFailed";
            var index = await _workflow.Anchors.BuildIndexAsync(fresh, targets, ct).ConfigureAwait(false);
            _targets = targets;
            _isSystem = anchors.Traits.HasFlag(ProgramTraits.NoLeftoverSearch);
            _prepareIndex = index;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, _prepare, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: the forced preparation failed ({Code}).", Id, code);
            return await FinishAsync(WorkflowEnd.Failed, _prepare, StepState.Failed, code).ConfigureAwait(false);
        }

        EndStep(_prepare, StepState.Done);
        return null;
    }

    /// <summary>F-057 FR-12, FR-17: the folder of the Chromium uninstaller named by the recorded command, only when it is the
    /// InstallLocation of the program.</summary>
    private string? RecordedChromiumFolder(Anchors.ProgramAnchors anchors)
    {
        var command = Program.Data.UninstallString?.Value.Trim();
        if (string.IsNullOrEmpty(command))
        {
            return null;
        }

        var quoted = command[0] == '"';
        var end = quoted ? command.IndexOf('"', 1) : command.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) + ".exe".Length;
        return (quoted ? end > 1 : end >= ".exe".Length)
            && UninstallRefusal.ChromiumFolder(command[(quoted ? 1 : 0)..end]) is { } folder
            && anchors.OwnRoots.Any(r => r.Source == Anchors.AnchorRootSource.InstallLocation
                && r.Path.Value.Equals(folder, StringComparison.OrdinalIgnoreCase))
            ? folder
            : null;
    }

    /// <summary>FR-2: nothing was changed; the code tells why.</summary>
    private Task<UninstallSummary> RefusedAsync(ForcedRefusal refusal, WorkflowStep? step = null)
    {
        _log.LogWarning("Uninstall workflow {Id}: the forced removal of {Program} is refused ({Refusal}).", Id, Program.Id, refusal);
        return FinishAsync(WorkflowEnd.Failed, step ?? _prepare, StepState.Failed, "Forced." + refusal);
    }

    /// <summary>FR-3: only the native run is skipped, with no question about its result. The step is marked as skipped (F-061).</summary>
    private UninstallSummary? SkipNative()
    {
        EndStep(_uninstaller, StepState.Skipped);
        return null;
    }

    /// <summary>FR-6: in registration order. Continue / Skipped / Stop(code); an exception stops the workflow.</summary>
    private async Task<UninstallSummary?> RunPluginsAsync(CancellationToken abort)
    {
        var context = _stepContext = new UninstallStepContext(Program, _targets!, _prepareIndex!, _request.Snapshot, _isSystem, _request.Interaction, Id, _request.Batch);
        for (var i = 0; i < _workflow.Plugins.Length; i++)
        {
            var plugin = _workflow.Plugins[i];
            var step = Steps[i + 1];
            // Not even shown as running for a moment: without selected games the step does not apply.
            if (plugin is LibraryGamesRemovalStep && context.Targets.Additional.Count == 0)
            {
                EndStep(step, StepState.Skipped);
                continue;
            }

            if (await RunStepAsync(plugin, step, context, abort).ConfigureAwait(false) is { } ended)
            {
                return ended;
            }
        }

        ApplyNotRemoved(context);
        return null;
    }

    /// <summary>One pluggable step; null — go on, else the run is over.</summary>
    private async Task<UninstallSummary?> RunStepAsync(IUninstallStep plugin, WorkflowStep step, UninstallStepContext context, CancellationToken abort)
    {
        var ct = BeginStep(step, abort);
        StepOutcome? outcome;
        try
        {
            outcome = await plugin.RunAsync(context, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return await FinishAsync(WorkflowEnd.Cancelled, step, StepState.Cancelled, null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: step {Step} failed.", Id, step.Id);
            return await FinishAsync(WorkflowEnd.Failed, step, StepState.Failed, "StepFailed").ConfigureAwait(false);
        }

        switch (outcome?.Kind)
        {
            case StepOutcomeKind.Continue:
                EndStep(step, StepState.Done);
                return null;
            case StepOutcomeKind.Skipped:
                EndStep(step, StepState.Skipped);
                return null;
            case StepOutcomeKind.Stop:
                return await FinishAsync(WorkflowEnd.StoppedByStep, step, StepState.Cancelled, outcome.ReasonCode).ConfigureAwait(false);
            default:
                _log.LogError("Uninstall workflow {Id}: step {Step} returned no valid outcome.", Id, step.Id);
                return await FinishAsync(WorkflowEnd.Failed, step, StepState.Failed, "StepFailed").ConfigureAwait(false);
        }
    }

    /// <summary>
    /// F-069 FR-10: null when no game was offered. Read on EVERY exit path: a game counts as removed only when a step confirmed it; a chosen
    /// game that was not removed (or never reached, after a cancellation) is named as not removed.
    /// </summary>
    private LibrarySummary? BuildLibrary()
    {
        if (_offeredGames == 0)
        {
            return null;
        }

        var context = _stepContext;
        var removed = _captured.Where(g => context is not null && context.Removed.Contains(g.Id) && !context.NotRemoved.Contains(g.Id)).ToList();
        var notRemoved = _requestedGames.Where(g => !removed.Contains(g)).ToImmutableArray();
        return new LibrarySummary(removed.Count, Math.Max(0, _offeredGames - _requestedGames.Count), notRemoved, _gameFindings);
    }

    /// <summary>
    /// F-069 FR-7: a game whose record is still in the catalog after the step leaves the set of targets. Why the set is rebuilt although it is
    /// immutable (ADR-003 p.10, FR-5): only a record that is NOT a target gets foreign roots from the index, and AC-8 demands that its folder
    /// stays protected by S-05 and that nothing is attributed to it. The new set is made of the already captured anchors (nothing is
    /// captured again); the game stays a catalog record, hence a foreign program, for the next index.
    /// </summary>
    private void ApplyNotRemoved(UninstallStepContext context)
    {
        var targets = _targets!;

        // Fail-closed (review R1-6): an additional target that no step confirmed as removed leaves the set, marked or not.
        var kept = targets.Additional.Where(t => !context.Removed.Contains(t.Program) || context.NotRemoved.Contains(t.Program)).ToList();
        if (kept.Count == 0)
        {
            return;
        }

        _targets = new RemovalTargets(targets.Primary.Anchors,
            targets.Additional.Where(t => !kept.Contains(t)).Select(t => t.Anchors));
        _log.LogWarning("Uninstall workflow {Id}: {Count} chosen game(s) are not confirmed as removed; they are not searched (F-069 FR-7).", Id, kept.Count);
    }
}
