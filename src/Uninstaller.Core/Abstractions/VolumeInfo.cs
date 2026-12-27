namespace Uninstaller.Core.Abstractions;

/// <summary>Volume type. Unknown/unsupported = Other (conservative default: quarantine refuses anything but Fixed — S-12).</summary>
public enum VolumeKind
{
    Other = 0,
    Fixed,
    Removable,
    Network,
    Optical,
}

/// <summary>A mounted volume.</summary>
/// <param name="RootPath">"C:\" or "\\server\share\" (trailing '\', as GetVolumePathName).</param>
/// <param name="Kind">Volume type.</param>
/// <param name="FileSystem">"NTFS", "ReFS", "FAT32", ... or null if unknown/unavailable.</param>
/// <param name="IsSystem">True for the volume Windows runs from.</param>
/// <param name="IsReadOnly">True if the volume is mounted read-only (FILE_READ_ONLY_VOLUME).</param>
public sealed record VolumeInfo(string RootPath, VolumeKind Kind, string? FileSystem, bool IsSystem, bool IsReadOnly = false);
