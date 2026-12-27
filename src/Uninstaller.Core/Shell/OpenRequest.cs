using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Shell;

/// <summary>F-078 FR-3: the syntax of a path received from the command line. Nothing is read.</summary>
public static class OpenRequest
{
    public const int MaxLength = 32_767;

    /// <summary>
    /// "X:\…\name.exe|.lnk": UNC, device and relative paths are refused, as are control characters and two or more '%' (the path
    /// normalizer expands "%NAME%" even for literal paths, so one file would be checked and another one looked up, S-19).
    /// </summary>
    public static bool IsValidSyntax(string path)
    {
        if (path is null || path.Length > MaxLength || !PathSyntax.IsDriveRooted(path) || path.Any(char.IsControl) || path.Count(c => c == '%') > 1)
        {
            return false;
        }

        return path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase);
    }
}
