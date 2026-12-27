using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Safety;

/// <summary>S-12. Query only the letter, never a path which could resolve through a junction.</summary>
internal static class VolumePolicy
{
    public static VolumeInfo? Resolve(ISystemEnvironment environment, string root)
    {
        if (!IsLetter(root) || environment.GetVolumeForPath(root) is not { } volume
            || !volume.RootPath.Equals(root, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Supports(environment, volume) ? volume : null;
    }

    public static bool Supports(ISystemEnvironment environment, VolumeInfo volume) =>
        volume is { Kind: VolumeKind.Fixed, IsReadOnly: false, FileSystem: { } format }
        && (format.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || format.Equals("ReFS", StringComparison.OrdinalIgnoreCase))
        && IsLetter(volume.RootPath)
        && environment.IsUniqueVolumeLetter(volume.RootPath);

    private static bool IsLetter(string root) =>
        root.Length == 3 && char.IsAsciiLetter(root[0]) && root[1] == ':' && root[2] == '\\';
}
