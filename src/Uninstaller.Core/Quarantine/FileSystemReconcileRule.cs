using System.Collections.Concurrent;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// FR-17 for files, folders and links with a slot: the move is a rename (atomic), so the object is either in its slot or still
/// at its source. Existence only, links not followed (a link is an object). Never moves or deletes anything. Applies only to a
/// slot of the layout form and a local source on the volume of the part's root (a move never crosses volumes) — a manifest is
/// never trusted to send a check elsewhere, e.g. to a network share (review R1-3).
/// </summary>
public sealed class FileSystemReconcileRule(ISystemEnvironment? environment = null) : IQuarantineReconcileRule
{
    // The volume of a part's root, once per root and rule instance (one store run); the slot volume is rechecked by restore itself.
    private readonly ConcurrentDictionary<string, string?> _rootVolumes = new(StringComparer.OrdinalIgnoreCase);

    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        // F-053: an item with the delayed-rename marker (and any "pending reboot" item) belongs to PendingRebootReconcileRule — by itself,
        // not by the order of registration: a built-in "not moved" would be wrong while Windows still holds the request.
        return QuarantineLayout.IsFileSystemKind(item.Kind) && !PendingMarker.IsMarked(item) && item.State != QuarantineItemState.PendingReboot
               && item.Slot is { } slot && QuarantineLayout.IsValidSlot(slot)
               && QuarantineLayout.IsOnVolume(item.Source, QuarantineLayout.VolumeRootOf(item.RootPath));
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item))
        {
            return null;
        }

        var slotPath = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);
        if (item.State == QuarantineItemState.InQuarantine)
        {
            // The slot check first: in the usual case the slot is there and nothing else is opened (review P-18 R1-3).
            return environment is not null && FileRestore.ValidSlot(item)
                && files.GetQuarantineSource(slotPath) is null
                && FileRestore.SameVolume(item, _rootVolumes.GetOrAdd(item.RootPath, root => FileRestore.RootVolumeId(root, environment, files)))
                && files.GetQuarantineSource(item.Source) is not null
                ? (QuarantineOutcome.Restored, "ReconciledRestore") : null;
        }

        if (files.Exists(slotPath))
        {
            return (QuarantineOutcome.Moved, null);
        }

        return files.GetQuarantineSource(item.Source) is not null
            ? (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved)
            : (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound);
    }
}
