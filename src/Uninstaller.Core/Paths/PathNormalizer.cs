using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Paths;

/// <summary>
/// F-007: the only way to obtain a <see cref="NormalizedPath"/> or a <see cref="RegistryPath"/>. Lexical (links are never
/// resolved); touches the environment only when the input has '%' and the file system only when a segment has '~' (NFR-1).
/// Never throws for data: any bad input is a <see cref="PathRejectReason"/>. Stateless apart from dependencies, thread-safe (NFR-2).
/// </summary>
public sealed class PathNormalizer
{
    public const int MaxPathLength = 32_767;

    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    private readonly ISystemEnvironment _environment;
    private readonly IFileSystem _fileSystem;

    public PathNormalizer(ISystemEnvironment environment, IFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(fileSystem);
        _environment = environment;
        _fileSystem = fileSystem;
    }

    // Only the restore pipeline can request literal trailing dots/spaces. Never expand or rewrite a destination.
    // Symmetric to Normalize(Literal) used by removal (review P-18 R1-1): a lone '%' is an ordinary character, a '%' pair
    // (an unexpanded variable for Normalize) is refused. A "~digit" name is not refused by its look: the restore walk
    // (FileSystemWalkRule, IsRestore) refuses with S-19 any segment that is not a listed long name but still opens (an 8.3 alias).
    internal static NormalizedPath? RestorePath(string path)
    {
        if (!PathSyntax.IsDriveRooted(path) || path.Length > MaxPathLength || path.Contains('/') || HasPercentPair(path))
        {
            return null;
        }

        var segments = path[3..].Split('\\');
        return segments.Any(s => s.Length > PathSyntax.MaxSegmentLength || s.TrimEnd(' ', '.').Length == 0
            || PathSyntax.CheckSegment(s) is not (PathRejectReason.None or PathRejectReason.AmbiguousSegment))
            ? null : new NormalizedPath(path[..3], segments);
    }

    private static bool HasPercentPair(string path)
    {
        var first = path.IndexOf('%', StringComparison.Ordinal);
        return first >= 0 && path.IndexOf('%', first + 1) >= 0;
    }

    /// <summary>File-system path (F-007 FR-1 – FR-14). The order of the steps fixes which reason wins (design §3.1).</summary>
    public NormalizationResult<NormalizedPath> Normalize(string? path, PathInputKind kind)
    {
        if (path is null)
        {
            return Fail(PathRejectReason.Empty);
        }

        // 1. Input kind.
        string s;
        switch (kind)
        {
            case PathInputKind.Text:
                s = path.Trim();
                if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
                {
                    s = s[1..^1].Trim();
                }

                break;
            case PathInputKind.Literal:
                s = path;
                break;
            default:
                return Fail(PathRejectReason.UnsupportedForm);
        }

        // 2. Length before any work.
        if (s.Length > MaxPathLength)
        {
            return Fail(PathRejectReason.TooLong);
        }

        // 3. Environment variables, one pass.
        if (s.Contains('%', StringComparison.Ordinal))
        {
            var expanded = ExpandVariables(s);
            if (expanded is null)
            {
                return Fail(PathRejectReason.UnexpandedVariable);
            }

            s = expanded;
            if (s.Length > MaxPathLength)
            {
                return Fail(PathRejectReason.TooLong);
            }
        }

        // 4. Emptiness.
        if (string.IsNullOrWhiteSpace(s))
        {
            return Fail(PathRejectReason.Empty);
        }

        // 5. Separators and prefixes.
        s = s.Replace('/', '\\');
        if (s is @"\" or "." or "..")
        {
            return Fail(PathRejectReason.Empty);
        }

        if (s.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            s = @"\\" + s[ExtendedUncPrefix.Length..];
        }
        else if (s.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            var rest = s[ExtendedPrefix.Length..];
            if (rest.Length >= 2 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && (rest.Length == 2 || rest[2] == '\\'))
            {
                s = rest;
            }
            else
            {
                return Fail(PathRejectReason.UnsupportedForm);
            }
        }
        else if (s.StartsWith(@"\\.\", StringComparison.Ordinal) || s.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return Fail(PathRejectReason.UnsupportedForm);
        }

        // 6. Root.
        string root;
        string tail;
        if (s.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = s[2..].Split('\\', 3);
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                return Fail(parts[0] is "." or "?" ? PathRejectReason.UnsupportedForm : PathRejectReason.Relative);
            }

            if (parts[0] is "." or "?")
            {
                return Fail(PathRejectReason.UnsupportedForm);
            }

            if (parts[0] is ".." || parts[1] is "." or "..")
            {
                return Fail(PathRejectReason.Relative);
            }

            foreach (var name in parts.AsSpan(0, 2))
            {
                var reason = PathSyntax.CheckSegment(name);
                if (reason != PathRejectReason.None)
                {
                    return Fail(reason);
                }
            }

            root = $@"\\{parts[0]}\{parts[1]}";
            tail = parts.Length == 3 ? parts[2] : string.Empty;
        }
        else if (PathSyntax.IsDriveRooted(s))
        {
            root = char.ToUpperInvariant(s[0]) + @":\";
            tail = s[3..];
        }
        else
        {
            // A quoted literal ("\"C:\App\x.exe\"", AC-31) is about its characters, not about being relative.
            return Fail(HasInvalidCharacter(s) ? PathRejectReason.InvalidCharacters : PathRejectReason.Relative);
        }

        // 7. Segments.
        var segments = new List<string>();
        foreach (var segment in tail.Split('\\'))
        {
            switch (segment)
            {
                case "":
                case ".":
                    continue;
                case "..":
                    if (segments.Count > 0)
                    {
                        segments.RemoveAt(segments.Count - 1);
                    }

                    continue;
            }

            var reason = PathSyntax.CheckSegment(segment);
            if (reason != PathRejectReason.None)
            {
                return Fail(reason);
            }

            segments.Add(segment);
        }

        // 8. Short (8.3) names — the only file-system access.
        string[] result = [.. segments];
        if (result.Any(segment => segment.Contains('~', StringComparison.Ordinal)))
        {
            var expandedReason = ExpandShortNames(root, result);
            if (expandedReason != PathRejectReason.None)
            {
                return Fail(expandedReason);
            }
        }

        // 9. Final length.
        var normalized = new NormalizedPath(root, result);
        return normalized.Value.Length > MaxPathLength ? Fail(PathRejectReason.TooLong) : NormalizationResult<NormalizedPath>.Success(normalized);
    }

    /// <summary>"HKLM\..." / "HKEY_CURRENT_USER\..." (only HKLM/HKCU aliases, ignore case). FR-15 – FR-19.</summary>
    public NormalizationResult<RegistryPath> NormalizeRegistryKey(string? keyPath, RegistryView view, PathInputKind kind)
    {
        if (!Enum.IsDefined(view))
        {
            return Fail<RegistryPath>(PathRejectReason.ViewNotSpecified);
        }

        if (keyPath is null)
        {
            return Fail<RegistryPath>(PathRejectReason.Empty);
        }

        var s = kind switch
        {
            PathInputKind.Text => keyPath.Trim(),
            PathInputKind.Literal => keyPath,
            _ => null,
        };
        if (s is null)
        {
            return Fail<RegistryPath>(PathRejectReason.UnsupportedForm);
        }

        // Every trailing '\' is dropped ("X\\" is "X"); an empty segment INSIDE the path is Empty (review-1 R1-7: harmless
        // asymmetry, kept).
        s = s.TrimEnd('\\');
        if (s.Length == 0)
        {
            return Fail<RegistryPath>(PathRejectReason.Empty);
        }

        var separator = s.IndexOf('\\', StringComparison.Ordinal);
        var hiveName = separator < 0 ? s : s[..separator];
        var subKey = separator < 0 ? string.Empty : s[(separator + 1)..];
        if (hiveName.Length == 0 || (separator >= 0 && subKey.Length == 0))
        {
            return Fail<RegistryPath>(PathRejectReason.Empty);
        }

        RegistryHive hive;
        if (hiveName.Equals("HKLM", StringComparison.OrdinalIgnoreCase) || hiveName.Equals("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.LocalMachine;
        }
        else if (hiveName.Equals("HKCU", StringComparison.OrdinalIgnoreCase) || hiveName.Equals("HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
        {
            hive = RegistryHive.CurrentUser;
        }
        else
        {
            return Fail<RegistryPath>(PathRejectReason.UnsupportedForm);
        }

        return NormalizeSubKey(hive, view, subKey);
    }

    /// <summary>Hive + subKey from enumeration ("" = hive root). FR-15 – FR-19.</summary>
    public NormalizationResult<RegistryPath> NormalizeRegistryKey(RegistryHive hive, RegistryView view, string? subKey, PathInputKind kind)
    {
        if (!Enum.IsDefined(hive))
        {
            return Fail<RegistryPath>(PathRejectReason.UnsupportedForm);
        }

        if (!Enum.IsDefined(view))
        {
            return Fail<RegistryPath>(PathRejectReason.ViewNotSpecified);
        }

        if (subKey is null)
        {
            return Fail<RegistryPath>(PathRejectReason.Empty);
        }

        var s = kind switch
        {
            PathInputKind.Text => subKey.Trim(),
            PathInputKind.Literal => subKey,
            _ => null,
        };
        if (s is null)
        {
            return Fail<RegistryPath>(PathRejectReason.UnsupportedForm);
        }

        if (s.Length > 0)
        {
            var trimmed = s.TrimEnd('\\');
            if (trimmed.Length == 0)
            {
                return Fail<RegistryPath>(PathRejectReason.Empty);
            }

            s = trimmed;
        }

        return NormalizeSubKey(hive, view, s);
    }

    private static NormalizationResult<RegistryPath> NormalizeSubKey(RegistryHive hive, RegistryView view, string subKey)
    {
        if (subKey.Length > MaxPathLength)
        {
            return Fail<RegistryPath>(PathRejectReason.TooLong);
        }

        if (subKey.Length > 0 && subKey.Split('\\').Any(segment => segment.Length == 0))
        {
            return Fail<RegistryPath>(PathRejectReason.Empty);
        }

        var physical = RegistryViewMapping.ToPhysical(hive, view, subKey);
        return physical.Length > MaxPathLength
            ? Fail<RegistryPath>(PathRejectReason.TooLong)
            : NormalizationResult<RegistryPath>.Success(new RegistryPath(hive, physical, view, subKey));
    }

    /// <summary>FR-4: one pass, token by token. Null — unexpanded (undefined, "%%", empty value, or a '%' pair left).</summary>
    internal string? ExpandVariables(string s)
    {
        var result = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var open = s.IndexOf('%', i);
            if (open < 0)
            {
                result.Append(s, i, s.Length - i);
                break;
            }

            result.Append(s, i, open - i);
            var close = s.IndexOf('%', open + 1);
            if (close < 0)
            {
                // A lone '%' ("C:\50%") is an ordinary character.
                result.Append(s, open, s.Length - open);
                break;
            }

            if (close == open + 1)
            {
                return null;
            }

            var token = s[open..(close + 1)];
            var value = _environment.ExpandEnvironmentVariables(token);
            if (value.Length == 0 || value.Equals(token, StringComparison.OrdinalIgnoreCase))
            {
                // Undefined, or empty — conservative: "C:\%EMPTY%" must never become "C:\" (AC-3, design decision 6).
                return null;
            }

            result.Append(value);
            i = close + 1;
        }

        var expanded = result.ToString();
        var first = expanded.IndexOf('%', StringComparison.Ordinal);
        return first >= 0 && expanded.IndexOf('%', first + 1) >= 0 ? null : expanded;
    }

    /// <summary>FR-11: expands the longest existing prefix that has '~'; 8.3-shaped segments in the missing part — refusal.</summary>
    private PathRejectReason ExpandShortNames(string root, string[] segments)
    {
        var last = Array.FindLastIndex(segments, segment => segment.Contains('~', StringComparison.Ordinal));
        var expandedUpTo = -1;
        try
        {
            for (var i = last; i >= 0; i--)
            {
                var prefix = new NormalizedPath(root, segments[..(i + 1)]).Value;
                var longPath = _fileSystem.TryGetLongPath(prefix);
                if (longPath is null)
                {
                    continue;
                }

                var longSegments = SplitExpanded(root, longPath, i + 1);
                if (longSegments is null)
                {
                    return PathRejectReason.UnresolvableShortName;
                }

                longSegments.CopyTo(segments, 0);
                expandedUpTo = i;
                break;
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return PathRejectReason.UnresolvableShortName;
        }

        for (var i = expandedUpTo + 1; i < segments.Length; i++)
        {
            if (PathSyntax.LooksLikeShortName(segments[i]))
            {
                return PathRejectReason.UnresolvableShortName;
            }
        }

        return PathRejectReason.None;
    }

    /// <summary>The long path returned by the FS must keep the root and the segment count and pass the segment checks.</summary>
    private static string[]? SplitExpanded(string root, string longPath, int expectedCount)
    {
        string tail;
        if (root.StartsWith(@"\\", StringComparison.Ordinal))
        {
            if (!longPath.StartsWith(root + @"\", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            tail = longPath[(root.Length + 1)..];
        }
        else
        {
            if (!longPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            tail = longPath[root.Length..];
        }

        var parts = tail.Split('\\');
        if (parts.Length != expectedCount
            || parts.Any(part => part is "" or "." or ".." || PathSyntax.CheckSegment(part) != PathRejectReason.None))
        {
            return null;
        }

        return parts;
    }

    private static bool HasInvalidCharacter(string s) =>
        s.Split('\\').Any(segment => PathSyntax.CheckSegment(segment) == PathRejectReason.InvalidCharacters);

    private static NormalizationResult<NormalizedPath> Fail(PathRejectReason reason) => NormalizationResult<NormalizedPath>.Failure(reason);

    private static NormalizationResult<T> Fail<T>(PathRejectReason reason)
        where T : class => NormalizationResult<T>.Failure(reason);
}
