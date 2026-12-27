namespace Uninstaller.Core.Abstractions;

/// <summary>
/// One file-system entry, describing the entry ITSELF (a link is described as a link, not as its target).
/// </summary>
/// <param name="Path">Full literal path: the input root path + names exactly as stored by the FS (a name may end with '.' or ' ' —
/// such a path is data only: every ordinary IFileSystem operation rejects it with InvalidPath); never "\\?\"-prefixed.</param>
/// <param name="Name">Name of the entry as stored by the FS.</param>
/// <param name="IsDirectory">FILE_ATTRIBUTE_DIRECTORY of the entry itself (a directory junction is a directory).</param>
/// <param name="Attributes">Attributes of the entry itself.</param>
/// <param name="Length">File size in bytes; 0 for directories and for links (size of the link itself).</param>
/// <param name="CreationTimeUtc">Creation time, UTC.</param>
/// <param name="LastWriteTimeUtc">Last write time, UTC.</param>
/// <param name="ReparsePoint">Non-null iff Attributes has ReparsePoint. Never dropped, even when the tag is unreadable.</param>
/// <param name="ContentError">Only from EnumerateRecursive: set on a directory whose contents could not be listed
/// (AccessDenied, NotFound if it vanished, Other). Null everywhere else.</param>
public sealed record FileSystemEntry(
    string Path,
    string Name,
    bool IsDirectory,
    FileAttributes Attributes,
    long Length,
    DateTimeOffset CreationTimeUtc,
    DateTimeOffset LastWriteTimeUtc,
    ReparsePointInfo? ReparsePoint,
    IoErrorKind? ContentError = null)
{
    /// <summary>Object type at the time of a rename, including the distinction between file and directory links.</summary>
    public static bool SameKind(FileAttributes actual, FileAttributes expected) =>
        ((actual ^ expected) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;

    public bool IsReparsePoint => ReparsePoint is not null;
}
