namespace Uninstaller.Core.Quarantine;

/// <summary>F-041 FR-4/FR-5: how the purge of one item ended.</summary>
[DisplayEnum]
public enum QuarantinePurgeStatus
{
    /// <summary>The slot is gone (deleted now, or it was already gone), <c>Purged</c> is in the manifest and the journal.</summary>
    Purged,

    /// <summary>An object in the slot is in use: nothing is recorded, the item stays "in quarantine" (a later run retries).</summary>
    Busy,

    /// <summary>The record or the slot does not look as the layout says (FR-4): nothing was deleted.</summary>
    Corrupt,

    /// <summary>Not eligible (FR-3): not "in quarantine", pending, untrusted/damaged record, untrusted root, record in use.</summary>
    Skipped,

    /// <summary>Another I/O failure while checking or deleting: the item stays "in quarantine".</summary>
    Failed,

    /// <summary>The slot was deleted but <c>Purged</c> could not be written to the manifest: the run must stop (FR-5).</summary>
    ManifestWriteFailed,

    /// <summary>The slot was deleted and <c>Purged</c> written, but the journal refused the entry: the run must stop (FR-5).</summary>
    JournalFailed,
}

/// <summary>Result of <see cref="IQuarantineStore.PurgeItemAsync"/>. <paramref name="FreedBytes"/> — the size from Planned
/// (only for <see cref="QuarantinePurgeStatus.Purged"/>); <paramref name="Detail"/> — a short diagnostic code, never UI text.</summary>
public sealed record QuarantinePurgeItemResult(QuarantinePurgeStatus Status, long FreedBytes = 0, string? Detail = null)
{
    public bool IsPurged => Status == QuarantinePurgeStatus.Purged;

    /// <summary>FR-5: the caller must not delete anything else in this run.</summary>
    public bool StopsRun => Status is QuarantinePurgeStatus.ManifestWriteFailed or QuarantinePurgeStatus.JournalFailed;
}

/// <summary>FR-7: what a run did. <paramref name="Skipped"/> counts records/items passed over by the FR-3 rules.</summary>
public sealed record QuarantinePurgeReport(
    int ItemsPurged, int RecordsRemoved, long FreedBytes, int Skipped, int Busy, int Errors, bool Stopped, bool Cancelled)
{
    public static QuarantinePurgeReport Empty { get; } = new(0, 0, 0, 0, 0, 0, false, false);
}

/// <summary>Journal/manifest reason of a purge (journal data "reason").</summary>
public static class QuarantinePurgeReasons
{
    /// <summary>F-041: the record is older than the retention period.</summary>
    public const string Age = "age";

    /// <summary>P-77: the file quarantine is switched off - that setting is the user's consent, nothing is asked: the removal erases
    /// what it has just moved.</summary>
    public const string UserChoice = "userChoice";

    /// <summary>P-77: a file of such a removal that Windows moved at the next boot, erased by the following start of the app.</summary>
    public const string AfterReboot = "userChoiceReboot";

    /// <summary>F-042: the size limit.</summary>
    public const string Limit = "limit";

    /// <summary>F-043: the user chose it.</summary>
    public const string Manual = "manual";
}

/// <summary>F-042 FR-4: why the size limit could not be reached (several may apply).</summary>
[Flags]
public enum QuarantineLimitBlockers
{
    None = 0,

    /// <summary>Records younger than 24 hours are never purged by the limit.</summary>
    FreshRecords = 1,

    /// <summary>Untrusted/damaged/no-header/incompatible records, untrusted roots, records in use: counted, never purged.</summary>
    UntrustedRecords = 2,

    /// <summary>Items that are skipped (pending reboot, unfinished, busy) and stay.</summary>
    SkippedItems = 4,

    /// <summary>I/O or manifest/journal errors, or the run stopped or was cancelled.</summary>
    Errors = 8,
}

/// <summary>The result of a limit run. <paramref name="Ran"/> false — another run was in progress or the settings are not loaded (nothing done).
/// Sizes come from the manifests (Planned of items "in quarantine" and "pending reboot"; negative as 0), not from the disk; they include
/// untrusted records, but only trusted ones decide whether anything is purged.</summary>
public sealed record QuarantineLimitReport(
    bool Ran, long LimitBytes, long SizeBeforeBytes, long SizeAfterBytes, QuarantinePurgeReport Purge, QuarantineLimitBlockers Blockers)
{
    /// <summary>The size is within the limit after the run ("limit not reached" otherwise, see <see cref="Blockers"/>).</summary>
    public bool LimitReached => Ran && SizeAfterBytes <= LimitBytes;

    public static QuarantineLimitReport NotRun { get; } = new(false, 0, 0, 0, QuarantinePurgeReport.Empty, QuarantineLimitBlockers.None);
}
