using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Uninstall;

public enum WorkflowStepKind
{
    Prepare,
    Plugin,
    NativeUninstall,
    Scan,
    Selection,
    Removal,
}

/// <summary>F-054 FR-3: a step of the workflow. Built-in ids: prepare, uninstaller, scan, selection, removal.</summary>
public sealed record WorkflowStep(string Id, WorkflowStepKind Kind)
{
    public const string PrepareId = "prepare";
    public const string UninstallerId = "uninstaller";
    public const string ScanId = "scan";
    public const string SelectionId = "selection";
    public const string RemovalId = "removal";

    internal static readonly ImmutableHashSet<string> BuiltInIds =
        ImmutableHashSet.Create(StringComparer.Ordinal, PrepareId, UninstallerId, ScanId, SelectionId, RemovalId);
}

/// <summary>FR-3: Pending → Running → Done / Skipped / Failed / Cancelled.</summary>
public enum StepState
{
    Pending,
    Running,
    Done,
    Skipped,
    Failed,
    Cancelled,
}

/// <summary>What the workflow reports while running (the UI marshals it itself).</summary>
public abstract record WorkflowEvent;

public sealed record StepStateChanged(WorkflowStep Step, StepState State) : WorkflowEvent;

public sealed record UninstallerWaiting(TimeSpan Elapsed, bool? HasWindow = null, bool ByHand = false) : WorkflowEvent;

public sealed record ScanProgressed(ScanProgress Progress) : WorkflowEvent;

public sealed record RemovalProgressed(RemovalProgress Progress) : WorkflowEvent;

/// <summary>F-057: the uninstaller refused and the application starts removing the program's folder itself.</summary>
public sealed record AutoRemovalStarted(int? ExitCode) : WorkflowEvent;

/// <summary>F-057 FR-7..FR-10: what happened after the uninstaller refused.</summary>
/// <param name="ExitCode">null — the uninstaller did not start.</param>
/// <param name="Removal">The removal without a selection; null — nothing was removed that way.</param>
/// <param name="NothingRemovable">FR-9: there is no trusted install folder.</param>
/// <param name="HeldBy">FR-9: the programs that hold the folder.</param>
/// <param name="FilesRemoved">Nothing of the install folders is left on disk (saves aside).</param>
/// <param name="EntryRemoved">The program's own Uninstall record is removed.</param>
public sealed record RefusalSummary(int? ExitCode, RemovalSummary? Removal, bool NothingRemovable, string? HeldBy,
    bool FilesRemoved, bool EntryRemoved)
{
    /// <summary>FR-9: the leftover search was not completed, so nothing was removed without a selection.</summary>
    public bool SearchIncomplete { get; init; }
}

/// <summary>Uninstalling <paramref name="Program"/> of <paramref name="Snapshot"/>; questions go to
/// <paramref name="Interaction"/>. <paramref name="Forced"/> (F-057): the program's own uninstaller is skipped, only its traces are searched.
/// <paramref name="Batch"/> (F-076): the scope of the batch the run belongs to; steps shared by the batch read it.</summary>
public sealed record UninstallRequest(InstalledProgram Program, CatalogSnapshot Snapshot,
    IUninstallInteraction Interaction, IProgress<WorkflowEvent>? Events = null, bool Forced = false, BatchScope? Batch = null)
{
    /// <summary>F-076 FR-4: the run ends after the uninstaller; the leftovers are searched later, for the whole batch at once.</summary>
    internal bool UninstallOnly { get; init; }

    /// <summary>F-076 FR-5: only the search and the removal of the leftovers of these targets, captured before their uninstallers ran.
    /// <see cref="Snapshot"/> is then a fresh one. The programs are already uninstalled.</summary>
    internal Findings.RemovalTargets? Leftovers { get; init; }

    /// <summary>F-093: <see cref="Leftovers"/> of a folder without an entry in Windows: a run of its own, journaled like one. The check that
    /// the folder still has no owner is repeated on the fresh catalog right before the removal; false or an exception removes nothing.</summary>
    internal Func<CatalogSnapshot, CancellationToken, Task<bool>>? StillLost { get; init; }

    internal bool IsLost => StillLost is not null;

    /// <summary>F-076 FR-6: programs of the batch whose removal is not confirmed. They stay foreign (S-05/S-06) even if their entry is gone.</summary>
    internal ImmutableArray<InstalledProgram> KeepAsForeign { get; init; } = [];
}

/// <summary>A finding of <see cref="WorkflowScan"/>: its position in <see cref="WorkflowScan.All"/>.</summary>
public readonly record struct FindingId(int Value);

/// <summary>FR-10: the scan result with stable ids — pre-order over <see cref="ScanResult.Findings"/> including the children.</summary>
public sealed class WorkflowScan
{
    private readonly Dictionary<Finding, FindingId> _ids = new(ReferenceEqualityComparer.Instance);

    internal WorkflowScan(ScanResult result)
    {
        Result = result;
        var all = new List<Finding>();
        var stack = new Stack<Finding>();
        for (var i = result.Findings.Length - 1; i >= 0; i--)
        {
            stack.Push(result.Findings[i]);
        }

        while (stack.Count > 0)
        {
            var finding = stack.Pop();
            if (_ids.TryAdd(finding, new FindingId(all.Count)))
            {
                all.Add(finding);
            }

            for (var i = finding.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(finding.Children[i]);
            }
        }

        All = all.AsReadOnly();
        Shown = [.. _ids.Where(p => !IsHidden(p.Key)).Select(p => p.Value).OrderBy(id => id.Value)];
        DefaultSelection = [.. _ids.Where(p => !IsHidden(p.Key) && p.Key.IsSelectable && p.Key.IsSelectedByDefault).Select(p => p.Value)];
    }

    public ScanResult Result { get; }

    /// <summary><c>All[id.Value]</c>.</summary>
    public IReadOnlyList<Finding> All { get; }

    /// <summary>S-06: what the user sees, in the order of <see cref="All"/>. What belongs to other programs is not shown; it stays in
    /// <see cref="All"/>, because the re-check before the removal protects by it.</summary>
    public ImmutableArray<FindingId> Shown { get; }

    /// <summary><see cref="Shown"/>, on request together with what may belong to other programs. Those stay skipped: they cannot be marked.</summary>
    public ImmutableArray<FindingId> ShownFor(bool withOtherPrograms) =>
        withOtherPrograms ? [.. _ids.Where(p => !IsHidden(p.Key) || IsOthers(p.Key)).Select(p => p.Value).OrderBy(id => id.Value)] : Shown;

    private static bool IsOthers(Finding finding) => finding.SkipReason is { Kind: SkipReasonKind.PossiblyOwnedByOtherProgram };

    private static bool IsHidden(Finding finding) =>
        IsOthers(finding) || finding.Contents is { KeepsOthers: true };

    /// <summary>S-11 as decided by the search (F-009) — not recomputed here.</summary>
    public ImmutableHashSet<FindingId> DefaultSelection { get; }

    /// <summary>By reference.</summary>
    /// <exception cref="ArgumentException">The finding is not of this scan.</exception>
    public FindingId IdOf(Finding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        return _ids.TryGetValue(finding, out var id) ? id : throw new ArgumentException("The finding is not of this scan.", nameof(finding));
    }
}

/// <summary>Phase 1: exactly one of the two is set.</summary>
public sealed record PhaseOneResult(WorkflowScan? Scan, UninstallSummary? Finished);

public enum ExecuteRejection
{
    NotAwaitingSelection,
    UnknownFinding,
    NotSelectable,
}

/// <summary>Phase 2: the summary, or the reason the selection was refused (the workflow then still awaits a selection, except
/// <see cref="ExecuteRejection.NotAwaitingSelection"/>).</summary>
public sealed record ExecuteResult(UninstallSummary? Summary, ExecuteRejection? Rejection);

public enum ScanState
{
    NotRun,
    Completed,
    Incomplete,
    SkippedSystemComponent,
    Cancelled,
    Failed,
}

public enum WorkflowEnd
{
    Completed,
    UninstallerNotFound,
    StoppedByStep,
    FinishedByUser,
    Cancelled,
    Failed,
}

public sealed record StepRecord(WorkflowStep Step, StepState State);

/// <summary>FR-15: the outcome of the workflow, without localized text.</summary>
/// <param name="Removal">null — the leftovers were not removed.</param>
/// <param name="RebootRequired">The uninstaller outcome is RemovedRebootRequired or PendingReboot.</param>
/// <param name="EndStep">The step the workflow ended on; null when it completed.</param>
/// <param name="Code">A failure code or the stop reason of a step.</param>
public sealed record UninstallSummary(
    Guid WorkflowId,
    InstalledProgram Program,
    ImmutableArray<StepRecord> Steps,
    NativeResult? Native,
    ScanState Scan,
    ImmutableArray<FindingGroup> UncheckedGroups,
    RemovalSummary? Removal,
    bool RebootRequired,
    WorkflowEnd End,
    WorkflowStep? EndStep,
    string? Code,
    bool Forced = false,
    LibrarySummary? Library = null,
    RefusalSummary? Refusal = null);
