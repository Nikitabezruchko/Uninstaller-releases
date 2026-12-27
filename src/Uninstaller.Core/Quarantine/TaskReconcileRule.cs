using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-051 FR-4: the outcome of an interrupted task item. ONLY READS (the task by its path, the copy in the slot) — never deletes or
/// creates anything (architecture test). The manifest is not trusted: the item must be exactly what F-051 writes (kind, a tasks slot,
/// the part on the system volume). Gone + a valid copy = "in quarantine"; still there = "not removed" (a task is deleted in one step,
/// there is no partial change); a failed read changes nothing (the item stays incomplete); no valid copy = never offered for restore.
/// </summary>
public sealed class TaskReconcileRule(ITaskScheduler tasks, ISystemEnvironment environment) : IQuarantineReconcileRule
{
    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return TaskRestore.IsOurItem(item, environment);
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item))
        {
            return null;
        }

        var copy = TaskRestore.ReadCopy(item, QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!), files);
        var validCopy = copy is not null && copy.Path.Equals(item.Source, StringComparison.OrdinalIgnoreCase);

        // The reconciliation is synchronous and runs on a background thread (QuarantineStore): the read cannot deadlock.
        // A SystemIoException ("cannot tell") goes up: TryReconcile leaves the item as it is.
        var actual = Task.Run(() => tasks.GetTaskAsync(item.Source, CancellationToken.None)).GetAwaiter().GetResult();
        return actual is null
            ? validCopy ? (QuarantineOutcome.Moved, null) : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound)
            : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved);
    }
}
