namespace Uninstaller.Core.Quarantine;

/// <summary>The quarantine store (F-038): sessions for removal targets, the list of records, the startup reconciliation.</summary>
public interface IQuarantineStore
{
    /// <summary>FR-7. Nothing is written until the first Plan; one session per removal target.</summary>
    QuarantineSession OpenSession(QuarantineSessionInfo info);

    /// <summary>FR-13–FR-15: reads manifests only; creates nothing, changes nothing. Off the calling thread.</summary>
    Task<IReadOnlyList<QuarantineRecord>> EnumerateAsync(CancellationToken cancellationToken = default);

    /// <summary>FR-16–FR-19: the first call starts it, later calls return the same task; never faults (errors are logged).
    /// F-040–F-043 await it before touching a record.</summary>
    Task<QuarantineReconcileReport> ReconcileAsync();

    /// <summary>Restored/Purged (F-040–F-043) for an item from EnumerateAsync; IncompatibleVersion → NotAppendable. Null = written.</summary>
    Task<QuarantineFailure?> AppendAsync(QuarantineItem item, QuarantineOutcome outcome, string? reasonCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// F-041 FR-4/FR-5, the shared purge mechanism (F-042, F-043 call it too): permanently deletes the slot of ONE item "in quarantine",
    /// then writes Purged to the manifest, then to the journal (<paramref name="reasonCode"/>: <see cref="QuarantinePurgeReasons"/>).
    /// An operation whose removal is still running is refused; a finished one of this run is purged only with the reason
    /// <see cref="QuarantinePurgeReasons.Manual"/> or <see cref="QuarantinePurgeReasons.UserChoice"/>.
    /// Decided from freshly read data; never deletes outside the slot, never follows a link. Never throws for a refusal — see the status.
    /// The caller stops its run when <see cref="QuarantinePurgeItemResult.StopsRun"/>. Await <see cref="ReconcileAsync"/> first.
    /// </summary>
    Task<QuarantinePurgeItemResult> PurgeItemAsync(QuarantineItem item, string reasonCode, CancellationToken cancellationToken = default);

    /// <summary>P-77: erases the files waiting since a removal with the file quarantine switched off, once their move at the boot is
    /// proved and their size and write time are still the recorded ones. <see cref="QuarantinePurgeReport.Stopped"/>: a purge could
    /// not be recorded (S-18). Never faults.</summary>
    Task<QuarantinePurgeReport> PurgeAfterRebootAsync(CancellationToken cancellationToken = default);

    /// <summary>P-77: <see cref="PurgeItemAsync"/> for many items, one read of each manifest. <paramref name="allow"/> is asked right
    /// before a deletion; <paramref name="report"/> gets every attempted item at once, an item not reported was not touched.
    /// Ends on cancellation (no exception) and after a result with <see cref="QuarantinePurgeItemResult.StopsRun"/>.</summary>
    Task PurgeItemsAsync(IReadOnlyList<QuarantineItem> items, string reasonCode, Func<QuarantineItem, bool> allow,
        Action<QuarantineItem, QuarantinePurgeItemResult> report, CancellationToken cancellationToken = default);

    /// <summary>F-041 FR-1–FR-3, FR-6, FR-7: purges the items of records older than the retention period (settings). One run at a time
    /// (a second call returns an empty report); cancellation ends it between items (<see cref="QuarantinePurgeReport.Cancelled"/>).</summary>
    Task<QuarantinePurgeReport> PurgeExpiredAsync(CancellationToken cancellationToken = default);

    /// <summary>F-042 FR-1–FR-5: while the total size of the records (manifests) exceeds the limit (settings), purges the oldest
    /// whole record first (reason <c>limit</c>); records younger than 24 h, untrusted and in-use records are never purged.
    /// Shares the one-run-at-a-time rule with <see cref="PurgeExpiredAsync"/> (a second call returns <see cref="QuarantineLimitReport.NotRun"/>).</summary>
    Task<QuarantineLimitReport> PurgeOverLimitAsync(CancellationToken cancellationToken = default);

    /// <summary>F-043 FR-3/FR-5: the operation is live in this run (its removal has not finished)
    /// or is being restored: nothing may be restored or purged. Cheap, in memory.</summary>
    bool IsOperationLive(Guid operationId);

    /// <summary>F-043 FR-9 ("remove the record"): removes only the empty shell (manifest and empty slot folders) of a record whose items are
    /// all restored, purged, deleted permanently or gone. Decided from freshly read data under the purge reservation; false — nothing
    /// removed (items alive, record in use or not trusted, foreign content). Never throws for a refusal.</summary>
    Task<bool> RemoveFinishedRecordAsync(Guid operationId, CancellationToken cancellationToken = default);
}
