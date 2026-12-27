namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Kind of reparse point. Junction and MountPoint share IO_REPARSE_TAG_MOUNT_POINT; MountPoint = target is a volume
/// (\??\Volume{GUID}\). Other = cloud placeholders, AppExecLink, dedup, WCI, unreadable tag, etc.
/// </summary>
public enum ReparsePointKind
{
    Other = 0,
    Junction,
    MountPoint,
    SymbolicLink,
}

/// <summary>Reparse point data of an entry. Data only: the target is never followed.</summary>
/// <param name="Kind">Kind of the link.</param>
/// <param name="Tag">Raw IO_REPARSE_TAG_* (0 if it could not be read).</param>
/// <param name="Target">Link target as stored, data only — never followed. Junction/MountPoint: absolute, "\??\" removed.
/// SymbolicLink: as stored (may be relative). Other or unreadable: null.</param>
public sealed record ReparsePointInfo(ReparsePointKind Kind, uint Tag, string? Target)
{
    /// <summary>IO_REPARSE_TAG_MOUNT_POINT (junctions and volume mount points).</summary>
    public const uint MountPointTag = 0xA0000003;

    /// <summary>IO_REPARSE_TAG_SYMLINK.</summary>
    public const uint SymbolicLinkTag = 0xA000000C;
}
