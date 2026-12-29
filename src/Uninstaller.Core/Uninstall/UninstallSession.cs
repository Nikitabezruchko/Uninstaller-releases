using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-054: one uninstalling run — a state machine of two phases with an explicit boundary (FR-2, ARCHITECTURE §2.7):
/// <see cref="RunUntilScanAsync"/> → the scan result or the summary; then <see cref="ExecuteAsync"/> / <see cref="DeclineAsync"/> →
/// the summary. Between the phases nothing is done to the system. Cancellation has two levels: <see cref="CancelCurrentStep"/> and
/// the token of a phase (abort). Every phase runs on the pool; events go to <see cref="UninstallRequest.Events"/>.
/// </summary>
public sealed partial class UninstallSession : IAsyncDisposable
{
    private enum Phase
    {
        Created,
        PhaseOne,
        AwaitingSelection,
        PhaseTwo,
        Finished,
    }

    private readonly UninstallWorkflow _workflow;
    private readonly UninstallRequest _request;
    private readonly WorkflowJournal _journal;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly StepState[] _states;
    private readonly WorkflowStep _prepare;
    private readonly WorkflowStep _uninstaller;
    private readonly WorkflowStep _scanStep;
    private readonly WorkflowStep _selection;
    private readonly WorkflowStep _removal;

    private Phase _phase;
    private Task? _running;
    private CancellationTokenSource? _stepCts;
    private WorkflowStep? _current;
    private UninstallSummary? _summary;
    private bool _disposed;

    // Phase 1 data. The targets are frozen after the capture (ADR-003 p.10): the same object everywhere.
    private INativeUninstallMethod? _method;
    private RemovalTargets? _targets;
    private bool _isSystem;
    private NativeResult? _native;
    private ScanState _scanState = ScanState.NotRun;
    private ImmutableArray<FindingGroup> _unchecked = [];
    private WorkflowScan? _scan;

    /// <summary>P-77: with the file quarantine off, what was in the found files and folders before the list was shown.</summary>
    private Dictionary<string, FileObjectIdentity>? _scanIdentities;
    private RemovalSummary? _removalSummary;

    internal UninstallSession(UninstallWorkflow workflow, UninstallRequest request)
    {
        _workflow = workflow;
        _request = request;
        _log = workflow.Log;
        _journal = new WorkflowJournal(workflow.Journal, workflow.Log);
        LifetimeToken = _lifetime.Token;
        Id = Guid.NewGuid();
        Program = request.Program;
        _prepare = new(WorkflowStep.PrepareId, WorkflowStepKind.Prepare);
        _uninstaller = new(WorkflowStep.UninstallerId, WorkflowStepKind.NativeUninstall);
        _scanStep = new(WorkflowStep.ScanId, WorkflowStepKind.Scan);
        _selection = new(WorkflowStep.SelectionId, WorkflowStepKind.Selection);
        _removal = new(WorkflowStep.RemovalId, WorkflowStepKind.Removal);
        _targets = request.Leftovers;
        ImmutableArray<WorkflowStep> uninstall = [_prepare, .. workflow.Plugins.Select(p => new WorkflowStep(p.Id, WorkflowStepKind.Plugin)), _uninstaller];
        ImmutableArray<WorkflowStep> leftovers = [_scanStep, _selection, _removal];
        Steps = request.Leftovers is not null ? leftovers : request.UninstallOnly ? uninstall : [.. uninstall, .. leftovers];
        _states = new StepState[Steps.Length];
    }

    public Guid Id { get; }

    public InstalledProgram Program { get; }

    /// <summary>All steps, the pluggable ones included — known before the start (FR-3).</summary>
    public ImmutableArray<WorkflowStep> Steps { get; }

    internal CancellationToken LifetimeToken { get; }

    /// <summary>F-076: the targets with the anchors taken before the uninstaller; null until the preparation is over.</summary>
    internal RemovalTargets? Targets => _targets;

    /// <summary>Phase 1 (FR-5..FR-10). Once per session.</summary>
    /// <exception cref="InvalidOperationException">The phase was already started or the session is disposed.</exception>
    public Task<PhaseOneResult> RunUntilScanAsync(CancellationToken abort)
    {
        lock (_gate)
        {
            if (_disposed || _phase != Phase.Created)
            {
                throw new InvalidOperationException("Phase 1 of the uninstall workflow runs once.");
            }

            _phase = Phase.PhaseOne;
            var task = Task.Run(() => PhaseOneAsync(abort), CancellationToken.None);
            _running = task;
            return task;
        }
    }

    /// <summary>Phase 2 (FR-11..FR-14). A selection with an unknown or non-selectable finding is refused as a whole and the session
    /// keeps awaiting a selection; an empty selection = <see cref="DeclineAsync"/>.</summary>
    public Task<ExecuteResult> ExecuteAsync(IReadOnlySet<FindingId> selection, CancellationToken abort)
    {
        ArgumentNullException.ThrowIfNull(selection);
        lock (_gate)
        {
            if (_disposed || _phase != Phase.AwaitingSelection || _scan is null)
            {
                return Task.FromResult(new ExecuteResult(null, ExecuteRejection.NotAwaitingSelection));
            }

            if (Validate(_scan, selection) is { } rejection)
            {
                _log.LogWarning("Uninstall workflow {Id}: the selection is refused ({Rejection}).", Id, rejection);
                return Task.FromResult(new ExecuteResult(null, rejection));
            }

            _phase = Phase.PhaseTwo;
            ImmutableArray<Finding> selected = [.. selection.Select(id => id.Value).Order().Select(i => _scan.All[i])];
            var task = Task.Run(() => PhaseTwoAsync(selected, abort), CancellationToken.None);
            _running = task;
            return task;
        }
    }

    /// <summary>"Do not remove leftovers" (FR-12). null if the session is not awaiting a selection.</summary>
    public Task<UninstallSummary?> DeclineAsync() => DeclineAsync(disposing: false);

    private Task<UninstallSummary?> DeclineAsync(bool disposing)
    {
        lock (_gate)
        {
            if ((_disposed && !disposing) || _phase != Phase.AwaitingSelection)
            {
                return Task.FromResult<UninstallSummary?>(null);
            }

            _phase = Phase.PhaseTwo;
            var task = Task.Run<UninstallSummary?>(async () => await DeclineCoreAsync().ConfigureAwait(false), CancellationToken.None);
            _running = task;
            return task;
        }
    }

    /// <summary>FR-18: "stop waiting" (uninstaller), "cancel the search", "stop" (removal, between items). Idempotent.</summary>
    public void CancelCurrentStep()
    {
        CancellationTokenSource? step;
        lock (_gate)
        {
            step = _stepCts;
            _stopAsked |= _holdStop;
        }

        // Callbacks run on the pool, never on the caller's (UI) thread. Step sources are never disposed (see BeginStep).
        _ = step?.CancelAsync().ContinueWith(
            t => _log.LogError(t.Exception, "Uninstall workflow {Id}: a cancellation callback failed.", Id),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    /// <summary>Aborts a running phase; a session awaiting a selection is declined (FR-18); frees the slot.</summary>
    public async ValueTask DisposeAsync()
    {
        Task? running;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            running = _running;
        }

        try
        {
            await _lifetime.CancelAsync().ConfigureAwait(false);
        }
        catch (AggregateException ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: a cancellation callback failed during disposal.", Id);
        }

        if (running is not null)
        {
            try
            {
                await running.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Uninstall workflow {Id}: the phase failed while disposing.", Id);
            }
        }

        if (await DeclineAsync(disposing: true).ConfigureAwait(false) is null)
        {
            lock (_gate)
            {
                if (_phase == Phase.Created)
                {
                    _phase = Phase.Finished;
                }
            }
        }

        _workflow.Release(this);
        _lifetime.Dispose();
    }

    /// <summary>A session refused by <see cref="UninstallWorkflow.TryStart"/>: it never ran and owns no slot.</summary>
    internal void Abandon()
    {
        lock (_gate)
        {
            _phase = Phase.Finished;
        }

        _lifetime.Dispose();
    }

    internal static async Task<TAnswer> AskConservativeAsync<TAnswer>(IUninstallInteraction interaction, UninstallQuestion<TAnswer> question,
        CancellationToken ct) where TAnswer : struct, Enum
    {
        try
        {
            var answer = await interaction.AskAsync(question, ct).ConfigureAwait(false);
            return Enum.IsDefined(answer) ? answer : question.Conservative;
        }
        catch (OperationCanceledException)
        {
            return question.Conservative;
        }
    }

    private static ExecuteRejection? Validate(WorkflowScan scan, IReadOnlySet<FindingId> selection)
    {
        foreach (var id in selection)
        {
            if (id.Value < 0 || id.Value >= scan.All.Count)
            {
                return ExecuteRejection.UnknownFinding;
            }
        }

        return selection.Any(id => !scan.All[id.Value].IsSelectable) ? ExecuteRejection.NotSelectable : null;
    }

    /// <summary>A step token = the step's own cancellation ∪ the abort of the phase. Step sources are not disposed: they own no
    /// timer or handle, and a dispose racing with <see cref="CancelCurrentStep"/> is avoided.</summary>
    private CancellationToken BeginStep(WorkflowStep step, CancellationToken abort)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(abort);
        lock (_gate)
        {
            _stepCts = cts;
            if (_stopAsked)
            {
                cts.Cancel(); // F-057 FR-5: "stop" came between two steps
            }
        }

        SetState(step, StepState.Running);
        return cts.Token;
    }

    private void EndStep(WorkflowStep step, StepState state)
    {
        lock (_gate)
        {
            _stepCts = null;
        }

        SetState(step, state);
    }

    private void SetState(WorkflowStep step, StepState state)
    {
        var index = Steps.IndexOf(step);
        if (_states[index] == state)
        {
            return;
        }

        _states[index] = state;
        _current = state == StepState.Running ? step : _current == step ? null : _current;
        Emit(new StepStateChanged(step, state));
    }

    private void Emit(WorkflowEvent e)
    {
        try
        {
            _request.Events?.Report(e);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Uninstall workflow {Id}: an event subscriber failed on {Event}.", Id, e.GetType().Name);
        }
    }

    private Task<UninstallSummary> DeclineCoreAsync()
    {
        EndStep(_selection, StepState.Done);
        return FinishAsync(WorkflowEnd.Completed, null, null, null);
    }

    /// <summary>The single exit (any branch): the given step gets its final state, every pending step is skipped, the end is
    /// journaled (never cancelled) and the slot is freed.</summary>
    private async Task<UninstallSummary> FinishAsync(WorkflowEnd end, WorkflowStep? step, StepState? state, string? code)
    {
        lock (_gate)
        {
            _stepCts = null;
        }

        if (step is not null && state is { } final)
        {
            SetState(step, final);
        }

        for (var i = 0; i < Steps.Length; i++)
        {
            if (_states[i] == StepState.Running)
            {
                // Defensive (FR-17, AC-30): no step stays "running".
                SetState(Steps[i], end == WorkflowEnd.Failed ? StepState.Failed : StepState.Cancelled);
            }
            else if (_states[i] == StepState.Pending)
            {
                SetState(Steps[i], StepState.Skipped);
            }
        }

        var endStep = end == WorkflowEnd.Completed ? null : step;
        var native = _native;
        var refusal = BuildRefusal();
        if (refusal?.Removal is not null && _states[Steps.IndexOf(_removal)] is StepState.Pending or StepState.Skipped)
        {
            _states[Steps.IndexOf(_removal)] = StepState.Done; // the removal did run, although nothing was chosen afterwards
        }

        var summary = new UninstallSummary(
            Id,
            Program,
            [.. Steps.Select((s, i) => new StepRecord(s, _states[i]))],
            native,
            _scanState,
            _unchecked,
            _removalSummary,
            native?.Outcome is NativeOutcome.RemovedRebootRequired or NativeOutcome.PendingReboot,
            end,
            endStep,
            code,
            _request.Forced || _request.IsLost,
            BuildLibrary(),
            refusal);
        if (_request.Leftovers is null || _request.IsLost)
        {
            // F-076: the common search belongs to the batch, not to one program; its removal journals itself per program (S-18).
            await _journal.FinishedAsync(Id, Program, end, endStep, code, _request.Forced || _request.IsLost, refusal).ConfigureAwait(false);
        }

        _log.LogInformation("Uninstall workflow {Id} for {Program} ended: {End} at {Step} ({Code}).", Id, Program.Id, end, endStep?.Id, code);
        lock (_gate)
        {
            _phase = Phase.Finished;
            _summary = summary;
            if (!_disposed)
            {
                _workflow.Release(this);
            }
        }

        return summary;
    }

    /// <summary>FR-17: an unhandled exception stops the workflow on the current step.</summary>
    private Task<UninstallSummary> FailUnexpectedAsync(Exception ex)
    {
        _log.LogError(ex, "Uninstall workflow {Id}: unexpected failure on step {Step}.", Id, _current?.Id);
        lock (_gate)
        {
            if (_summary is { } done)
            {
                return Task.FromResult(done);
            }
        }

        return FinishAsync(WorkflowEnd.Failed, _current, StepState.Failed, "Unexpected");
    }

    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
