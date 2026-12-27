using System.Collections.ObjectModel;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Journal;

/// <summary>Machine-readable action codes (F-005 FR-4); the JSON code is the member name. Extensible: new members only.</summary>
public enum JournalActionKind
{
    /// <summary>Read back only: a code this version does not know (the original is in <see cref="JournalRecord.KindCode"/>).</summary>
    Unknown,
    MovedToQuarantine,
    PendingRebootMove,
    MovedAfterReboot,
    MoveAfterRebootFailed,
    DeletedPermanently,
    PermanentDeleteChosen,
    RegistryExported,
    Removed,
    Restored,

    /// <summary>Data "reason": age | limit | manual (F-041), "size".</summary>
    PurgedFromQuarantine,
    RestorePointCreated,
    RestorePointFailed,
    RestorePointSkippedByUser,
    UninstallerStarted,

    /// <summary>Data "exitCode".</summary>
    UninstallerFinished,
    ProgramEntryRemoved,

    /// <summary>Data "rule" | "reason".</summary>
    ItemSkipped,

    /// <summary>F-038 FR-19: an interrupted quarantine item got its outcome at startup. Data "outcome", "reason".</summary>
    QuarantineReconciled,

    /// <summary>F-038 FR-5: a quarantine root with a weakened ACL was secured; its earlier records became untrusted.
    /// Data "untrustedRecords".</summary>
    QuarantineRootSecured,
    RemovalStarted,
    RemovalPlanned,
    RemovalActionResult,
    RemovalItemResult,
    RemovalFinished,

    /// <summary>F-054 FR-16: an uninstall workflow started. Data "mode" (full).</summary>
    WorkflowStarted,

    /// <summary>F-054 FR-16: an uninstall workflow ended. Data "end", "step", "code".</summary>
    WorkflowFinished,
    ProcessClose,

    /// <summary>F-076 FR-12: a batch uninstall started. Data "count".</summary>
    BatchStarted,

    /// <summary>F-076 FR-12: a batch uninstall ended. Data "end", "removed", "skipped", "failed".</summary>
    BatchFinished,

    // The Startup* codes are no longer written (P-71). Keep them: journals of earlier versions contain them.

    /// <summary>F-077 FR-3: the StartupApproved mark of an entry was set to "disabled". Data "entry", "previous" (absent | type:hex), "action".</summary>
    StartupDisabled,

    /// <summary>F-077 FR-3: the original mark came back. Data "entry", "restored".</summary>
    StartupEnabled,

    /// <summary>F-077 FR-4: an entry (value or shortcut) went to the quarantine with its mark. Data "entry", "operation", "mark".</summary>
    StartupQuarantined,

    /// <summary>F-077 FR-5, FR-6: the action was refused (view-only or changed). Data "entry", "action", "reason".</summary>
    StartupRefused,

    /// <summary>F-081 FR-6: the start of an update installer. Data "from", "to", "verification".</summary>
    UpdateInstallStarted,
}

public enum JournalTargetType
{
    Unknown,
    FileSystem,
    RegistryKey,
    RegistryValue,
    AssociationReset,
    Service,
    ScheduledTask,
    FirewallRule,
    UninstallEntry,
}

public enum JournalResult
{
    Unknown,
    Ok,
    Error,
    Skipped,
    Cancelled,
}

/// <summary>The program an action belongs to (data, never localized).</summary>
public sealed record JournalProgram(string Name, string? Version = null, string? Publisher = null);

/// <summary>What the action was applied to: path / key, value name, registry view.</summary>
public sealed record JournalTarget(JournalTargetType Type, string Path, string? ValueName = null, RegistryView? View = null);

/// <summary>What a feature writes (F-005 FR-3). The time is taken by the journal.</summary>
public sealed record JournalEntry(JournalActionKind Kind, JournalResult Result)
{
    public Guid? OperationId { get; init; }

    public JournalProgram? Program { get; init; }

    public JournalTarget? Target { get; init; }

    /// <summary>Additional data, string to string (error code, rule number, exit code...).</summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = ReadOnlyDictionary<string, string>.Empty;
}

/// <summary>What is read back: the write time (UTC), the original kind code and the entry.</summary>
public sealed record JournalRecord(DateTimeOffset TimestampUtc, string KindCode, JournalEntry Entry);

/// <summary>Result of a write; <see cref="Error"/> is the category of the failure (FR-9).</summary>
public sealed record JournalWriteResult(IoErrorKind? Error)
{
    public static JournalWriteResult Success { get; } = new((IoErrorKind?)null);

    public bool Succeeded => Error is null;
}

/// <summary>Records of the period in chronological order (file and line order), the count of skipped damaged lines and the
/// files that could not be read.</summary>
public sealed record JournalReadResult(IReadOnlyList<JournalRecord> Records, int SkippedLines, IReadOnlyList<string> UnreadableFiles)
{
    public static JournalReadResult Empty { get; } = new([], 0, []);
}
