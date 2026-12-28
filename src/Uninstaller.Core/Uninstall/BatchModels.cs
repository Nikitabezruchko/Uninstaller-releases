using System.Collections.Immutable;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-076 FR-4, FR-7: what the programs of one batch share. A step that is done once per batch (the restore point) reads it.</summary>
public sealed class BatchScope
{
    internal BatchScope(Guid id, int count)
    {
        Id = id;
        Count = count;
    }

    public Guid Id { get; }

    public int Count { get; }
}

public enum BatchItemStatus
{
    Pending,
    Running,

    /// <summary>The program is removed (the uninstaller confirmed it); the leftovers may still have errors.</summary>
    Removed,

    /// <summary>F-076 FR-6: gone before its turn (for example removed with a launcher); the uninstaller was not started.</summary>
    AlreadyRemoved,

    /// <summary>No way to uninstall it (no uninstaller found).</summary>
    Skipped,
    Failed,

    /// <summary>The program's own scenario was cancelled (by the user or by the stop of the batch).</summary>
    Cancelled,

    /// <summary>The batch ended before its turn.</summary>
    NotProcessed,
}

public enum BatchEnd
{
    Completed,
    Stopped,
    Cancelled,

    /// <summary>Nothing was started: the start could not be journaled.</summary>
    Failed,
}

/// <summary>F-076 FR-8: the answer to <see cref="BatchFailure"/>; closing the question means <see cref="Stop"/>.</summary>
public enum BatchContinueAnswer
{
    Stop = 0,
    Continue,
}

/// <summary>F-076 FR-8: a program ended with a failure — go on with the next one or stop the batch?</summary>
public sealed record BatchFailure(InstalledProgram Program, BatchItemStatus Status, UninstallSummary? Summary);

/// <summary>F-076 FR-10: the progress of the queue (the UI marshals it itself).</summary>
public abstract record BatchEvent;

public sealed record BatchItemChanged(int Index, int Count, InstalledProgram Program, BatchItemStatus Status) : BatchEvent;

/// <summary>F-076 FR-11: the outcome of one program of the batch.</summary>
public sealed record BatchItemResult(InstalledProgram Program, BatchItemStatus Status, UninstallSummary? Summary)
{
    /// <summary>F-076 FR-6: removed, but it or a program related to it is installed, so the leftovers were not searched.</summary>
    public bool StillInstalled { get; init; }

    /// <summary>F-076 FR-5: the uninstaller was run, but the removal is not confirmed, so the leftovers were not searched.</summary>
    public bool LeftoversNotSearched => Status == BatchItemStatus.Failed && Summary?.Native is not null;

    /// <summary>Some leftovers of a removed program could not be removed.</summary>
    public bool HasLeftoverErrors => Status == BatchItemStatus.Removed && Summary?.Removal is { } removal
        && (removal.Total.Counts.GetValueOrDefault(RemovalStatus.Failed) > removal.Items.Count(i => i.ReasonCode == RemovalItemResult.StoppedPartly)
            || removal.FailureCode is not null);

    public bool RebootRequired => Summary?.RebootRequired == true || Summary?.Removal?.Total.Counts.GetValueOrDefault(RemovalStatus.PendingReboot) > 0
        || Summary?.Removal?.Items.Any(i => i.AwaitsReboot) == true;

    /// <summary>Bytes moved to the quarantine; 0 when nothing was removed (nothing that does not exist is summed).</summary>
    public long QuarantinedBytes =>
        Summary?.Removal is { } removal
            ? removal.Total.MovedBytes - removal.ErasedBytes - removal.Items.Where(i => i.Status == RemovalStatus.DeletedPermanently).Sum(i => i.MovedBytes)
            : 0;
}

/// <summary>F-076 FR-11: the overall result. Counts: <see cref="Removed"/> — removed without errors; <see cref="WithErrors"/> — failed
/// or removed with leftover errors; <see cref="Skipped"/> — skipped or already gone.</summary>
public sealed record BatchSummary(Guid BatchId, ImmutableArray<BatchItemResult> Items, BatchEnd End, string? Code = null)
{
    public int Removed => Items.Count(i => i.Status == BatchItemStatus.Removed && !i.HasLeftoverErrors);

    public int WithErrors => Items.Count(i => i.Status == BatchItemStatus.Failed || i.HasLeftoverErrors);

    public int Skipped => Items.Count(i => i.Status is BatchItemStatus.Skipped or BatchItemStatus.AlreadyRemoved);

    public int Cancelled => Items.Count(i => i.Status == BatchItemStatus.Cancelled);

    public int NotProcessed => Items.Count(i => i.Status == BatchItemStatus.NotProcessed);

    public long QuarantinedBytes => Items.Sum(i => i.QuarantinedBytes);

    public bool RebootRequired => Items.Any(i => i.RebootRequired);
}
