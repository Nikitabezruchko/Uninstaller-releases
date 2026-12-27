using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-054 FR-6, NFR-4: a pluggable step between the preparation and the uninstaller (F-048 restore point, F-047 processes…).
/// The order is the DI registration order.
/// </summary>
public interface IUninstallStep
{
    /// <summary>Stable, unique, not one of the built-in ids (<see cref="WorkflowStep"/>); the UI localizes by it.</summary>
    string Id { get; }

    /// <param name="ct">The step's own cancellation joined with the abort of the workflow.</param>
    Task<StepOutcome> RunAsync(UninstallStepContext context, CancellationToken ct);
}

public enum StepOutcomeKind
{
    Continue,
    Skipped,
    Stop,
}

/// <summary>What a pluggable step decided. <see cref="ReasonCode"/> — a machine code of <see cref="StepOutcomeKind.Stop"/>.</summary>
public sealed record StepOutcome(StepOutcomeKind Kind, string? ReasonCode = null)
{
    public static StepOutcome Continue { get; } = new(StepOutcomeKind.Continue);

    public static StepOutcome Skipped { get; } = new(StepOutcomeKind.Skipped);

    /// <exception cref="ArgumentException">An empty reason code.</exception>
    public static StepOutcome Stop(string reasonCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        return new(StepOutcomeKind.Stop, reasonCode);
    }
}

/// <summary>What a pluggable step sees: the program, the frozen targets and the index of the preparation.</summary>
public sealed class UninstallStepContext
{
    private readonly IUninstallInteraction _interaction;

    internal UninstallStepContext(InstalledProgram program, RemovalTargets targets, ForeignInstallIndex index, CatalogSnapshot snapshot,
        bool isSystemComponent, IUninstallInteraction interaction, Guid workflowId, BatchScope? batch = null)
    {
        Batch = batch;
        Program = program;
        Targets = targets;
        Index = index;
        Snapshot = snapshot;
        IsSystemComponent = isSystemComponent;
        _interaction = interaction;
        WorkflowId = workflowId;
    }

    public InstalledProgram Program { get; }

    public Guid WorkflowId { get; }

    /// <summary>F-076: the batch this run belongs to; null for a single uninstall.</summary>
    public BatchScope? Batch { get; }

    public RemovalTargets Targets { get; }

    public ForeignInstallIndex Index { get; }

    public CatalogSnapshot Snapshot { get; }

    /// <summary>S-15 (captured with the anchors).</summary>
    public bool IsSystemComponent { get; }

    private readonly HashSet<ProgramId> _notRemoved = [];
    private readonly HashSet<ProgramId> _removed = [];

    /// <summary>F-069 FR-7: additional targets (games) that are still installed after the step. Read by the workflow after the steps.</summary>
    internal IReadOnlySet<ProgramId> NotRemoved => _notRemoved;

    /// <summary>F-069 FR-10: additional targets (games) a step has removed — recorded as each one ends, so a cancellation in the middle of
    /// the step still leaves an honest count.</summary>
    internal IReadOnlySet<ProgramId> Removed => _removed;

    /// <summary>F-069 FR-7: the additional target <paramref name="program"/> is still installed; it leaves the set of targets. Ignored for
    /// the primary target and for programs that are not targets.</summary>
    public void MarkNotRemoved(ProgramId program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (Targets.Additional.Any(t => t.Program == program))
        {
            _notRemoved.Add(program);
            _removed.Remove(program);
        }
    }

    /// <summary>F-069 FR-10: the additional target <paramref name="program"/> is gone. Ignored for the primary target and for programs that
    /// are not targets.</summary>
    public void MarkRemoved(ProgramId program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (Targets.Additional.Any(t => t.Program == program))
        {
            _removed.Add(program);
            _notRemoved.Remove(program);
        }
    }

    /// <summary>FR-4: a question that is closed without an answer (cancellation included) returns its conservative answer.</summary>
    public async Task<TAnswer> AskAsync<TAnswer>(UninstallQuestion<TAnswer> question, CancellationToken ct) where TAnswer : struct, Enum
    {
        ArgumentNullException.ThrowIfNull(question);
        return await UninstallSession.AskConservativeAsync(_interaction, question, ct).ConfigureAwait(false);
    }
}
