using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-053 (ADR-014): the ONLY caller of <see cref="IPendingFileRenames.Schedule"/>. A file confirmed busy is asked to move into its
/// quarantine slot at the next boot. Order (FR-1/FR-2): checks, the intent is flushed to the manifest (Planned with the pending marker),
/// the slot and the queue are checked once more, ONE request, the queue is re-read, only then "pending reboot" is written. Nothing is ever
/// retried (not here, not by the reconciliation); on doubt no outcome is written and the item stays incomplete with its marker, so the
/// slot stays protected and the next start resolves it (<see cref="PendingRebootReconcileRule"/>). The caller has already repeated the
/// safety recheck (F-049) of the same file and identity. Nothing is deleted: the request moves the file INTO quarantine.
/// </summary>
public sealed class PendingRebootQuarantine(IPendingFileRenames renames, PendingRenameQueue queue, IFileSystem files, ISystemEnvironment environment)
{
    public Task<RemovalOutcome> TryScheduleAsync(RemovalAction action, QuarantineSession session, CancellationToken cancellationToken = default,
        bool eraseAfterReboot = false)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(session);
        return Task.Run(() => TrySchedule(action, session, eraseAfterReboot), cancellationToken);
    }

    private RemovalOutcome TrySchedule(RemovalAction action, QuarantineSession session, bool eraseAfterReboot)
    {
        if (action.Target is not FileSystemTarget { IsDirectory: false } file || action.Identity is not { } identity
            || action.Kind != QuarantineItemKind.File)
        {
            return Skip("NotAFile");
        }

        var source = file.Path.Value;
        FileSystemEntry? entry;
        DateTimeOffset boot;
        try
        {
            // FR-1: a link in the path (LinkInPath) or a replaced object is not ours to move; one local fixed volume for source and root.
            entry = files.GetQuarantineSource(source);
            if (entry is null)
            {
                return new(RemovalStatus.AlreadyAbsent);
            }

            if (entry.IsDirectory || entry.IsReparsePoint || files.GetQuarantineSourceIdentity(source) != identity)
            {
                return Skip("ObjectChanged");
            }

            var root = QuarantineLayout.VolumeRootOf(source);
            if (VolumePolicy.Resolve(environment, root) is null || environment.GetDriveAliasTarget(root) is not null)
            {
                return Skip("UnsupportedVolume");
            }

            if (queue.Mentions(source))
            {
                return Skip("AlreadyQueued");
            }

            // S-13/S-14 (FR-1): Windows resolves the path at boot, not now. A parent that a non-administrator can rename or replace could
            // become a junction before the boot, so the request is not made at all.
            if (!ParentsAreAdministratorOnly(source))
            {
                return Skip("UntrustedPath");
            }

            boot = renames.GetBootTimeUtc();
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            return Skip("ObjectChanged");
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return Skip("CheckFailed");
        }

        var data = PendingMarker.Create(boot, identity);
        foreach (var (key, value) in action.ItemData ?? new Dictionary<string, string>())
        {
            data[key] = value;
        }

        if (eraseAfterReboot)
        {
            data[PendingMarker.Erase] = "1";
            PendingMarker.Stamp(data, entry);
        }

        var plan = session.Plan(new QuarantinePlanRequest(QuarantineItemKind.File, source, QuarantineSlotKind.Files, action.SizeBytes, entry.Attributes)
        {
            Data = data,
        });
        if (plan.Item is not { SlotPath: { } slot } item)
        {
            var failure = plan.Failure!;
            return failure.Kind == QuarantineFailureKind.VolumeNotSupported
                ? Skip("UnsupportedVolume")
                : new(RemovalStatus.Failed, failure.Kind.ToString(), StopOperation: failure.Kind == QuarantineFailureKind.ManifestWriteFailed);
        }

        // The intent is on disk. From here every refusal is written as Failed (nothing was requested).
        var refusal = CheckSlot(source, slot, item, identity);
        if (refusal is not null)
        {
            return Refused(session, item, refusal);
        }

        Exception? scheduleError = null;
        try
        {
            renames.Schedule(source, slot);
        }
        catch (Exception e)
        {
            // Any failure: the request may still have been queued, so the queue is always re-read.
            scheduleError = e;
        }

        IReadOnlyList<PendingRenamePair> after;
        try
        {
            after = queue.Read();
        }
        catch (Exception)
        {
            // Unknown whether the request exists: no outcome, the slot stays protected, the next start reads the queue.
            return new(RemovalStatus.Failed, "PendingUncertain", Detail: Stage(scheduleError, "queue=unreadable"));
        }

        if (PendingRenameQueue.Contains(after, source, slot))
        {
            return session.Complete(item, QuarantineOutcome.PendingReboot) is null
                ? new(RemovalStatus.PendingReboot, Detail: Stage(scheduleError, "queue=present"))
                : new(RemovalStatus.Failed, "ManifestWriteFailed", StopOperation: true, Detail: Stage(scheduleError, "queue=present"));
        }

        if (scheduleError is not null)
        {
            // Windows refused and nothing is queued: no false "waiting".
            var reason = scheduleError is SystemIoException io ? QuarantineReasons.WithKind(QuarantineReasons.PendingScheduleFailed, io.Kind)
                : QuarantineReasons.PendingScheduleFailed;
            var written = session.Complete(item, QuarantineOutcome.Failed, reason);
            return new(RemovalStatus.Failed, QuarantineReasons.PendingScheduleFailed, StopOperation: written is not null, Detail: Stage(scheduleError, "queue=absent"));
        }

        // Accepted but not in the queue: cannot be proved either way.
        return new(RemovalStatus.Failed, "PendingUncertain", Detail: Stage(scheduleError, "queue=absent"));
    }

    private string? CheckSlot(string source, string slot, QuarantineItemHandle item, FileObjectIdentity identity)
    {
        try
        {
            // Source, slot and quarantine root on one volume (a delayed rename never crosses volumes).
            if (QuarantineLayout.VolumeId(identity.VolumeSerialNumber) != item.VolumeId
                || !QuarantineLayout.IsOnVolume(source, QuarantineLayout.VolumeRootOf(slot)))
            {
                return "CrossVolume";
            }

            // A trusted FREE slot: nothing at all there (no replacement), a plain slot folder above it.
            if (files.GetQuarantineSource(slot) is not null)
            {
                return "SlotOccupied";
            }

            var parent = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), QuarantineLayout.SlotFolder(QuarantineSlotKind.Files));
            if (files.GetQuarantineSource(parent) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return "SlotUnsafe";
            }

            if (queue.Mentions(slot) || queue.Mentions(source))
            {
                return "AlreadyQueued";
            }

            // The same check once more, right before the request (S-14).
            return ParentsAreAdministratorOnly(source) ? null : "UntrustedPath";
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return "CheckFailed";
        }
    }

    /// <summary>Journal stage of the request (R1-6): how Schedule ended and what the re-read queue showed.</summary>
    private static string Stage(Exception? scheduleError, string queueState) =>
        (scheduleError is null ? "schedule=accepted;" : "schedule=failed;") + queueState;

    private const string SystemSid = "S-1-5-18";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    /// <summary>
    /// Every directory above the source up to (not including) the volume root: owned by SYSTEM, Administrators or TrustedInstaller and
    /// changeable by SYSTEM/Administrators/TrustedInstaller only (<c>OnlyTrustedCanChange</c>). The root itself cannot be renamed or replaced. Unreadable or missing security = not trusted.
    /// </summary>
    private bool ParentsAreAdministratorOnly(string source)
    {
        try
        {
            var volumeRoot = QuarantineLayout.VolumeRootOf(source);
            for (var directory = Path.GetDirectoryName(source); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
            {
                if (directory.Length <= volumeRoot.TrimEnd('\\').Length + 1)
                {
                    return true;
                }

                if (files.GetEntrySecurity(directory) is not { OnlyTrustedCanChange: true } security
                    || security.OwnerSid is not (SystemSid or AdministratorsSid or TrustedInstallerSid))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return false;
        }
    }

    private static RemovalOutcome Refused(QuarantineSession session, QuarantineItemHandle item, string reason)
    {
        var written = session.Complete(item, QuarantineOutcome.Failed, reason);
        return new(RemovalStatus.Skipped, reason, StopOperation: written is not null);
    }

    private static RemovalOutcome Skip(string reason) => new(RemovalStatus.Skipped, reason);
}
