using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-041: the one safe way to end the life of a quarantine item (slot deleted for good) and the age-based run on top of it.
/// F-042 (size limit) and F-043 (manual) call <see cref="PurgeItemAsync"/>. Only the slot of a verified record is ever deleted,
/// only with link-free primitives (<see cref="QuarantineTree"/>); the general SafetyGuard is deliberately not used here (the
/// quarantine is protected in it) — the FR-4 checks stand in its place. Everything is decided from data read just now.
/// </summary>
internal sealed class QuarantinePurger(QuarantineStore store)
{
    private readonly SemaphoreSlim _itemGate = new(1, 1);
    private int _running;

    /// <summary>An age or limit run is in progress (F-062 FR-8).</summary>
    internal bool IsRunning => Volatile.Read(ref _running) != 0;

    // ---- the shared mechanism (FR-4, FR-5) ----

    public async Task<QuarantinePurgeItemResult> PurgeItemAsync(QuarantineItem item, string reasonCode, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrEmpty(reasonCode);
        await store.ReconcileAsync().WaitAsync(cancellationToken).ConfigureAwait(false); // FR-1: never before the reconciliation
        var roots = await Task.Run(store.Roots.EnumerationRoots, cancellationToken).ConfigureAwait(false);
        return await PurgeItemAsync(item, reasonCode, roots, cancellationToken).ConfigureAwait(false);
    }

    private async Task<QuarantinePurgeItemResult> PurgeItemAsync(
        QuarantineItem given, string reasonCode, IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        await _itemGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        // S1-1: the operation is reserved atomically against a restore (and another purge) from the first check to the journal entry.
        // Anything but the two exact reasons of a decision of the user counts as automatic (fail closed).
        using var reservation = store.TryBeginPurge(given.OperationId,
            byUser: reasonCode is QuarantinePurgeReasons.Manual or QuarantinePurgeReasons.UserChoice);
        if (reservation is null)
        {
            _itemGate.Release();
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Skipped, Detail: "OperationInUse");
        }

        try
        {
            return await PurgeReservedAsync(given, reasonCode, roots, null, null).ConfigureAwait(false);
        }
        finally
        {
            _itemGate.Release();
        }
    }

    /// <summary>P-77: the same mechanism for many items. The items of one manifest share one reservation and ONE read of the manifest
    /// (the growth is linear); every check of the slot stays per item and Purged and the journal are written after each one.
    /// <paramref name="allow"/> is asked right before the deletion; <paramref name="report"/> gets every attempted item as soon as it
    /// is done - an item that is not reported was not touched. Ends quietly on cancellation and after a result with StopsRun.</summary>
    public async Task PurgeItemsAsync(IReadOnlyList<QuarantineItem> items, string reasonCode, Func<QuarantineItem, bool> allow,
        Action<QuarantineItem, QuarantinePurgeItemResult> report, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentException.ThrowIfNullOrEmpty(reasonCode);
        ArgumentNullException.ThrowIfNull(allow);
        ArgumentNullException.ThrowIfNull(report);
        await store.ReconcileAsync().ConfigureAwait(false);
        var roots = await Task.Run(store.Roots.EnumerationRoots, CancellationToken.None).ConfigureAwait(false);
        foreach (var group in items.GroupBy(i => (i.OperationId, i.ManifestPath)))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            var stopped = false;
            try
            {
                await PurgeManifestAsync(group, reasonCode, roots, allow, (item, result) =>
                {
                    stopped = result.StopsRun;
                    report(item, result);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return; // waiting for another purge when "Stop" came: nothing of this manifest was touched
            }

            if (stopped)
            {
                return;
            }
        }
    }

    /// <summary>The items of ONE manifest under one reservation and one read of it. False: the operation is in use, nothing was
    /// attempted. Ends after a result with StopsRun and, between two items, on cancellation. A restore that starts waiting gets the
    /// record after the current item (P-44 R2-1); the rest is reported as skipped.</summary>
    private async Task<bool> PurgeManifestAsync(IEnumerable<QuarantineItem> items, string reasonCode, IReadOnlyList<string> roots,
        Func<QuarantineItem, bool>? allow, Action<QuarantineItem, QuarantinePurgeItemResult> report, CancellationToken cancellationToken)
    {
        await _itemGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var group = items.ToList();
            using var reservation = store.TryBeginPurge(group[0].OperationId,
                byUser: reasonCode is QuarantinePurgeReasons.Manual or QuarantinePurgeReasons.UserChoice);
            if (reservation is null)
            {
                return false;
            }

            var batch = new Batch();
            foreach (var item in group)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                var result = store.IsRestoreWaiting(item.OperationId)
                    ? new QuarantinePurgeItemResult(QuarantinePurgeStatus.Skipped, Detail: "OperationInUse")
                    : await PurgeReservedAsync(item, reasonCode, roots, batch, allow).ConfigureAwait(false);
                report(item, result);
                if (result.StopsRun)
                {
                    break;
                }
            }

            return true;
        }
        finally
        {
            _itemGate.Release();
        }
    }

    /// <summary>One item, the item gate and the reservation of its operation already held.</summary>
    private async Task<QuarantinePurgeItemResult> PurgeReservedAsync(QuarantineItem given, string reasonCode,
        IReadOnlyList<string> roots, Batch? batch, Func<QuarantineItem, bool>? allow)
    {
        // Everything up to and including the slot deletion is synchronous I/O: off the caller's thread.
        var (prepared, early) = await Task.Run(() => Prepare(given, roots, reasonCode, batch, allow), CancellationToken.None).ConfigureAwait(false);
        if (prepared is null)
        {
            return early!;
        }

        var fresh = prepared.Item;

        // FR-5: the slot first, then Purged in the manifest, then the journal. After this point cancellation is not honoured:
        // the three steps are one unit, or a deleted slot would be left without its record.
        if (await Task.Run(() => DeleteSlot(prepared.SlotPath), CancellationToken.None).ConfigureAwait(false) is { } failed)
        {
            return failed;
        }

        QuarantineFailure? failure;
        try
        {
            failure = batch is null
                ? await store.AppendAsync(fresh, QuarantineOutcome.Purged, reasonCode, CancellationToken.None).ConfigureAwait(false)
                : await Task.Run(() => store.AppendPurgedInBatch(fresh, reasonCode, ref batch.Terminated), CancellationToken.None).ConfigureAwait(false);
        }
        catch (ArgumentException e)
        {
            // The manifest was replaced between the checks and the write: the item is not in it any more (contract: no throw).
            store.Logger.LogError(e, "Quarantine: item {Number} vanished from {Manifest} before Purged was written.", fresh.Number, fresh.ManifestPath);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.ManifestWriteFailed, Detail: "ItemVanished");
        }

        if (failure is { Kind: QuarantineFailureKind.NotAppendable })
        {
            // The state changed under us (restored by another path): nothing is written, the run goes on.
            store.Logger.LogError("Quarantine: item {Number} of {Manifest} is no longer in quarantine; Purged is not written.", fresh.Number, fresh.ManifestPath);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Corrupt, Detail: "StateChanged");
        }

        if (failure is not null)
        {
            store.Logger.LogError(
                "Quarantine: the slot of item {Number} of {Manifest} is deleted but Purged was not written ({Failure}); the run stops.",
                fresh.Number, fresh.ManifestPath, failure.Kind);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.ManifestWriteFailed, Detail: failure.Kind.ToString());
        }

        var journal = JournalEntryOf(fresh, prepared.Program, reasonCode);
        var written = await store.Journal.WriteAsync(journal, CancellationToken.None).ConfigureAwait(false);
        if (!written.Succeeded)
        {
            store.Logger.LogError(
                "Quarantine: the journal cannot record the purge of {Source} ({Error}); the run stops.", fresh.Source, written.Error);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.JournalFailed, fresh.SizeBytes, written.Error.ToString());
        }

        store.Logger.LogInformation(
            "Quarantine: purged item {Number} of operation {Operation} ({Source}), reason {Reason}.", fresh.Number, fresh.OperationId, fresh.Source, reasonCode);
        return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Purged, fresh.SizeBytes);
    }

    /// <summary>FR-3, FR-4 checks on fresh data. Either the verified item (with its program) or the reason not to touch anything.</summary>
    private (Prepared? Prepared, QuarantinePurgeItemResult? Early) Prepare(
        QuarantineItem given, IReadOnlyList<string> roots, string reasonCode, Batch? batch, Func<QuarantineItem, bool>? allow)
    {
        try
        {
            if (!roots.Any(r => SameRoot(r, given.RootPath)))
            {
                return Early(QuarantinePurgeStatus.Skipped, "RootNotListed");
            }

            if (!store.Roots.IsTrustedAsIs(given.RootPath))
            {
                return Early(QuarantinePurgeStatus.Skipped, "RootNotTrusted");
            }

            var recordFolder = QuarantineLayout.Join(given.RootPath, given.OperationId.ToString("D"));
            var manifest = QuarantineLayout.Join(recordFolder, QuarantineLayout.ManifestFileName);
            if (!manifest.Equals(given.ManifestPath, StringComparison.OrdinalIgnoreCase))
            {
                return Early(QuarantinePurgeStatus.Corrupt, "ManifestPathMismatch");
            }

            ManifestReadResult read;
            try
            {
                // P-77: a batch reads the manifest once; the reservation keeps the other writers of the operation out - all but the
                // marking of records untrusted (a weakened root being secured), after which it is read again.
                var marks = store.Roots.UntrustedMarks;
                if (batch is not null && batch.Marks != marks)
                {
                    batch.Read = null;
                }

                read = batch?.Read ?? ManifestReader.Read(store.Files.ReadAllBytes(manifest), given.OperationId, given.RootPath, manifest);
                if (batch is { Read: null })
                {
                    batch.Read = read;
                    batch.Marks = marks;
                    batch.Items = read.Part.Items.GroupBy(i => i.Number).ToDictionary(g => g.Key, g => g.First());
                }
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
            {
                return Early(QuarantinePurgeStatus.Skipped, "ManifestMissing");
            }

            if (read.Part.Flags != QuarantineRecordFlags.None || read.Header is null)
            {
                return Early(QuarantinePurgeStatus.Skipped, "Record." + read.Part.Flags);
            }

            // In a batch an item is taken once: after it the cached state of the item is stale.
            var item = batch is null ? read.Part.Items.FirstOrDefault(i => i.Number == given.Number)
                : batch.Items.Remove(given.Number, out var cached) ? cached : null;
            if (item is null)
            {
                return Early(QuarantinePurgeStatus.Corrupt, "ItemMissing");
            }

            // F-053: pending and unfinished items belong to their own rules.
            // P-77: the one exception - a marked item whose move at the boot is proved, for the one reason of that run.
            var afterReboot = reasonCode == QuarantinePurgeReasons.AfterReboot;
            if (item.State != QuarantineItemState.InQuarantine || item.ReasonCode is not null
                || (afterReboot ? !PendingMarker.IsEraseMarked(item) : PendingMarker.IsMarked(item)))
            {
                return Early(QuarantinePurgeStatus.Skipped, "NotInQuarantine." + item.State);
            }

            if (SlotPathOf(item, recordFolder) is not { } slotPath)
            {
                return Early(QuarantinePurgeStatus.Corrupt, "SlotNotOfLayout");
            }

            // Ancestors of the slot: the record folder and the folder of the kind are plain directories (links are never walked).
            if (store.Files.GetEntry(recordFolder) is not { IsDirectory: true, IsReparsePoint: false })
            {
                return Early(QuarantinePurgeStatus.Corrupt, "RecordFolderNotPlain");
            }

            var kindFolder = slotPath[..slotPath.LastIndexOf('\\')];
            if (store.Files.GetEntry(kindFolder) is { } folder && (!folder.IsDirectory || folder.IsReparsePoint))
            {
                return Early(QuarantinePurgeStatus.Corrupt, "SlotFolderNotPlain");
            }

            if (afterReboot && !(PendingMarker.TryRead(item, out _, out var volume, out var fileId)
                    && PendingMarker.Matches(store.Files.GetQuarantineSourceIdentity(slotPath), volume, fileId)))
            {
                return Early(QuarantinePurgeStatus.Skipped, "SlotNotTheMovedFile");
            }

            // P-77: an installer may rewrite the file in place before the boot; NTFS keeps the FileId then.
            if (afterReboot && !PendingMarker.SameContent(item, store.Files.GetQuarantineSource(slotPath)))
            {
                return Early(QuarantinePurgeStatus.Skipped, "SlotFileChanged");
            }

            if (allow is not null && !allow(item))
            {
                return Early(QuarantinePurgeStatus.Skipped, "NotAllowed");
            }

            return (new Prepared(item, read.Header.Info.Program, slotPath), null);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            store.Logger.LogWarning(e, "Quarantine: item {Number} of {Manifest} cannot be checked for purging: {Reason}", given.Number, given.ManifestPath, e.Message);
            return Early(QuarantinePurgeStatus.Failed, "CheckFailed");
        }
    }

    /// <summary>The slot as a full path if it is of the layout form of the kind of the item; else null (FR-4).</summary>
    private static string? SlotPathOf(QuarantineItem item, string recordFolder)
    {
        if (item.Slot is not { } slot || !QuarantineLayout.IsValidSlot(slot) || QuarantineLayout.SlotKindOf(item.Kind) is not { } kind
            || !slot.StartsWith(QuarantineLayout.SlotFolder(kind) + "\\", StringComparison.Ordinal))
        {
            return null;
        }

        return QuarantineLayout.Join(recordFolder, slot);
    }

    /// <summary>Null — the slot is gone (deleted now or already); otherwise why it is not.</summary>
    private QuarantinePurgeItemResult? DeleteSlot(string slotPath)
    {
        try
        {
            QuarantineTree.Delete(store.Files, slotPath);
            return null;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.Busy)
        {
            store.Logger.LogInformation("Quarantine: the slot {Slot} is in use; it is purged in a later run.", slotPath);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Busy, Detail: "Busy");
        }
        catch (SystemIoException e) when (e.Kind is IoErrorKind.LinkInPath or IoErrorKind.WrongEntryType)
        {
            store.Logger.LogError(e, "Quarantine: the slot {Slot} changed under the purge ({Reason}); the item stays.", slotPath, e.Message);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Corrupt, Detail: e.Kind.ToString());
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            store.Logger.LogWarning(e, "Quarantine: the slot {Slot} cannot be deleted: {Reason}", slotPath, e.Message);
            return new QuarantinePurgeItemResult(QuarantinePurgeStatus.Failed, Detail: (e as SystemIoException)?.Kind.ToString());
        }
    }

    private static JournalEntry JournalEntryOf(QuarantineItem item, QuarantineProgram? program, string reasonCode) => new(JournalActionKind.PurgedFromQuarantine, JournalResult.Ok)
    {
        OperationId = item.OperationId,
        Program = program is null ? null : new JournalProgram(program.Name, program.Version, program.Publisher),
        Target = new JournalTarget(QuarantineStore.TargetType(item.Kind), item.Source, item.ValueName),
        Data = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["reason"] = reasonCode,
            ["size"] = item.SizeBytes.ToString(CultureInfo.InvariantCulture),
        },
    };

    /// <summary>F-043: the record is read afresh by id; the shell is removed under the same reservation as a purge of an item.</summary>
    public async Task<bool> RemoveFinishedRecordAsync(Guid operationId, CancellationToken cancellationToken)
    {
        await store.ReconcileAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        var roots = await Task.Run(store.Roots.EnumerationRoots, cancellationToken).ConfigureAwait(false);
        using var reservation = store.TryBeginPurge(operationId, byUser: true); // only the screen asks for it (the runs have their own path)
        if (reservation is null)
        {
            return false;
        }

        // Read inside the reservation: a restore cannot start between the read and the removal.
        var record = (await store.EnumerateAsync(cancellationToken).ConfigureAwait(false)).SingleOrDefault(r => r.OperationId == operationId);
        return record is not null && await Task.Run(() => RemoveIfFinished(record, roots), CancellationToken.None).ConfigureAwait(false);
    }

    // ---- P-77: what was waiting for the reboot ----

    /// <summary>Erases the files of switched-off-quarantine removals that the reconciliation proved moved. Never faults; anything
    /// unreadable or doubtful stays.</summary>
    public async Task<QuarantinePurgeReport> RunAfterRebootAsync(CancellationToken cancellationToken)
    {
        var purged = 0;
        var stopped = false;
        try
        {
            await store.ReconcileAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            var records = await store.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            var roots = await Task.Run(store.Roots.EnumerationRoots, cancellationToken).ConfigureAwait(false);
            foreach (var record in records.Where(r => r.Header is not null && r.Flags == QuarantineRecordFlags.None))
            {
                var any = false;
                var marked = record.Parts.SelectMany(p => p.Items).Where(i => i.Kind == QuarantineItemKind.File
                    && i.State == QuarantineItemState.InQuarantine && PendingMarker.IsEraseMarked(i));
                foreach (var manifest in marked.GroupBy(i => i.ManifestPath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await PurgeManifestAsync(manifest, QuarantinePurgeReasons.AfterReboot, roots, null, (_, result) =>
                    {
                        stopped |= result.StopsRun;
                        if (result.IsPurged)
                        {
                            any = true;
                            purged++;
                        }
                    }, cancellationToken).ConfigureAwait(false);
                    if (stopped)
                    {
                        return Report(); // S-18: what cannot be recorded is not deleted any further
                    }
                }

                if (any)
                {
                    await RemoveShellReservedAsync(record, roots).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // the app is closing
        }
#pragma warning disable CA1031 // Fire-and-forget at startup: whatever was not erased stays in quarantine.
        catch (Exception e)
#pragma warning restore CA1031
        {
            store.Logger.LogError(e, "Quarantine: erasing after the reboot stopped: {Reason}", e.Message);
        }

        return Report();

        QuarantinePurgeReport Report() => QuarantinePurgeReport.Empty with { ItemsPurged = purged, Stopped = stopped };
    }

    // ---- the age run (FR-1 – FR-3, FR-6, FR-7) ----

    public async Task<QuarantinePurgeReport> RunExpiredAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            store.Logger.LogInformation("Quarantine: a purge run is already in progress.");
            return QuarantinePurgeReport.Empty;
        }

        var tally = new RunTally();
        var cancelled = false;
        try
        {
            if (RetentionDays() is not { } days)
            {
                return QuarantinePurgeReport.Empty;
            }

            await store.ReconcileAsync().WaitAsync(cancellationToken).ConfigureAwait(false); // FR-1: never before the reconciliation
            var period = TimeSpan.FromDays(days);
            var records = await store.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            var roots = await Task.Run(store.Roots.EnumerationRoots, cancellationToken).ConfigureAwait(false);
            var now = store.Time.GetUtcNow();
            foreach (var record in records)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsEligible(record, now, period, roots, out var skipReason))
                {
                    if (skipReason is not null)
                    {
                        tally.Skipped++;
                        store.Logger.LogInformation("Quarantine: record {Operation} is not purged by age: {Reason}.", record.OperationId, skipReason);
                    }

                    continue;
                }

                if (!await PurgeRecordAsync(record, QuarantinePurgeReasons.Age, roots, tally, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
#pragma warning disable CA1031 // A purge run never faults (the scheduler is fire-and-forget): any failure is logged and the run ends.
        catch (Exception e)
#pragma warning restore CA1031
        {
            tally.Errors++;
            store.Logger.LogError(e, "Quarantine: the purge run stopped: {Reason}", e.Message);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }

        var report = tally.ToReport(cancelled);
        store.Logger.LogInformation("Quarantine: purge run done: {Report}.", report);
        return report;
    }

    // ---- the size-limit run (F-042) ----

    private static readonly TimeSpan FreshProtection = TimeSpan.FromHours(24);

    public async Task<QuarantineLimitReport> RunOverLimitAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            store.Logger.LogInformation("Quarantine: a purge run is already in progress.");
            return QuarantineLimitReport.NotRun;
        }

        var tally = new RunTally();
        var ineligible = 0;
        long limit = 0, untrustedBytes = 0, before = long.MaxValue, size = long.MaxValue; // MaxValue: the size is unknown (the run failed early)
        var cancelled = false;
        var blockers = QuarantineLimitBlockers.None;
        try
        {
            if (LimitBytes() is not { } configured)
            {
                return QuarantineLimitReport.NotRun;
            }

            limit = configured;
            await store.ReconcileAsync().WaitAsync(cancellationToken).ConfigureAwait(false); // FR-1 / AC-10
            var records = await store.EnumerateAsync(cancellationToken).ConfigureAwait(false);
            var roots = await Task.Run(store.Roots.EnumerationRoots, cancellationToken).ConfigureAwait(false);
            var now = store.Time.GetUtcNow();

            // FR-2: the decision "over the limit" rests only on the records this run may purge (trusted, in trusted roots); the size of
            // the others (untrusted, damaged, in use) is only reported - it is not verified and must never cause a permanent deletion.
            var candidates = new List<QuarantineRecord>();
            size = 0;
            foreach (var record in records)
            {
                var bytes = record.TotalBytes; // negative sizes in a manifest count as 0
                if (!IsEligible(record, now, TimeSpan.MinValue, roots, out var skipReason))
                {
                    untrustedBytes += bytes;
                    blockers |= QuarantineLimitBlockers.UntrustedRecords;
                    ineligible++;
                    store.Logger.LogInformation("Quarantine: record {Operation} is not purged by the limit: {Reason}.", record.OperationId, skipReason);
                    continue;
                }

                size += bytes;
                if (record.CountByState.GetValueOrDefault(QuarantineItemState.PendingReboot) > 0)
                {
                    blockers |= QuarantineLimitBlockers.SkippedItems;
                }

                if (record.CountByState.GetValueOrDefault(QuarantineItemState.InQuarantine) == 0)
                {
                    continue;
                }

                if (now - record.Header!.StartedUtc < FreshProtection)
                {
                    blockers |= QuarantineLimitBlockers.FreshRecords; // FR-4
                }
                else
                {
                    candidates.Add(record);
                }
            }

            before = size + untrustedBytes;
            // FR-3: the oldest header time first; the same time — by operationId.
            candidates.Sort((a, b) =>
            {
                var byTime = a.Header!.StartedUtc.CompareTo(b.Header!.StartedUtc);
                return byTime != 0 ? byTime : a.OperationId.CompareTo(b.OperationId);
            });

            foreach (var record in candidates)
            {
                if (size - tally.FreedBytes <= limit) // FR-5: by Planned, not by the disk
                {
                    break;
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (!await PurgeRecordAsync(record, QuarantinePurgeReasons.Limit, roots, tally, cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
#pragma warning disable CA1031 // A purge run never faults (the scheduler is fire-and-forget): any failure is logged and the run ends.
        catch (Exception e)
#pragma warning restore CA1031
        {
            tally.Errors++;
            store.Logger.LogError(e, "Quarantine: the limit purge stopped: {Reason}", e.Message);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }

        if (tally.Busy > 0 || tally.Skipped > 0)
        {
            blockers |= QuarantineLimitBlockers.SkippedItems;
        }

        if (tally.Errors > 0 || tally.Stopped || cancelled)
        {
            blockers |= QuarantineLimitBlockers.Errors;
        }

        var total = size == long.MaxValue ? long.MaxValue : size - tally.FreedBytes + untrustedBytes;
        tally.Skipped += ineligible;
        var report = new QuarantineLimitReport(
            true, limit, before, total, tally.ToReport(cancelled),
            total <= limit ? QuarantineLimitBlockers.None : blockers);
        store.Logger.LogInformation("Quarantine: limit purge done: {Report}.", report);
        return report;
    }

    /// <summary>One record of a run: only its "in quarantine" items, one by one (F-041 FR-3), then what the shell left. False = the run must stop.</summary>
    private async Task<bool> PurgeRecordAsync(QuarantineRecord record, string reason, IReadOnlyList<string> roots, RunTally tally, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var items = record.Parts.SelectMany(p => p.Items).Where(i => i.State == QuarantineItemState.InQuarantine);
        foreach (var manifest in items.GroupBy(i => i.ManifestPath))
        {
            if (!await PurgeManifestAsync(manifest, reason, roots, null, Count, cancellationToken).ConfigureAwait(false))
            {
                tally.Skipped += manifest.Count();
                store.Logger.LogInformation("Quarantine: record {Operation} is skipped: {Reason}.", record.OperationId, "OperationInUse");
            }

            if (tally.Stopped)
            {
                return false;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (await RemoveShellReservedAsync(record, roots).ConfigureAwait(false))
        {
            tally.Removed++;
        }

        return true;

        void Count(QuarantineItem item, QuarantinePurgeItemResult result)
        {
            switch (result.Status)
            {
                case QuarantinePurgeStatus.Purged:
                    tally.Purged++;
                    tally.FreedBytes += Math.Max(0, result.FreedBytes);
                    break;
                case QuarantinePurgeStatus.Busy:
                    tally.Busy++;
                    break;
                case QuarantinePurgeStatus.Skipped:
                    tally.Skipped++;
                    store.Logger.LogInformation("Quarantine: item {Number} of {Operation} is skipped: {Reason}.", item.Number, item.OperationId, result.Detail);
                    break;
                default:
                    tally.Errors++;
                    break;
            }

            tally.Stopped |= result.StopsRun;
        }
    }

    /// <summary>P-77: what one batch over one manifest keeps between its items.</summary>
    private sealed class Batch
    {
        public ManifestReadResult? Read;

        public Dictionary<int, QuarantineItem> Items = [];

        public bool Terminated;

        public int Marks;
    }

    /// <summary>The counters of one run.</summary>
    private sealed class RunTally
    {
        public int Purged { get; set; }

        public int Removed { get; set; }

        public long FreedBytes { get; set; }

        public int Skipped { get; set; }

        public int Busy { get; set; }

        public int Errors { get; set; }

        public bool Stopped { get; set; }

        public QuarantinePurgeReport ToReport(bool cancelled) => new(Purged, Removed, FreedBytes, Skipped, Busy, Errors, Stopped, cancelled);
    }

    private long? LimitBytes()
    {
        try
        {
            return store.Settings.Current.QuarantineLimitBytes; // FR-3: the value in force right now (AC-8)
        }
        catch (InvalidOperationException e)
        {
            store.Logger.LogWarning(e, "Quarantine: the settings are not loaded; the limit purge does not run.");
            return null;
        }
    }

    private int? RetentionDays()
    {
        try
        {
            return store.Settings.Current.QuarantineRetentionDays;
        }
        catch (InvalidOperationException e)
        {
            store.Logger.LogWarning(e, "Quarantine: the settings are not loaded; the age purge does not run.");
            return null;
        }
    }

    /// <summary>FR-2, FR-3 on the enumerated record. <paramref name="skipReason"/> is null for the quiet case (not old enough).</summary>
    private bool IsEligible(QuarantineRecord record, DateTimeOffset now, TimeSpan period, IReadOnlyList<string> roots, out string? skipReason)
    {
        skipReason = null;
        if (record.Header is not { } header)
        {
            skipReason = "NoHeader";
            return false;
        }

        // A header time in the future is an age of zero (FR-2); with a retention of at least a day it is never old enough.
        if (now - header.StartedUtc < period)
        {
            return false;
        }

        if (record.Flags != QuarantineRecordFlags.None)
        {
            skipReason = "Flags." + record.Flags;
            return false;
        }

        if (store.IsOperationBusy(record.OperationId))
        {
            skipReason = "OperationInUse";
            return false;
        }

        // FR-3 (R1-6): a record with a part in a root that is not trusted as it is, is skipped as a whole.
        if (record.Parts.Any(p => !roots.Any(r => SameRoot(r, p.RootPath)) || !store.Roots.IsTrustedAsIs(p.RootPath)))
        {
            skipReason = "RootNotTrusted";
            return false;
        }

        return true;
    }

    // ---- the end of a record (FR-6) ----

    /// <summary>P-44 R2-2: the shell is removed under the same reservation as a purge of an item; refused (false) while the operation is in use.</summary>
    private async Task<bool> RemoveShellReservedAsync(QuarantineRecord record, IReadOnlyList<string> roots)
    {
        using var reservation = store.TryBeginPurge(record.OperationId);
        return reservation is not null && await Task.Run(() => RemoveIfFinished(record, roots), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>True — the record folders were removed. Only a shell is removed: the manifest and empty folders of the kinds.</summary>
    private bool RemoveIfFinished(QuarantineRecord record, IReadOnlyList<string> roots)
    {
        try
        {
            var folders = new List<string>();
            foreach (var part in record.Parts)
            {
                if (!roots.Any(r => SameRoot(r, part.RootPath)) || !store.Roots.IsTrustedAsIs(part.RootPath))
                {
                    return false;
                }

                var folder = QuarantineLayout.Join(part.RootPath, record.OperationId.ToString("D"));
                var manifest = QuarantineLayout.Join(folder, QuarantineLayout.ManifestFileName);
                var read = ManifestReader.Read(store.Files.ReadAllBytes(manifest), record.OperationId, part.RootPath, manifest);
                if (read.Part.Flags != QuarantineRecordFlags.None || read.Header is null
                    || read.Part.Items.Any(i => !IsDead(i, folder)) || !IsShell(folder))
                {
                    return false;
                }

                folders.Add(folder);
            }

            foreach (var folder in folders)
            {
                RemoveShell(folder);
            }

            store.Logger.LogInformation("Quarantine: record {Operation} has no items left; its folder is removed.", record.OperationId);
            return folders.Count > 0;
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            store.Logger.LogWarning(e, "Quarantine: the record {Operation} cannot be removed: {Reason}", record.OperationId, e.Message);
            return false;
        }
    }

    /// <summary>"Not alive": purged, restored, deleted permanently, or failed without a slot on disk.</summary>
    private bool IsDead(QuarantineItem item, string recordFolder) => item.State switch
    {
        QuarantineItemState.Purged or QuarantineItemState.Restored or QuarantineItemState.DeletedPermanently => true,
        QuarantineItemState.Failed => item.Slot is null || store.Files.GetEntry(QuarantineLayout.Join(recordFolder, item.Slot)) is null,
        _ => false,
    };

    private bool IsShell(string folder)
    {
        if (store.Files.GetEntry(folder) is not { IsDirectory: true, IsReparsePoint: false })
        {
            return false;
        }

        foreach (var child in store.Files.EnumerateDirectory(folder))
        {
            if (child is { IsDirectory: false, IsReparsePoint: false }
                && (child.Name.Equals(QuarantineLayout.ManifestFileName, StringComparison.OrdinalIgnoreCase)
                    || child.Name.Equals(QuarantineLayout.ManifestFileName + ".tmp", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (child is not { IsDirectory: true, IsReparsePoint: false } || !IsKindFolder(child.Name)
                || store.Files.EnumerateDirectory(child.Path).Count > 0)
            {
                return false;
            }
        }

        return true;
    }

    private void RemoveShell(string folder)
    {
        foreach (var child in store.Files.EnumerateDirectory(folder))
        {
            if (child.IsDirectory)
            {
                store.Files.DeleteEmptyDirectory(child.Path);
            }
            else if (child.Name.Equals(QuarantineLayout.ManifestFileName + ".tmp", StringComparison.OrdinalIgnoreCase))
            {
                store.Files.DeleteFile(child.Path); // our own leftover of an atomic manifest write
            }
        }

        // R1-3: the manifest goes only when nothing else is left, so a failure never leaves a folder without its manifest.
        if (store.Files.EnumerateDirectory(folder).Any(c => !c.Name.Equals(QuarantineLayout.ManifestFileName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new SystemIoException(IoErrorKind.DirectoryNotEmpty, folder, "The record folder is not an empty shell any more.");
        }

        store.Files.DeleteFile(QuarantineLayout.Join(folder, QuarantineLayout.ManifestFileName));
        store.Files.DeleteEmptyDirectory(folder);
    }

    private static bool IsKindFolder(string name) =>
        Enum.GetValues<QuarantineSlotKind>().Any(k => QuarantineLayout.SlotFolder(k).Equals(name, StringComparison.OrdinalIgnoreCase));

    private static bool SameRoot(string a, string b) =>
        (a.Length > 3 ? a.TrimEnd('\\') : a).Equals(b.Length > 3 ? b.TrimEnd('\\') : b, StringComparison.OrdinalIgnoreCase);

    private static (Prepared?, QuarantinePurgeItemResult?) Early(QuarantinePurgeStatus status, string detail) =>
        (null, new QuarantinePurgeItemResult(status, Detail: detail));

    /// <summary>An item verified against fresh data: the item as now in the manifest and its slot path (never a manifest value as is).</summary>
    private sealed record Prepared(QuarantineItem Item, QuarantineProgram? Program, string SlotPath);
}
