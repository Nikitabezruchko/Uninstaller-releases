using System.Collections;

namespace Uninstaller.Core.Settings;

/// <summary>Immutable list of paths with value equality (ordinal, order-sensitive), so <see cref="AppSettings"/> compares by value.</summary>
public sealed class PathList : IReadOnlyList<string>, IEquatable<PathList>
{
    private readonly string[] _items;

    public PathList(IEnumerable<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = [.. items];
        if (_items.Any(i => i is null))
        {
            throw new ArgumentException("A path list cannot contain null.", nameof(items));
        }
    }

    public static PathList Empty { get; } = new([]);

    public int Count => _items.Length;

    public string this[int index] => _items[index];

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(PathList? other) =>
        other is not null && (ReferenceEquals(this, other) || _items.AsSpan().SequenceEqual(other._items));

    public override bool Equals(object? obj) => Equals(obj as PathList);

    public override int GetHashCode()
    {
        var hash = default(HashCode);
        foreach (var item in _items)
        {
            hash.Add(item, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }

    public override string ToString() => "[" + string.Join(", ", _items) + "]";
}
