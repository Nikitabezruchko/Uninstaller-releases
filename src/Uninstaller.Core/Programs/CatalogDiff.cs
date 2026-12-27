using System.Collections.Immutable;

namespace Uninstaller.Core.Programs;

public sealed record CatalogDiff(ImmutableArray<ProgramId> Added, ImmutableArray<ProgramId> Removed, ImmutableArray<ProgramId> Changed)
{
    public static CatalogDiff Empty { get; } = new([], [], []);

    public bool IsEmpty => Added.IsEmpty && Removed.IsEmpty && Changed.IsEmpty;

    /// <summary>By id; "changed" — any difference of the program (fields and traits).</summary>
    public static CatalogDiff Between(CatalogSnapshot previous, CatalogSnapshot next)
    {
        var old = previous.Programs.ToDictionary(p => p.Id.Value, StringComparer.Ordinal);
        var added = ImmutableArray.CreateBuilder<ProgramId>();
        var changed = ImmutableArray.CreateBuilder<ProgramId>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var program in next.Programs)
        {
            seen.Add(program.Id.Value);
            if (!old.TryGetValue(program.Id.Value, out var before))
            {
                added.Add(program.Id);
            }
            else if (!before.Equals(program))
            {
                changed.Add(program.Id);
            }
        }

        var removed = previous.Programs.Where(p => !seen.Contains(p.Id.Value)).Select(p => p.Id).ToImmutableArray();
        return new CatalogDiff(added.ToImmutable(), removed, changed.ToImmutable());
    }
}

public sealed class CatalogChangedEventArgs(CatalogSnapshot snapshot, CatalogDiff diff) : EventArgs
{
    public CatalogSnapshot Snapshot { get; } = snapshot;

    public CatalogDiff Diff { get; } = diff;
}
