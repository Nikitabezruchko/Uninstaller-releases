using System.Collections.ObjectModel;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>FR-7: how the operation treats its items. JSON: the member name.</summary>
[DisplayEnum]
public enum QuarantineMode
{
    Quarantine,

    /// <summary>F-055: the user explicitly chose to delete permanently (S-12 exception); the registry is still exported.</summary>
    PermanentByUserChoice,
}

/// <summary>Kind of a quarantined item. JSON: the member name; <see cref="Unknown"/> only when reading a code this version does not know.</summary>
[DisplayEnum]
public enum QuarantineItemKind
{
    Unknown,
    File,
    Directory,
    Link,
    RegistryKey,
    RegistryValue,
    Service,
    ScheduledTask,
    FirewallRule,
}

/// <summary>Slot folders (ADR-004 p.2): files\&lt;n&gt;, registry\&lt;n&gt;.reg, services\&lt;n&gt;.json, tasks\&lt;n&gt;.xml, firewall\&lt;n&gt;.json.</summary>
public enum QuarantineSlotKind
{
    Files,
    Registry,
    Services,
    Tasks,
    Firewall,
}

/// <summary>Outcome lines of an item (FR-10). JSON "t": the member name.</summary>
public enum QuarantineOutcome
{
    Moved,
    PendingReboot,
    Failed,
    DeletedPermanently,

    /// <summary>F-039: removing a registry key stopped in the middle of the tree.</summary>
    PartiallyDeleted,
    Restored,
    Purged,

    /// <summary>P-94: a restored item taken out of the list (hidden, or removed again into a new operation). The object is not touched.</summary>
    Dismissed,
}

/// <summary>FR-11: the state of an item = its last outcome line.</summary>
[DisplayEnum]
public enum QuarantineItemState
{
    /// <summary>Planned without an outcome.</summary>
    Incomplete,
    InQuarantine,
    PendingReboot,
    Failed,
    DeletedPermanently,
    PartiallyDeleted,
    Restored,
    Purged,
    Dismissed,
}

/// <summary>Flags of a record or a part, computed when reading (only <see cref="Untrusted"/> comes from a manifest line).</summary>
[Flags]
public enum QuarantineRecordFlags
{
    None = 0,

    /// <summary>An unreadable line not at the end of the manifest.</summary>
    Damaged = 1,

    /// <summary>No readable header: listed, but cannot be restored (F-040).</summary>
    NoHeader = 2,

    /// <summary>The schema is newer than supported: listed, nothing is ever appended.</summary>
    IncompatibleVersion = 4,

    /// <summary>The root had a weakened ACL and was secured: never restored, purged by age/limit (FR-5).</summary>
    Untrusted = 8,
}

/// <summary>Why a quarantine call was refused.</summary>
public enum QuarantineFailureKind
{
    /// <summary>FR-1: removable, network, FAT, read-only, letterless or unknown volume (shown as "skipped: volume not supported").</summary>
    VolumeNotSupported,

    /// <summary>FR-6: the root is unusable (link, file, foreign owner, planted content) or could not be created/secured.</summary>
    QuarantineUnavailable,

    /// <summary>FR-10: the manifest line was not written and flushed; the action must not start.</summary>
    ManifestWriteFailed,

    /// <summary>FR-12: the record has a newer schema; nothing is appended to it.</summary>
    NotAppendable,
}

/// <summary>The program of an operation (header data, never localized). <paramref name="ProgramId"/> — <c>ProgramId.Value</c>.</summary>
public sealed record QuarantineProgram(string Name, string? Version, string? Publisher, string ProgramId);

/// <summary>What the removal target is (FR-7): one session per target, additional targets flagged.</summary>
public sealed record QuarantineSessionInfo(QuarantineProgram Program, bool IsAdditionalTarget, QuarantineMode Mode);

/// <summary>The first line of each part of an operation.</summary>
public sealed record QuarantineHeader(Guid OperationId, QuarantineSessionInfo Info, DateTimeOffset StartedUtc, int SchemaVersion);

/// <summary>One item to register before acting on it. FS kinds: the part on the volume of Source. Others: the part on the
/// system volume (FR-8).</summary>
/// <param name="Kind">Kind of the item (not <see cref="QuarantineItemKind.Unknown"/>).</param>
/// <param name="Source">Full source path or registry key / service name / task path / rule ID, stored as is.</param>
/// <param name="Slot">Slot folder; FS kinds — Files or null (permanent deletion has no slot); other kinds — not Files.</param>
/// <param name="SizeBytes">Size counted into the record (FR-15).</param>
/// <param name="Attributes">Attributes of the source entry.</param>
public sealed record QuarantinePlanRequest(
    QuarantineItemKind Kind, string Source, QuarantineSlotKind? Slot, long SizeBytes, FileAttributes Attributes = 0)
{
    public string? ValueName { get; init; }

    /// <summary>Kind-specific data (registry view, user SID, ...): written into Planned as is.</summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>A registered item: the caller may act on it. <paramref name="SlotPath"/> — where to move it (null: no slot).</summary>
public sealed record QuarantineItemHandle(Guid OperationId, int Number, string ManifestPath, string? SlotPath, string VolumeId);

/// <param name="Kind">Why.</param>
/// <param name="Path">Root (unavailable) or manifest (write failed).</param>
/// <param name="IoError">Category of the underlying error (DiskFull, AccessDenied, ...), if any.</param>
public sealed record QuarantineFailure(QuarantineFailureKind Kind, string? Path = null, IoErrorKind? IoError = null);

/// <summary>Exactly one of <paramref name="Item"/> and <paramref name="Failure"/> is not null; Item = the caller may act.</summary>
public sealed record QuarantinePlanResult(QuarantineItemHandle? Item, QuarantineFailure? Failure);

/// <summary>An item as read from a manifest (FR-11).</summary>
/// <param name="KindCode">The kind code as stored (for an unknown kind).</param>
/// <param name="VolumeId">Serial number of the volume of the part (hex, 16 digits).</param>
/// <param name="Slot">Relative slot ("files\1"), or null.</param>
/// <param name="ReasonCode">Reason of the last outcome (e.g. <see cref="QuarantineReasons.InterruptedNotMoved"/>).</param>
public sealed record QuarantineItem(
    Guid OperationId,
    int Number,
    string ManifestPath,
    string RootPath,
    QuarantineItemKind Kind,
    string KindCode,
    string Source,
    string? ValueName,
    string? VolumeId,
    FileAttributes Attributes,
    long SizeBytes,
    string? Slot,
    IReadOnlyDictionary<string, string> Data,
    QuarantineItemState State,
    string? ReasonCode,
    string? ActualPath = null)
{
    /// <summary>P-94: the fingerprint of a restored file or folder as it was right after the restore; null - none was taken.</summary>
    public string? RestoreProof { get; init; }
}

/// <summary>The result of <see cref="IQuarantineStore.EnumerateAsync"/>.</summary>
/// <param name="isIncomplete">A root, a manifest or the list of roots could not be read: records may be missing.</param>
public sealed class QuarantineListing(IList<QuarantineRecord> records, bool isIncomplete)
    : ReadOnlyCollection<QuarantineRecord>(records)
{
    public bool IsIncomplete { get; } = isIncomplete;
}

/// <summary>The part of an operation in one root (one manifest).</summary>
public sealed record QuarantinePart(string RootPath, string ManifestPath, QuarantineRecordFlags Flags, IReadOnlyList<QuarantineItem> Items)
{
    internal QuarantineHeader? Header { get; init; }
}

/// <summary>A quarantine record: all parts of one operation, grouped by operationId (FR-14, FR-15).</summary>
/// <param name="Header">From the part on the system volume, else from the first part with a header; null — none readable.</param>
public sealed record QuarantineRecord(Guid OperationId, QuarantineHeader? Header, IReadOnlyList<QuarantinePart> Parts)
{
    /// <summary>OR of the flags of the parts.</summary>
    public QuarantineRecordFlags Flags { get; } = Parts.Aggregate(QuarantineRecordFlags.None, (flags, part) => flags | part.Flags);

    /// <summary>Volume roots ("C:\", "D:\") of the parts, distinct, in part order.</summary>
    public IReadOnlyList<string> Volumes { get; } =
        [.. Parts.Select(p => QuarantineLayout.VolumeRootOf(p.RootPath)).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Items per state (states without items are absent).</summary>
    public IReadOnlyDictionary<QuarantineItemState, int> CountByState { get; } =
        Parts.SelectMany(p => p.Items).GroupBy(i => i.State).ToDictionary(g => g.Key, g => g.Count());

    /// <summary>FR-15: sum of the sizes of the items "in quarantine" and "pending reboot".</summary>
    public long TotalBytes { get; } = Parts.SelectMany(p => p.Items)
        .Where(i => i.State is QuarantineItemState.InQuarantine or QuarantineItemState.PendingReboot)
        .Sum(i => Math.Max(0, i.SizeBytes));
}

/// <summary>FR-19: what the startup reconciliation did.</summary>
/// <param name="Checked">Incomplete items looked at.</param>
/// <param name="Moved">Found in the slot → Moved.</param>
/// <param name="NotMoved">Found at the source → Failed InterruptedNotMoved.</param>
/// <param name="NotFound">Nowhere → Failed InterruptedNotFound.</param>
/// <param name="NoRule">No rule for the kind: left incomplete.</param>
/// <param name="SkippedRecords">Parts skipped as a whole (incompatible version, root not trusted as is).</param>
public sealed record QuarantineReconcileReport(int Checked, int Moved, int NotMoved, int NotFound, int NoRule, int SkippedRecords)
{
    public static QuarantineReconcileReport Empty { get; } = new(0, 0, 0, 0, 0, 0);
}

/// <summary>Reason codes of <see cref="QuarantineOutcome.Dismissed"/>.</summary>
public static class DismissReasons
{
    /// <summary>P-94: the user removed the restored entry from the list.</summary>
    public const string Hidden = "Hidden";

    /// <summary>P-94: the restored object went back into quarantine as an item of a new operation.</summary>
    public const string Requarantined = "Requarantined";
}

/// <summary>Reason codes of outcomes written by this feature (data, not UI text).</summary>
public static class QuarantineReasons
{
    /// <summary>FR-17: the item is still at its source — the move did not happen.</summary>
    public const string InterruptedNotMoved = "InterruptedNotMoved";

    /// <summary>FR-17: the item is neither in its slot nor at its source.</summary>
    public const string InterruptedNotFound = "InterruptedNotFound";

    /// <summary>F-039 FR-13: a registry key still exists, but keys of its valid copy are gone — the deletion stopped mid-tree.</summary>
    public const string InterruptedPartiallyDeleted = "InterruptedPartiallyDeleted";

    /// <summary>F-039 FR-6: writing the .reg failed; "." + IoErrorKind is appended ("RegistryBackupWriteFailed.DiskFull").</summary>
    public const string RegistryBackupWriteFailed = "RegistryBackupWriteFailed";

    /// <summary>F-039 FR-7: the written .reg does not read back as the snapshot.</summary>
    public const string RegistryBackupVerificationFailed = "RegistryBackupVerificationFailed";

    /// <summary>F-039 FR-8: nothing was deleted; "." + IoErrorKind is appended.</summary>
    public const string RegistryDeleteFailed = "RegistryDeleteFailed";

    /// <summary>F-039 FR-9: the deletion of a key stopped in the middle of the tree (outcome PartiallyDeleted).</summary>
    public const string RegistryDeleteInterrupted = "RegistryDeleteInterrupted";

    /// <summary>F-050 FR-2: writing services\n.json failed; "." + IoErrorKind is appended.</summary>
    public const string ServiceBackupWriteFailed = "ServiceBackupWriteFailed";

    /// <summary>F-050 FR-2: the written copy does not read back as the service.</summary>
    public const string ServiceBackupVerificationFailed = "ServiceBackupVerificationFailed";

    /// <summary>F-050 FR-3: the stop failed ("." + IoErrorKind), timed out or was refused; nothing was deleted.</summary>
    public const string ServiceStopFailed = "ServiceStopFailed";

    public const string ServiceStopTimedOut = "ServiceStopTimedOut";

    public const string ServiceStopRefused = "ServiceStopRefused";

    /// <summary>F-050 FR-3: the delete call failed; "." + IoErrorKind is appended.</summary>
    public const string ServiceDeleteFailed = "ServiceDeleteFailed";

    /// <summary>F-051 FR-2: writing tasks\n.xml failed; "." + IoErrorKind is appended.</summary>
    public const string TaskBackupWriteFailed = "TaskBackupWriteFailed";

    /// <summary>F-051 FR-2: the written copy does not read back as the task.</summary>
    public const string TaskBackupVerificationFailed = "TaskBackupVerificationFailed";

    /// <summary>F-051 FR-3: the delete call failed; "." + IoErrorKind is appended.</summary>
    public const string TaskDeleteFailed = "TaskDeleteFailed";

    /// <summary>F-051 FR-4: the delete call returned, but the task is still there.</summary>
    public const string TaskStillPresent = "TaskStillPresent";

    /// <summary>F-052 FR-2: writing firewall\n.json failed; "." + IoErrorKind is appended.</summary>
    public const string FirewallBackupWriteFailed = "FirewallBackupWriteFailed";

    /// <summary>F-052 FR-2: the written copy does not read back as the rule.</summary>
    public const string FirewallBackupVerificationFailed = "FirewallBackupVerificationFailed";

    /// <summary>F-052 FR-3: the remove call failed; "." + IoErrorKind is appended.</summary>
    public const string FirewallDeleteFailed = "FirewallDeleteFailed";

    /// <summary>F-052 FR-4: the remove call returned, but the rule is still there.</summary>
    public const string FirewallStillPresent = "FirewallStillPresent";

    /// <summary>P-105: only some of the rules that share a name were removed (outcome PartiallyDeleted; the copy holds all of them).</summary>
    public const string FirewallPartiallyRemoved = "FirewallPartiallyRemoved";

    /// <summary>F-053 FR-2: Windows refused the delayed rename and nothing is queued; "." + IoErrorKind is appended.</summary>
    public const string PendingScheduleFailed = "PendingScheduleFailed";

    /// <summary>F-050 FR-3/FR-4: appended to a reason when the service WAS stopped by the operation (a partial change).</summary>
    public const string StoppedSuffix = ".Stopped";

    /// <summary>"Reason.Kind" — a reason code with the category of the underlying error.</summary>
    public static string WithKind(string reason, IoErrorKind kind) => reason + "." + kind;
}
