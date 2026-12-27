namespace Uninstaller.Core.Abstractions;

/// <summary>Category of a failed system operation. Callers branch on the category, never on the message (ADR-009).</summary>
public enum IoErrorKind
{
    /// <summary>Unknown or unmapped error; conservative default.</summary>
    Other = 0,

    /// <summary>File, directory, key, value or volume does not exist (also: a path through a dangling link).</summary>
    NotFound,

    /// <summary>Access is denied.</summary>
    AccessDenied,

    /// <summary>Sharing violation, lock, or in use by another process.</summary>
    Busy,

    /// <summary>Malformed path, path longer than 32 767, component longer than 255, invalid characters.</summary>
    InvalidPath,

    /// <summary>Destination of a move, or a directory to create over an existing file.</summary>
    AlreadyExists,

    /// <summary>Deleting a non-empty directory as an empty one.</summary>
    DirectoryNotEmpty,

    /// <summary>Move between volumes; nothing is written.</summary>
    CrossVolume,

    /// <summary>File operation on a directory, directory operation on a file, or a reparse point where a plain entry is required (or vice versa).</summary>
    WrongEntryType,

    /// <summary>
    /// A link was met in an INTERMEDIATE path segment where links are not allowed: a reparse point of any kind in a mutating
    /// file-system operation, or a foreign registry link in any registry operation (ADR-009 p.3, p.6). Raised before any change.
    /// </summary>
    LinkInPath,

    /// <summary>Not enough space on the volume (or the quota is exceeded); nothing more could be written.</summary>
    DiskFull,

    /// <summary>A final identity or directory check on the rename handle was inconclusive.</summary>
    CheckFailed,
}
