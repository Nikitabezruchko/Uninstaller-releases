namespace Uninstaller.Core.Paths;

/// <summary>Lexical helpers of F-007: segment checks and the 8.3 shape. Pure.</summary>
internal static class PathSyntax
{
    public const int MaxSegmentLength = 255;

    /// <summary>FR-9, FR-10: checks one source segment (not "." or ".."). None if acceptable.</summary>
    public static PathRejectReason CheckSegment(string segment)
    {
        foreach (var c in segment)
        {
            if (c < '\u0020' || c is '<' or '>' or '"' or '|' or '?' or '*')
            {
                return PathRejectReason.InvalidCharacters;
            }
        }

        if (segment.Contains(':', StringComparison.Ordinal))
        {
            return PathRejectReason.AlternateDataStream;
        }

        if (segment.EndsWith('.') || segment.EndsWith(' '))
        {
            return PathRejectReason.AmbiguousSegment;
        }

        return segment.Length > MaxSegmentLength ? PathRejectReason.TooLong : PathRejectReason.None;
    }

    /// <summary>FR-11: looks like an 8.3 alias — '~' immediately followed by a digit ("PROGRA~1").</summary>
    public static bool LooksLikeShortName(string segment)
    {
        for (var i = segment.IndexOf('~', StringComparison.Ordinal); i >= 0 && i < segment.Length - 1; i = segment.IndexOf('~', i + 1))
        {
            if (char.IsAsciiDigit(segment[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsDriveRooted(string value) =>
        value.Length >= 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\';
}
