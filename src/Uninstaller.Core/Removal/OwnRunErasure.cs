using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Removal;

/// <summary>
/// P-77, file quarantine switched off: after the removal has finished, erases everything THIS run put into quarantine - files and the
/// copies of registry entries, services, tasks, rules alike - through the one purge mechanism (F-041). No deletion code of its own;
/// records of other runs are never touched. Only an item whose action is complete is erased (InQuarantine with no reason); a partly
/// done, unfinished or waiting one keeps its copy. A file item is erased only if every object in its slot was recorded in the consent.
/// </summary>
internal static class OwnRunErasure
{
    /// <param name="erase">False (the removal was cancelled or failed): nothing is erased, the items are only counted.</param>
    /// <remarks>A purge result with StopsRun (the manifest or the journal cannot record it, S-18) ends the erasing: that item's slot
    /// is already gone, nothing else is deleted and no record is removed. A result is "deleted permanently" only on a confirmed
    /// purge of its items; what is neither confirmed erased nor known to be kept counts as kept.</remarks>
    public static async Task<(IReadOnlyDictionary<RemovalTarget, ErasureTotals> Erasure, RemovalItemResult[] Items)> RunAsync(IFileSystem files, IQuarantineStore store,
        IReadOnlyDictionary<RemovalTarget, Guid> operations, IReadOnlyDictionary<string, FileObjectIdentity> consented,
        RemovalItemResult[] results, bool erase, ILogger log, CancellationToken token, IProgress<RemovalProgress>? progress = null, IReadOnlySet<string>? keep = null)
    {
        var erased = new List<string>();
        var kept = new List<string>();
        var afterReboot = new Dictionary<Guid, int>();
        var keptItems = new Dictionary<Guid, int>(); // without those that wait for the boot
        var keptBytes = new Dictionary<Guid, long>(); // their sizes
        var waiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var otherKeptOperations = new HashSet<Guid>();
        var otherErased = new Dictionary<Guid, int>();
        var ids = operations.Values.ToHashSet();
        var completed = false;
        var stopped = false;
        QuarantineItem[] items = [];
        var done = new HashSet<QuarantineItem>(ReferenceEqualityComparer.Instance);
        try
        {
            var records = await store.EnumerateAsync(CancellationToken.None);
            // Failed and already dead items changed nothing or have nothing left: they are neither erased nor reported.
            items = records.Where(r => ids.Contains(r.OperationId)).SelectMany(r => r.Parts).SelectMany(p => p.Items)
                .Where(i => i.State is QuarantineItemState.InQuarantine or QuarantineItemState.PendingReboot
                    or QuarantineItemState.PartiallyDeleted or QuarantineItemState.Incomplete)
                .ToArray();
            var eligible = items.Where(i => i.State == QuarantineItemState.InQuarantine && i.ReasonCode is null).ToArray();
            if (erase && eligible.Length > 0)
            {
                var processed = 0;
                await store.PurgeItemsAsync(eligible, QuarantinePurgeReasons.UserChoice,
                    item => !QuarantineLayout.IsFileSystemKind(item.Kind)
                        || (keep?.Contains(item.Source) != true && Consented(files, item, consented, log, token)),
                    (item, outcome) =>
                    {
                        stopped |= outcome.StopsRun;
                        if (outcome.IsPurged || outcome.StopsRun)
                        {
                            done.Add(item);
                        }

                        progress?.Report(new(++processed, eligible.Length, results[^1].Finding.Target, Erasing: true));
                    }, token);
            }

            completed = true;
        }
#pragma warning disable CA1031 // The removal is already done: whatever was not erased stays in quarantine and is reported as such.
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogError(e, "Removal: erasing what this run quarantined stopped.");
        }

        // Also after a failure: what was reported as erased stays erased, everything else is kept.
        foreach (var item in items)
        {
            var file = QuarantineLayout.IsFileSystemKind(item.Kind);
            // Only what is in the quarantine already: an item waiting for the boot or unfinished takes no space there yet.
            if (!done.Contains(item) && item.State is QuarantineItemState.InQuarantine or QuarantineItemState.PartiallyDeleted)
            {
                keptBytes[item.OperationId] = keptBytes.GetValueOrDefault(item.OperationId) + Math.Max(0, item.SizeBytes);
            }

            if (item.State == QuarantineItemState.PendingReboot && PendingMarker.IsEraseMarked(item))
            {
                afterReboot[item.OperationId] = afterReboot.GetValueOrDefault(item.OperationId) + 1;
                waiting.Add(item.Source);
                kept.Add(item.Source);
            }
            else if (file)
            {
                (done.Contains(item) ? erased : kept).Add(item.Source);
                keptItems[item.OperationId] = keptItems.GetValueOrDefault(item.OperationId) + (done.Contains(item) ? 0 : 1);
            }
            else if (done.Contains(item))
            {
                otherErased[item.OperationId] = otherErased.GetValueOrDefault(item.OperationId) + 1;
            }
            else
            {
                keptItems[item.OperationId] = keptItems.GetValueOrDefault(item.OperationId) + 1;
                otherKeptOperations.Add(item.OperationId);
            }
        }

        try
        {
            foreach (var operation in completed && !stopped ? ids : [])
            {
                await store.RemoveFinishedRecordAsync(operation, CancellationToken.None); // only an empty shell goes
            }
        }
#pragma warning disable CA1031 // An empty shell that stays harms nothing.
        catch (Exception e)
#pragma warning restore CA1031
        {
            log.LogError(e, "Removal: an empty quarantine record cannot be removed.");
        }

        // Non-file results have no path to match: the operation must show at least as many erased non-file items as it has such
        // results, and none kept. An unreadable record or part gives fewer: the results stay "in quarantine".
        var expected = results.Where(r => r.Finding.Target is not FileSystemTarget && r.Status == RemovalStatus.Quarantined)
            .GroupBy(r => r.Finding.Owner).ToDictionary(g => g.Key, g => g.Count());
        bool Confirmed(RemovalTarget owner) => operations.TryGetValue(owner, out var operation)
            && !otherKeptOperations.Contains(operation) && otherErased.GetValueOrDefault(operation) >= expected.GetValueOrDefault(owner);

        var updated = results.Select(r => r.Finding.Target is FileSystemTarget
            ? Update(r, erased, kept)
            : r.Status == RemovalStatus.Quarantined && Confirmed(r.Finding.Owner)
                ? r with { Status = RemovalStatus.DeletedPermanently }
                : r).ToArray();

        // Neither confirmed erased nor among the kept items: the fate is unknown, it counts as kept.
        bool Unknown(RemovalItemResult r) => r.Status == RemovalStatus.Quarantined && (r.Finding.Target is FileSystemTarget target
            ? !kept.Any(s => Within(s, target.Path.Value))
            : !(operations.TryGetValue(r.Finding.Owner, out var operation) && otherKeptOperations.Contains(operation)));

        // Bytes moved by a finding that is not "deleted" (waiting for the boot, partial) but whose moved files are all gone.
        bool Gone(RemovalItemResult r) => r.Status != RemovalStatus.DeletedPermanently && r.Finding.Target is FileSystemTarget target
            && erased.Any(s => Within(s, target.Path.Value))
            && !kept.Any(s => Within(s, target.Path.Value) && !waiting.Contains(s));

        // Per target: every program of a batch reports its own numbers (F-076 FR-11).
        var erasure = operations.Keys.Concat(updated.Select(r => r.Finding.Owner)).Distinct().ToDictionary(owner => owner, owner =>
        {
            var own = updated.Where(r => r.Finding.Owner == owner).ToList();
            var (stays, later) = operations.TryGetValue(owner, out var operation)
                ? (keptItems.GetValueOrDefault(operation), afterReboot.GetValueOrDefault(operation))
                : (0, 0);
            var held = operations.TryGetValue(owner, out var id) ? id : (Guid?)null;
            return new ErasureTotals(stays + own.Count(Unknown), later, own.Where(Gone).Sum(r => r.MovedBytes),
                held is { } key ? keptBytes.GetValueOrDefault(key) : 0, held);
        });
        return (erasure, updated);
    }

    private static RemovalItemResult Update(RemovalItemResult result, List<string> erased, List<string> kept) =>
        result.Status == RemovalStatus.Quarantined && result.Finding.Target is FileSystemTarget target
        && erased.Any(s => Within(s, target.Path.Value)) && !kept.Any(s => Within(s, target.Path.Value))
            ? result with { Status = RemovalStatus.DeletedPermanently }
            : result;

    private static bool Within(string source, string path) => source.Equals(path, StringComparison.OrdinalIgnoreCase)
        || source.StartsWith(path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every object of the slot (identity survives the rename) is the one recorded at the same original path.</summary>
    private static bool Consented(IFileSystem files, QuarantineItem item,
        IReadOnlyDictionary<string, FileObjectIdentity> consented, ILogger log, CancellationToken token)
    {
        if (item.Slot is not { } slot || !QuarantineLayout.IsValidSlot(slot))
        {
            return false;
        }

        try
        {
            var root = QuarantineLayout.Join(QuarantineLayout.RecordFolderOf(item.ManifestPath), slot);
            var pending = new Stack<FileSystemEntry>();
            if (files.GetQuarantineSource(root) is not { } start)
            {
                return false;
            }

            pending.Push(start);
            while (pending.TryPop(out var entry))
            {
                if (token.IsCancellationRequested)
                {
                    return false; // "Stop": an item that is not checked to the end is kept
                }
                var original = item.Source + entry.Path[root.Length..];
                if (!consented.TryGetValue(original, out var seen) || files.GetQuarantineSourceIdentity(entry.Path) is not { } now
                    || now.VolumeSerialNumber != seen.VolumeSerialNumber || now.FileId != seen.FileId)
                {
                    log.LogWarning("Removal: {Path} is not in the record of the consent; its quarantine item is kept.", original);
                    return false;
                }

                if (entry.IsDirectory && !entry.IsReparsePoint)
                {
                    foreach (var child in files.ListQuarantineSource(entry.Path))
                    {
                        pending.Push(child);
                    }
                }
            }

            return true;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogWarning(e, "Removal: the quarantine item of {Source} cannot be checked; it is kept.", item.Source);
            return false;
        }
    }
}
