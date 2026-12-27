using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

/// <summary>F-039 FR-11: the outcome of one registry item.</summary>
public enum RegistryQuarantineStatus
{
    /// <summary>The copy was verified and the key/value deleted ("в карантине").</summary>
    Quarantined,

    /// <summary>The deletion of a key stopped in the middle of the tree; the copy is complete (FR-9).</summary>
    PartiallyDeleted,

    /// <summary>Not done (<see cref="RegistryQuarantineResult.Error"/>); the registry is not touched.</summary>
    Failed,

    /// <summary>The key or one of its subkeys is a registry link: nothing is read through it, nothing deleted (FR-3).</summary>
    SkippedRegistryLink,
}

/// <summary>Why a registry item was not quarantined.</summary>
public enum RegistryQuarantineError
{
    /// <summary>The key or value did not exist at the start (FR-2); the manifest is not changed.</summary>
    NotFound,

    /// <summary>A part could not be read (FR-2): <see cref="RegistryQuarantineResult.ProblemKey"/>.</summary>
    ReadFailed,

    /// <summary>A name with a control character or an unpaired surrogate: no lossless .reg exists for it.</summary>
    UnrepresentableName,

    /// <summary>Deleting is not allowed (FR-4).</summary>
    AccessDenied,

    /// <summary>The quarantine of the system volume is unavailable (FR-12).</summary>
    QuarantineUnavailable,

    /// <summary>Planned was not written (FR-5).</summary>
    ManifestWriteFailed,

    /// <summary>Writing the .reg failed (FR-6); <see cref="RegistryQuarantineResult.IoError"/> — e.g. DiskFull.</summary>
    BackupWriteFailed,

    /// <summary>The .reg does not read back as the snapshot (FR-7).</summary>
    BackupVerificationFailed,

    /// <summary>The deletion failed and nothing was deleted (FR-8).</summary>
    DeleteFailed,
    ObjectChanged,
}

/// <summary>The outcome of one registry item for the caller (F-049): enough for the journal.</summary>
/// <param name="Item">The manifest item (slot included) once Planned was written; null before.</param>
/// <param name="ProblemKey">Full key path of the failing / link / denied key (FR-2, FR-3, FR-4).</param>
/// <param name="IoError">Category of the underlying error, if any.</param>
/// <param name="Failure">The quarantine refusal (Plan or Complete), if any.</param>
/// <param name="Remaining">PartiallyDeleted: remaining keys, relative to the root ("" = the root), pre-order.</param>
/// <param name="RemainingComplete">False — the walk after the failure could not list them all.</param>
/// <param name="StopOperation">A manifest line was not written (Plan or Complete): F-049 stops the operation (P-13 safety О-2).</param>
public sealed record RegistryQuarantineResult(
    Guid OperationId,
    RegistryQuarantineStatus Status,
    QuarantineItemHandle? Item,
    RegistryQuarantineError? Error,
    string? ProblemKey,
    IoErrorKind? IoError,
    QuarantineFailure? Failure,
    IReadOnlyList<string> Remaining,
    bool RemainingComplete,
    bool StopOperation);
