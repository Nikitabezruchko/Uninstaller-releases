using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-050 FR-4: the outcome of an interrupted service item. ONLY READS (the service by its name, the copy in the slot) — never stops,
/// deletes or creates anything (architecture test). The manifest is not trusted: the item must be exactly what F-050 writes (kind,
/// a services slot, the part on the system volume). Gone + a valid copy = "in quarantine"; still there = "not removed", with the mark
/// of a partial change (stopped); marked for deletion or a failed read changes nothing (the item stays incomplete); no valid copy = never offered for restore.
/// </summary>
public sealed class ServiceReconcileRule(IServiceManager services, ISystemEnvironment environment) : IQuarantineReconcileRule
{
    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return SlotCopy.IsOurItem(item, QuarantineItemKind.Service, environment);
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item))
        {
            return null;
        }

        var copy = SlotCopy.Read(item, files, ServiceBackup.Decode);
        var validCopy = copy is not null && ServiceRestore.IsOfItem(copy, item);

        // The reconciliation is synchronous and runs on a background thread (QuarantineStore): the read cannot deadlock.
        // A SystemIoException ("cannot tell") goes up: TryReconcile leaves the item as it is.
        var actual = Task.Run(() => services.GetDetailsAsync(item.Source, CancellationToken.None)).GetAwaiter().GetResult();
        if (actual is null)
        {
            return validCopy ? (QuarantineOutcome.Moved, null) : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound);
        }

        if (actual.MarkedForDeletion)
        {
            return null; // still marked: not gone, not "not removed" either — checked again at every start
        }

        if (actual.Unrestorable.Contains(ServiceDetails.UnreadableKey))
        {
            return null; // whether it is marked cannot be read
        }

        // Still there: "not removed". A service that is stopped while the copy says it was running was stopped by the interrupted run.
        var stopped = validCopy && actual.State == ServiceRunState.Stopped && copy!.State != ServiceRunState.Stopped;
        return (QuarantineOutcome.Failed, stopped ? QuarantineReasons.InterruptedNotMoved + QuarantineReasons.StoppedSuffix : QuarantineReasons.InterruptedNotMoved);
    }
}
