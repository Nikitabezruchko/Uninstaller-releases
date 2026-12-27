using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-053 FR-3/FR-4 (and О-4 of P-18): the outcome of a delayed-rename item. ONLY READS (both paths, the queue, the boot time) — never
/// requests, moves or deletes anything (architecture test). Applies to items with the pending marker of F-053 only; the built-in
/// file-system rule leaves them to this one by itself. Every doubt (a failed read, another volume, both paths present, a replaced
/// object, no proof of a reboot) returns null: the manifest stays as it is and the slot stays protected.
/// </summary>
public sealed class PendingRebootReconcileRule(IPendingFileRenames renames, PendingRenameQueue queue, ISystemEnvironment environment) : IQuarantineReconcileRule
{
    public bool AppliesTo(QuarantineItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item.Kind == QuarantineItemKind.File && PendingMarker.IsMarked(item)
            && item.State is QuarantineItemState.Incomplete or QuarantineItemState.PendingReboot or QuarantineItemState.InQuarantine
            && FileRestore.ValidSlot(item) && QuarantineLayout.IsOnVolume(item.Source, QuarantineLayout.VolumeRootOf(item.RootPath));
    }

    public (QuarantineOutcome Outcome, string? ReasonCode)? Reconcile(QuarantineItem item, IFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(files);
        if (!AppliesTo(item) || !PendingMarker.TryRead(item, out var recordedBoot, out var volume, out var fileId)
            || !FileRestore.SameVolume(item, environment, files))
        {
            return null;
        }

        var slotPath = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), item.Slot!);

        // A failed read goes up as SystemIoException: the store leaves the item as it is.
        var pairs = queue.Read();
        var requested = PendingRenameQueue.Contains(pairs, item.Source, slotPath);
        var mentioned = PendingRenameQueue.Mentions(pairs, item.Source) || PendingRenameQueue.Mentions(pairs, slotPath);
        var slot = files.GetQuarantineSource(slotPath);
        var source = files.GetQuarantineSource(item.Source);

        if (item.State == QuarantineItemState.InQuarantine)
        {
            // FR-4: "restored" only when the original object is proved to be back, and no request is left.
            return slot is null && !mentioned && IsFile(source) && PendingMarker.Matches(files.GetQuarantineSourceIdentity(item.Source), volume, fileId)
                ? (QuarantineOutcome.Restored, "ReconciledRestore") : null;
        }

        if (requested)
        {
            // Still waiting for the boot; an incomplete item whose request is proved becomes "pending reboot".
            return item.State == QuarantineItemState.Incomplete ? (QuarantineOutcome.PendingReboot, null) : null;
        }

        if (mentioned || renames.GetBootTimeUtc() - recordedBoot <= PendingMarker.BootTolerance)
        {
            // Another request names our paths, or there is no proof that a boot processed the queue.
            return null;
        }

        if (slot is not null && source is null)
        {
            return IsFile(slot) && PendingMarker.Matches(files.GetQuarantineSourceIdentity(slotPath), volume, fileId)
                ? (QuarantineOutcome.Moved, null) : null;
        }

        if (slot is null && source is not null)
        {
            return IsFile(source) && PendingMarker.Matches(files.GetQuarantineSourceIdentity(item.Source), volume, fileId)
                ? (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotMoved) : null;
        }

        return slot is null ? (QuarantineOutcome.Failed, QuarantineReasons.InterruptedNotFound) : null;
    }

    private static bool IsFile(FileSystemEntry? entry) => entry is { IsDirectory: false, IsReparsePoint: false };
}
