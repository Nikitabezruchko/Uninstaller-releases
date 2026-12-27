namespace Uninstaller.Core.Settings;

/// <summary>Form of quarantine folder paths (F-004 FR-9, FR-11). Pure; no S-03 checks here (that is F-062).</summary>
public static class QuarantineFolderRules
{
    private const int MaxPathLength = 32_767;

    /// <summary>
    /// The current folder (FR-9): "X:\..." on the system volume, not UNC, not the volume root, no "."/"..", no environment
    /// variables, no '/', no "\\?\", no empty segments, no segment ending with '.' or ' ', no invalid characters. One trailing
    /// separator is removed.
    /// </summary>
    /// <param name="systemDriveRoot">"C:\" (or "C:").</param>
    public static bool TryNormalizeCurrent(string? raw, string systemDriveRoot, out string path)
    {
        ArgumentNullException.ThrowIfNull(systemDriveRoot);
        path = string.Empty;
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxPathLength || raw.Contains('%', StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = StripTrailingSeparator(raw);
        if (!IsDriveRooted(candidate) || char.ToUpperInvariant(candidate[0]) != char.ToUpperInvariant(systemDriveRoot.FirstOrDefault()))
        {
            return false;
        }

        var rest = candidate[3..];
        if (rest.Length == 0)
        {
            return false;
        }

        foreach (var segment in rest.Split('\\'))
        {
            if (!IsValidSegment(segment))
            {
                return false;
            }
        }

        path = candidate;
        return true;
    }

    /// <summary>
    /// An element of the previous folders (FR-11): an absolute path "X:\..." or "\\server\share\..." that is not a volume root,
    /// on any volume; kept as is ('/' becomes '\' — Windows accepts both, so "C:/Old" is still protected; one trailing separator
    /// removed). Empty, relative, "\\?\" and root paths are rejected.
    /// </summary>
    public static bool TryNormalizeFormer(string? raw, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > MaxPathLength)
        {
            return false;
        }

        var candidate = StripTrailingSeparator(raw.Replace('/', '\\'));
        if (IsDriveRooted(candidate))
        {
            if (candidate.Length == 3)
            {
                return false;
            }
        }
        else if (candidate.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\server\share\rest: the share itself is the root of the volume.
            var parts = candidate[2..].Split('\\');
            if (candidate.StartsWith(@"\\?\", StringComparison.Ordinal) || candidate.StartsWith(@"\\.\", StringComparison.Ordinal)
                || parts.Length < 3 || parts[0].Length == 0 || parts[1].Length == 0 || parts[2].Length == 0)
            {
                return false;
            }
        }
        else
        {
            return false;
        }

        path = candidate;
        return true;
    }

    private static string StripTrailingSeparator(string value) =>
        value.Length > 3 && value.EndsWith('\\') ? value[..^1] : value;

    private static bool IsDriveRooted(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\';

    private static bool IsValidSegment(string segment)
    {
        if (segment.Length == 0 || segment is "." or ".." || segment.EndsWith('.') || segment.EndsWith(' ') || segment.Length > 255)
        {
            return false;
        }

        foreach (var c in segment)
        {
            if (c < 32 || c is '<' or '>' or ':' or '"' or '/' or '|' or '?' or '*')
            {
                return false;
            }
        }

        return true;
    }
}
