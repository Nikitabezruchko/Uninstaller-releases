using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.FileSystem;

/// <summary>
/// Validated literal path (FR-20, ADR-009 p.7): root "X:\" (letter upper-cased) or "\\server\share\", and segments.
/// Validation happens before any OS call; nothing is trimmed or collapsed (one trailing '\' after a segment is accepted, as by the fakes).
/// </summary>
internal sealed class LiteralPath
{
    public const int MaxPathLength = 32_767;
    public const int MaxSegmentLength = 255;

    private static readonly char[] InvalidSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];

    private LiteralPath(string root, IReadOnlyList<string> segments)
    {
        Root = root;
        Segments = segments;
    }

    /// <summary>"C:\" or "\\server\share\".</summary>
    public string Root { get; }

    public IReadOnlyList<string> Segments { get; }

    public bool IsRoot => Segments.Count == 0;

    /// <summary>Last segment; "" for the root.</summary>
    public string Name => IsRoot ? string.Empty : Segments[^1];

    /// <summary>Root + segments, no prefix — the form returned to callers.</summary>
    public string Display => Root + string.Join('\\', Segments);

    public bool IsUnc => Root.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>"\\?\C:\a\b" / "\\?\UNC\server\share\a".</summary>
    public string Win32Extended => ToExtended(Display);

    /// <summary>"\\?\C:\" / "\\?\UNC\server\share\".</summary>
    public string RootWin32Extended => ToExtended(Root);

    /// <exception cref="ArgumentException">null, relative, '/', "\\?\" prefix, empty/"."/".." segment.</exception>
    /// <exception cref="SystemIoException">InvalidPath: trailing '.' or ' ' in a segment, invalid chars, segment &gt; 255, length &gt; 32 767.</exception>
    public static LiteralPath Parse(string path, string paramName = "path", bool quarantineSource = false)
    {
        ArgumentNullException.ThrowIfNull(path, paramName);
        if (path.Length > MaxPathLength)
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "Path is longer than 32 767 characters.");
        }

        if (path.Contains('/', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Path must use '\\' separators: '{path}'.", paramName);
        }

        string root;
        string rest;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            root = char.ToUpperInvariant(path[0]) + @":\";
            rest = path[3..];
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Device/extended prefixes are not accepted: '{path}'.", paramName);
            }

            var parts = path[2..].Split('\\', 3);
            if (parts.Length < 2 || parts[0].Length == 0 || parts[1].Length == 0)
            {
                throw new ArgumentException($"UNC path must be \\\\server\\share\\...: '{path}'.", paramName);
            }

            ValidateSegment(parts[0], path, paramName, rejectTwinNames: false);
            ValidateSegment(parts[1], path, paramName, rejectTwinNames: false);
            root = $@"\\{parts[0]}\{parts[1]}\";
            rest = parts.Length == 3 ? parts[2] : string.Empty;
        }
        else
        {
            throw new ArgumentException($"Path must be fully qualified: '{path}'.", paramName);
        }

        if (rest.EndsWith('\\'))
        {
            rest = rest[..^1];
            if (rest.Length == 0)
            {
                throw new ArgumentException($"Path has an empty segment: '{path}'.", paramName);
            }
        }

        string[] segments = rest.Length == 0 ? [] : rest.Split('\\');
        foreach (var segment in segments)
        {
            ValidateSegment(segment, path, paramName, rejectTwinNames: !quarantineSource);
        }

        if (quarantineSource && segments.Length == 0)
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "Cannot quarantine a root.");
        }

        return new LiteralPath(root, segments);
    }

    /// <summary>The root for single-segment paths, the root itself for the root.</summary>
    public LiteralPath Parent() => IsRoot ? this : new LiteralPath(Root, [.. Segments.Take(Segments.Count - 1)]);

    public LiteralPath Child(string name) => new(Root, [.. Segments, name]);

    /// <summary>True if this path is <paramref name="other"/> or lies inside it (segment-wise, ordinal ignore case).</summary>
    public bool IsSameOrInside(LiteralPath other) =>
        Root.Equals(other.Root, StringComparison.OrdinalIgnoreCase)
        && Segments.Count >= other.Segments.Count
        && other.Segments.Select((s, i) => s.Equals(Segments[i], StringComparison.OrdinalIgnoreCase)).All(x => x);

    public override string ToString() => Display;

    /// <summary>Win32 form with the extended prefix of an already validated literal path or root.</summary>
    public static string ToExtended(string display) =>
        display.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + display[2..] : @"\\?\" + display;

    /// <summary>Inverse of <see cref="ToExtended"/> for paths returned by the OS.</summary>
    public static string FromExtended(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
        {
            return @"\\" + path[8..];
        }

        return path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    private static void ValidateSegment(string segment, string path, string paramName, bool rejectTwinNames)
    {
        if (segment.Length == 0)
        {
            throw new ArgumentException($"Path has an empty segment: '{path}'.", paramName);
        }

        if (segment is "." or "..")
        {
            throw new ArgumentException($"Path has a relative segment: '{path}'.", paramName);
        }

        if (segment.Length > MaxSegmentLength)
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "Path segment is longer than 255 characters.");
        }

        if (segment.IndexOfAny(InvalidSegmentChars) >= 0 || segment.Any(c => c < '\u0020'))
        {
            throw new SystemIoException(IoErrorKind.InvalidPath, path, "Path segment has invalid characters.");
        }

        if (rejectTwinNames && (segment.EndsWith('.') || segment.EndsWith(' ')))
        {
            throw new SystemIoException(
                IoErrorKind.InvalidPath, path, "Path segment ends with '.' or ' ' (Win32 would see its twin without them).");
        }
    }
}
