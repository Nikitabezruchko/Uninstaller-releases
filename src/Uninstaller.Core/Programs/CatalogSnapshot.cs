using System.Collections.Immutable;

namespace Uninstaller.Core.Programs;

/// <summary>Immutable catalog state. Programs are ordered by id (ordinal); sorting for display is the UI's job.</summary>
public sealed record CatalogSnapshot(long Version, ImmutableArray<InstalledProgram> Programs, ImmutableDictionary<string, SourceStatus> Sources)
{
    public static CatalogSnapshot Empty { get; } = new(0, [], ImmutableDictionary<string, SourceStatus>.Empty);

    public InstalledProgram? Find(ProgramId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var index = Programs.AsSpan().BinarySearch(new ProgramIdProbe(id.Value));
        return index >= 0 ? Programs[index] : null;
    }

    private readonly struct ProgramIdProbe(string value) : IComparable<InstalledProgram>
    {
        public int CompareTo(InstalledProgram? other) => string.CompareOrdinal(value, other!.Id.Value);
    }
}
