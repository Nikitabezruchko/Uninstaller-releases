using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-039 (design §3.2): one registry key or value into the quarantine — snapshot by bytes → links and rights → .reg in memory →
/// Planned → slot written → read back and compared with the snapshot → deletion → outcome. Everything before Planned only reads,
/// so a refusal there leaves the manifest untouched (AC-14). THE ONLY caller of IRegistry.DeleteKeyTree / DeleteValue in
/// Core.Quarantine (architecture test): the deletion runs only after a flushed Planned, a written slot and a byte-exact copy (S-12).
/// Every registry call names the physical key with Registry64 (ADR-010): the view is already in the path (AC-6, S-19).
/// The mode of the operation is never looked at: PermanentByUserChoice exports and verifies the same way (FR-10, AC-13).
/// </summary>
internal static class RegistryQuarantine
{
    private const RegistryView View = RegistryView.Registry64;

    /// <param name="valueName">Null — the key with its tree; otherwise only this value ("" = default), the key stays (S-08).</param>
    public static RegistryQuarantineResult Run(
        QuarantineSession session, IRegistry registry, IFileSystem files, ISystemEnvironment environment, RegistryPath key, string? valueName,
        Func<RegistrySnapshot, bool>? validate = null, IReadOnlyDictionary<string, string>? extra = null)
    {
        var hive = key.Hive;
        var root = key.PhysicalSubKey;

        // 1. Snapshot (FR-2, FR-3): reads only.
        var (snapshot, readFailure) = valueName is null
            ? RegistrySnapshotReader.ReadKey(registry, hive, root)
            : RegistrySnapshotReader.ReadValue(registry, hive, root, valueName);
        if (readFailure is not null)
        {
            return Result(session, readFailure.Status, null, readFailure.Error, readFailure.ProblemKey, readFailure.IoError);
        }

        if (validate is not null && !validate(snapshot!))
        {
            return Result(session, RegistryQuarantineStatus.Failed, null, RegistryQuarantineError.ObjectChanged, root, null);
        }

        // 2. Rights (FR-4): the key and every key of the tree, or writing values of the key. Reads only.
        if (CheckAccess(registry, snapshot!, valueName is null) is { } accessFailure)
        {
            return Result(session, RegistryQuarantineStatus.Failed, null, accessFailure.Error, accessFailure.ProblemKey, accessFailure.IoError);
        }

        // 3. The copy, in memory.
        var bytes = RegFileWriter.Write(snapshot!);

        // 4. Planned (FR-5), flushed, on the system volume.
        var sid = hive == RegistryHive.CurrentUser ? environment.CurrentUserSid : null;
        var plan = session.Plan(new QuarantinePlanRequest(
            valueName is null ? QuarantineItemKind.RegistryKey : QuarantineItemKind.RegistryValue,
            RegistryItemData.Source(hive, root),
            QuarantineSlotKind.Registry,
            bytes.Length)
        {
            ValueName = valueName,
            Data = extra is null ? RegistryItemData.Encode(key, sid) : RegistryItemData.Encode(key, sid).Concat(extra).ToDictionary(),
        });
        if (plan.Item is not { } item)
        {
            var failure = plan.Failure!;
            var manifest = failure.Kind == QuarantineFailureKind.ManifestWriteFailed;
            return Result(
                session,
                RegistryQuarantineStatus.Failed,
                null,
                manifest ? RegistryQuarantineError.ManifestWriteFailed : RegistryQuarantineError.QuarantineUnavailable,
                null,
                failure.IoError,
                failure,
                stop: manifest);
        }

        // 5. The slot (FR-6); WriteAllBytesAtomic flushes.
        try
        {
            files.WriteAllBytesAtomic(item.SlotPath!, bytes);
        }
        catch (SystemIoException e)
        {
            return Finish(session, item, QuarantineOutcome.Failed, QuarantineReasons.WithKind(QuarantineReasons.RegistryBackupWriteFailed, e.Kind),
                RegistryQuarantineStatus.Failed, RegistryQuarantineError.BackupWriteFailed, e.Kind);
        }

        // 6. Read back and compare byte by byte (FR-7).
        if (!Verify(files, item.SlotPath!, snapshot!))
        {
            return Finish(session, item, QuarantineOutcome.Failed, QuarantineReasons.RegistryBackupVerificationFailed,
                RegistryQuarantineStatus.Failed, RegistryQuarantineError.BackupVerificationFailed, null);
        }

        if (validate is not null)
        {
            var current = valueName is null
                ? RegistrySnapshotReader.ReadKey(registry, hive, root)
                : RegistrySnapshotReader.ReadValue(registry, hive, root, valueName);
            // Layers also checks the live executable path; a byte-identical value alone does not confirm absence.
            if (current.Item1 is null || !snapshot!.ContentEquals(current.Item1)
                || (valueName is not null && SharedRegistryLocations.Classify(key) == SharedLocation.CompatibilityLayers && !validate(current.Item1)))
            {
                return Finish(session, item, QuarantineOutcome.Failed, "ObjectChanged",
                    RegistryQuarantineStatus.Failed, RegistryQuarantineError.ObjectChanged, null);
            }
        }

        // 7. The deletion — only here (S-12).
        IoErrorKind? deleteError = null;
        try
        {
            if (valueName is null)
            {
                // Physical tree by handles; links inside are deleted as links; a root replaced by a link — only the link (ADR-009 p.6).
                registry.DeleteKeyTree(hive, View, root);
            }
            else
            {
                registry.DeleteValue(hive, View, root, valueName);
            }
        }
        catch (SystemIoException e) when (valueName is not null && e.Kind == IoErrorKind.NotFound)
        {
            // The single value is gone and the copy is verified.
        }
        catch (SystemIoException e)
        {
            // NotFound may refer to a descendant. Check what remains of the tree.
            deleteError = e.Kind;
        }

        // 8. The outcome (FR-9).
        if (deleteError is not { } error)
        {
            return Finish(session, item, QuarantineOutcome.Moved, null, RegistryQuarantineStatus.Quarantined, null, null);
        }

        if (valueName is not null)
        {
            // Deleting one value is atomic: nothing was deleted.
            return Finish(session, item, QuarantineOutcome.Failed, QuarantineReasons.WithKind(QuarantineReasons.RegistryDeleteFailed, error),
                RegistryQuarantineStatus.Failed, RegistryQuarantineError.DeleteFailed, error);
        }

        return AfterFailedTreeDeletion(session, registry, item, snapshot!, error);
    }

    /// <summary>§3.2.1: what is left after a failed tree deletion (names only, links not entered).</summary>
    private static RegistryQuarantineResult AfterFailedTreeDeletion(
        QuarantineSession session, IRegistry registry, QuarantineItemHandle item, RegistrySnapshot snapshot, IoErrorKind error)
    {
        var (remaining, complete) = ListRemaining(registry, snapshot.Hive, snapshot.RootPhysicalSubKey);
        if (complete && remaining.Count == 0)
        {
            return Finish(session, item, QuarantineOutcome.Moved, null, RegistryQuarantineStatus.Quarantined, null, null);
        }

        if (complete)
        {
            var left = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
            if (snapshot.Keys.All(k => left.Contains(k.RelativePath)))
            {
                // The tree goes bottom-up and values only with their key: every key of the copy is there — nothing was deleted.
                return Finish(session, item, QuarantineOutcome.Failed, QuarantineReasons.WithKind(QuarantineReasons.RegistryDeleteFailed, error),
                    RegistryQuarantineStatus.Failed, RegistryQuarantineError.DeleteFailed, error);
            }
        }

        // Part of the tree is gone (or it cannot be told): the copy is complete, the item can be restored (F-040).
        var failure = session.Complete(item, QuarantineOutcome.PartiallyDeleted, QuarantineReasons.RegistryDeleteInterrupted, remaining);
        return new RegistryQuarantineResult(session.OperationId, RegistryQuarantineStatus.PartiallyDeleted, item, null,
            RegistrySnapshotReader.FullKey(snapshot.Hive, snapshot.RootPhysicalSubKey), error, failure, remaining, complete, failure is not null);
    }

    /// <summary>Remaining keys relative to the root ("" = the root), pre-order. Complete = false when a read failed.</summary>
    private static (List<string> Remaining, bool Complete) ListRemaining(IRegistry registry, RegistryHive hive, string root)
    {
        var found = new List<string>();
        try
        {
            var rootInfo = registry.GetKeyInfo(hive, View, root);
            if (rootInfo is null)
            {
                return (found, true);
            }

            var pending = new Stack<(string Relative, bool Enter)>();
            pending.Push((string.Empty, !rootInfo.IsLink));
            while (pending.TryPop(out var next))
            {
                found.Add(next.Relative);
                if (!next.Enter)
                {
                    continue;
                }

                var full = next.Relative.Length == 0 ? root : root + "\\" + next.Relative;
                var children = new List<(string, bool)>();
                foreach (var name in registry.GetSubKeyNames(hive, View, full))
                {
                    if (registry.GetKeyInfo(hive, View, full + "\\" + name) is { } info)
                    {
                        children.Add((next.Relative.Length == 0 ? name : next.Relative + "\\" + name, !info.IsLink));
                    }
                }

                for (var i = children.Count - 1; i >= 0; i--)
                {
                    pending.Push(children[i]);
                }
            }

            return (found, true);
        }
        catch (SystemIoException)
        {
            return (found, false);
        }
    }

    private static (RegistryQuarantineError Error, string ProblemKey, IoErrorKind? IoError)? CheckAccess(
        IRegistry registry, RegistrySnapshot snapshot, bool isKey)
    {
        var access = isKey ? RegistryAccess.DeleteKey : RegistryAccess.WriteValues;
        foreach (var key in snapshot.Keys)
        {
            var subKey = snapshot.SubKeyOf(key);
            try
            {
                if (!registry.HasAccess(snapshot.Hive, View, subKey, access))
                {
                    return (RegistryQuarantineError.AccessDenied, RegistrySnapshotReader.FullKey(snapshot.Hive, subKey), IoErrorKind.AccessDenied);
                }
            }
            catch (SystemIoException e)
            {
                return (RegistryQuarantineError.ReadFailed, RegistrySnapshotReader.FullKey(snapshot.Hive, subKey), e.Kind);
            }
        }

        return null;
    }

    private static bool Verify(IFileSystem files, string slotPath, RegistrySnapshot snapshot)
    {
        try
        {
            return RegFileReader.TryRead(files.ReadAllBytes(slotPath), out _) is { } copy && copy.ContentEquals(snapshot);
        }
        catch (SystemIoException)
        {
            return false;
        }
    }

    private static RegistryQuarantineResult Finish(
        QuarantineSession session,
        QuarantineItemHandle item,
        QuarantineOutcome outcome,
        string? reason,
        RegistryQuarantineStatus status,
        RegistryQuarantineError? error,
        IoErrorKind? ioError)
    {
        // A refused Complete: the actual status is reported; the startup reconciliation writes the outcome (§3.2 p.9).
        var failure = session.Complete(item, outcome, reason);
        return Result(session, status, item, error, null, ioError, failure, failure is not null);
    }

    private static RegistryQuarantineResult Result(
        QuarantineSession session,
        RegistryQuarantineStatus status,
        QuarantineItemHandle? item,
        RegistryQuarantineError? error,
        string? problemKey,
        IoErrorKind? ioError,
        QuarantineFailure? failure = null,
        bool stop = false) =>
        new(session.OperationId, status, item, error, problemKey, ioError, failure, [], RemainingComplete: true, stop);
}
