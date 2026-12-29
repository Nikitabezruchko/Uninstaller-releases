using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Quarantine;

public enum FileMoveStatus
{
    Moved,
    Partial,
    Failed,
    UnsupportedVolume,
}

public sealed record FileMoveIssue(string Path, IoErrorKind Reason);

/// <summary>Moved contains actual renames even if recording the last outcome failed. StopOperation forbids further writes.</summary>
public sealed record FileMoveResult(
    Guid OperationId,
    FileMoveStatus Status,
    IReadOnlyList<QuarantineItemHandle> Moved,
    long MovedBytes,
    IReadOnlyList<FileMoveIssue> Remaining,
    QuarantineFailure? Failure,
    bool StopOperation)
{
    /// <summary>S-10: something appeared inside a folder while it was being moved and the folder could not be put back: it is
    /// in quarantine with it.</summary>
    public bool ChangedInQuarantine { get; init; }
}
