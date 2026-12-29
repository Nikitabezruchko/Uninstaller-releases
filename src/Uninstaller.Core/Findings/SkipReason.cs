using System.Collections.Immutable;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Findings;

/// <summary>Why a finding is skipped (F-009 FR-11). Extensible.</summary>
public enum SkipReasonKind
{
    /// <summary>S-06: possibly owned by another installed program.</summary>
    PossiblyOwnedByOtherProgram = 1,

    /// <summary>E4 (F-083).</summary>
    VolumeNotSupported,

    /// <summary>F-070 FR-3: an installed program uses the anti-cheat. Data: <see cref="EvidenceDataKeys.Program"/>.</summary>
    AntiCheatInUse,

    /// <summary>F-070 FR-3: the program list is incomplete (a source of the catalog is not loaded).</summary>
    AntiCheatCatalogIncomplete,

    /// <summary>F-070 FR-3: a game's folder cannot be checked. Data: <see cref="EvidenceDataKeys.Program"/>.</summary>
    AntiCheatCannotVerify,

    /// <summary>F-070 FR-5: a kernel driver of the anti-cheat — shown, never removed automatically.</summary>
    AntiCheatDriver,

    /// <summary>F-057 FR-10: the Uninstall record of a program whose uninstaller refused stays while the program's files are there.</summary>
    ProgramFilesRemain,
}

/// <summary>A foreign program and the evidence in its favour (S-06). Immutable.</summary>
public sealed class ConflictingProgram
{
    /// <exception cref="ArgumentNullException">A null argument.</exception>
    /// <exception cref="ArgumentException">Empty evidence, a null element, or an evidence whose Program != <paramref name="id"/>.</exception>
    public ConflictingProgram(ProgramId id, string displayName, IEnumerable<Evidence> evidence)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(displayName);
        var list = EvidenceList.Build(evidence, nameof(evidence));
        foreach (var item in list)
        {
            if (!item.Program.Equals(id))
            {
                throw new ArgumentException($"Evidence of '{item.Program}' cannot support '{id}'.", nameof(evidence));
            }
        }

        Id = id;
        DisplayName = displayName;
        Evidence = list;
    }

    public ProgramId Id { get; }

    /// <summary>Raw catalog name (data, not UI text).</summary>
    public string DisplayName { get; }

    public IReadOnlyList<Evidence> Evidence { get; }
}

/// <summary>Skip reason: a code with data. Immutable.</summary>
public sealed class SkipReason
{
    private SkipReason(SkipReasonKind kind, IReadOnlyList<ConflictingProgram> programs, IReadOnlyDictionary<string, string> data)
    {
        Kind = kind;
        Programs = programs;
        Data = data;
    }

    public SkipReasonKind Kind { get; }

    /// <summary>Non-empty iff <see cref="SkipReasonKind.PossiblyOwnedByOtherProgram"/>.</summary>
    public IReadOnlyList<ConflictingProgram> Programs { get; }

    public IReadOnlyDictionary<string, string> Data { get; }

    /// <exception cref="ArgumentException">Empty list, a null element or duplicate ids.</exception>
    public static SkipReason PossiblyOwnedBy(IEnumerable<ConflictingProgram> programs)
    {
        ArgumentNullException.ThrowIfNull(programs);
        var list = programs.ToImmutableArray();
        if (list.IsEmpty)
        {
            throw new ArgumentException("At least one conflicting program is required (S-06).", nameof(programs));
        }

        var ids = new HashSet<ProgramId>();
        foreach (var program in list)
        {
            if (program is null)
            {
                throw new ArgumentException("A conflicting program is null.", nameof(programs));
            }

            if (!ids.Add(program.Id))
            {
                throw new ArgumentException($"The program '{program.Id}' is listed twice.", nameof(programs));
            }
        }

        return new SkipReason(SkipReasonKind.PossiblyOwnedByOtherProgram, list, Findings.Evidence.CopyData(null, nameof(programs)));
    }

    /// <summary>Other kinds (F-083 etc.).</summary>
    /// <exception cref="ArgumentException">Undefined kind or <see cref="SkipReasonKind.PossiblyOwnedByOtherProgram"/> (use
    /// <see cref="PossiblyOwnedBy"/>); invalid data (null/duplicate key, null value).</exception>
    public static SkipReason Create(SkipReasonKind kind, IEnumerable<KeyValuePair<string, string>>? data = null)
    {
        if (!Enum.IsDefined(kind) || kind == SkipReasonKind.PossiblyOwnedByOtherProgram)
        {
            throw new ArgumentException($"Use {nameof(PossiblyOwnedBy)} for {SkipReasonKind.PossiblyOwnedByOtherProgram}; got {kind}.", nameof(kind));
        }

        return new SkipReason(kind, ImmutableArray<ConflictingProgram>.Empty, Findings.Evidence.CopyData(data, nameof(data)));
    }
}
