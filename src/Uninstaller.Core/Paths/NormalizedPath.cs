namespace Uninstaller.Core.Paths;

/// <summary>
/// Normalized file-system path (S-19). Immutable, thread-safe. Created only by <see cref="PathNormalizer"/>.
/// <see cref="Value"/>: root ("X:\" with an upper-case letter, or "\\server\share") + segments joined by '\', no trailing '\'
/// except "X:\". Segments keep their source case (expanded 8.3 — the case returned by the FS). Equality and hashing: ordinal
/// ignore case over <see cref="Value"/> (culture-independent, no Unicode normalization). Links are NOT resolved.
/// </summary>
public sealed class NormalizedPath : IEquatable<NormalizedPath>
{
    private readonly string[] _segments;

    internal NormalizedPath(string rootValue, string[] segments)
    {
        RootValue = rootValue;
        _segments = segments;
        IsUnc = rootValue.StartsWith(@"\\", StringComparison.Ordinal);
        Value = segments.Length == 0
            ? rootValue
            : IsUnc ? rootValue + @"\" + string.Join('\\', segments) : rootValue + string.Join('\\', segments);
    }

    public string Value { get; }

    /// <summary>"C:\" or "\\srv\share".</summary>
    public string RootValue { get; }

    public bool IsUnc { get; }

    public bool IsVolumeRoot => _segments.Length == 0;

    /// <summary>Segments below the root; empty for a root.</summary>
    public IReadOnlyList<string> Segments => _segments;

    /// <summary>Last segment; <see cref="RootValue"/> for a root.</summary>
    public string Name => _segments.Length == 0 ? RootValue : _segments[^1];

    public NormalizedPath Root => IsVolumeRoot ? this : new(RootValue, []);

    /// <summary>Null for a volume root (FR-14).</summary>
    public NormalizedPath? Parent => IsVolumeRoot ? null : new(RootValue, _segments[..^1]);

    /// <summary>Strict ancestor on a segment boundary: "C:\Program Files" is not an ancestor of "C:\Program Files (x86)\X".</summary>
    public bool IsAncestorOf(NormalizedPath other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return _segments.Length < other._segments.Length && SharesPrefixWith(other, _segments.Length);
    }

    /// <summary>Strict descendant.</summary>
    public bool IsDescendantOf(NormalizedPath other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return other.IsAncestorOf(this);
    }

    public bool IsSameOrDescendantOf(NormalizedPath other) => Equals(other) || IsDescendantOf(other);

    /// <summary>The ancestor (or this path) with the first <paramref name="segmentCount"/> segments.</summary>
    internal NormalizedPath Prefix(int segmentCount) =>
        segmentCount == _segments.Length ? this : new(RootValue, _segments[..segmentCount]);

    public bool Equals(NormalizedPath? other) =>
        other is not null && (ReferenceEquals(this, other) || string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase));

    public override bool Equals(object? obj) => Equals(obj as NormalizedPath);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

    public override string ToString() => Value;

    public static bool operator ==(NormalizedPath? left, NormalizedPath? right) => left is null ? right is null : left.Equals(right);

    public static bool operator !=(NormalizedPath? left, NormalizedPath? right) => !(left == right);

    private bool SharesPrefixWith(NormalizedPath other, int count)
    {
        if (!string.Equals(RootValue, other.RootValue, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (var i = 0; i < count; i++)
        {
            if (!string.Equals(_segments[i], other._segments[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
