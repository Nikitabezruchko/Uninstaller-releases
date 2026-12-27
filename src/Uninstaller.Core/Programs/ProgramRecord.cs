using System.Collections.Immutable;

namespace Uninstaller.Core.Programs;

/// <summary>One program as a source reports it. <paramref name="MergeKey"/>: "msi:{GUID}" | "pfn:&lt;PFN&gt;" | "game:&lt;launcher&gt;:&lt;id&gt;";
/// null — never merged. Equal names/publishers/versions mean nothing (F-017 FR-4, FR-5).</summary>
public sealed record ProgramRecord(ProgramId Id, string SourceId, string? MergeKey, int Priority, ProgramData Data, ImmutableArray<string> KeyPaths)
{
    /// <summary>F-068 FR-2: ids of records of OTHER sources that this record explicitly declares to be the same program (a launcher game
    /// and its Uninstall entry). Fail-closed: a target that does not exist, has its own merge key or is claimed by two records is ignored.</summary>
    public ImmutableArray<ProgramId> MergeWith { get; init; } = [];
}
