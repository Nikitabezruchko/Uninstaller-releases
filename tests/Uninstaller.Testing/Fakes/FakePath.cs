using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>
/// Parsed absolute Windows path: root ("C:\" or "\\server\share\") plus segments. Independent of the host OS.
/// Deliberately strict: the fake must not be more forgiving than F-007 normalization. Paths are literal (ADR-009 p.7):
/// nothing is trimmed or collapsed.
/// </summary>
internal sealed class FakePath
{
    public const int MaxPathLength = 32_767;
    public const int MaxSegmentLength = 255;

    private static readonly char[] InvalidSegmentChars = ['<', '>', ':', '"', '|', '?', '*'];

    private FakePath(string root, IReadOnlyList<string> segments)
    {
        Root = root;
        Segments = segments;
    }

    /// <summary>"C:\" (upper-case letter) or "\\server\share\" as given.</summary>
    public string Root { get; }

    public IReadOnlyList<string> Segments { get; }

    public bool IsRoot => Segments.Count == 0;

    public string LastSegment => Segments[^1];

    /// <summary>Path as an argument of an IFileSystem operation: a segment ending with '.' or ' ' is InvalidPath (ADR-009 p.7).</summary>
    /// <exception cref="ArgumentException">Not a fully qualified '\' path, or has "\\?\", ".", "..", empty segments.</exception>
    /// <exception cref="SystemIoException">InvalidPath: too long, segment too long, invalid characters, trailing '.' or ' '.</exception>
    public static FakePath Parse(string path, string? paramName = "path") => Parse(path, paramName, rejectTwinNames: true);

    /// <summary>Path in world setup: names ending with '.' or ' ' are accepted (the world may contain them, created via "\\?\").</summary>
    public static FakePath ParseSetup(string path, string? paramName = "path") => Parse(path, paramName, rejectTwinNames: false);

    public static FakePath FromParts(string root, IEnumerable<string> segments) => new(root, [.. segments]);

    public FakePath Parent() => IsRoot ? this : new FakePath(Root, [.. Segments.Take(Segments.Count - 1)]);

    public FakePath Child(string name) => new(Root, [.. Segments, name]);

    public override string ToString() => Combine(Root, Segments);

    public static string Combine(string root, IEnumerable<string> segments) => root + string.Join('\\', segments);

    private static FakePath Parse(string path, string? paramName, bool rejectTwinNames)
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
                // "C:\\" — the root followed by an empty segment (R1-8).
                throw new ArgumentException($"Path has an empty segment: '{path}'.", paramName);
            }
        }

        var segments = rest.Length == 0 ? [] : rest.Split('\\');
        foreach (var segment in segments)
        {
            ValidateSegment(segment, path, paramName, rejectTwinNames);
        }

        return new FakePath(root, segments);
    }

    private static void ValidateSegment(string segment, string path, string? paramName, bool rejectTwinNames)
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
