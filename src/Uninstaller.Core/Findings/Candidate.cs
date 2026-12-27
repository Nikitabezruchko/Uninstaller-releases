using System.Collections.Immutable;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Findings;

/// <summary>Provider proposal (F-009 FR-7, S-01): target + non-empty evidence + group. Immutable, thread-safe.</summary>
public sealed class Candidate
{
    /// <param name="skip">F-070: a skip decided by the provider (see <see cref="Skip"/>).</param>
    /// <param name="referencedPaths">F-030 FR-5: normalized paths found in the values of the key — data for S-06 only (F-082).</param>
    /// <exception cref="ArgumentNullException"><paramref name="target"/> or <paramref name="evidence"/> is null.</exception>
    /// <exception cref="ArgumentException">Empty evidence; a null element; group is <see cref="FindingGroup.Skipped"/> or undefined;
    /// a null referenced path.</exception>
    public Candidate(FindingTarget target, FindingGroup group, IEnumerable<Evidence> evidence, IEnumerable<NormalizedPath>? referencedPaths = null, long? sizeBytes = null, SkipReason? skip = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(evidence);
        if (!Enum.IsDefined(group) || group == FindingGroup.Skipped)
        {
            throw new ArgumentException($"A provider cannot propose the group {group} (FR-10).", nameof(group));
        }

        Items = EvidenceList.Build(evidence, nameof(evidence));
        Target = target;
        Group = group;
        Evidence = Items;
        Confidence = EvidenceList.MaxConfidence(Items);
        var paths = referencedPaths?.Distinct().ToImmutableArray() ?? [];
        if (paths.Any(p => p is null))
        {
            throw new ArgumentException("A referenced path is null.", nameof(referencedPaths));
        }

        ReferencedPaths = paths;
        ArgumentOutOfRangeException.ThrowIfNegative(sizeBytes ?? 0, nameof(sizeBytes));
        SizeBytes = sizeBytes;
        Skip = skip;
    }

    /// <summary>F-070: a skip the PROVIDER itself decided (a finding that is only shown, never selectable). The guard still evaluates the
    /// target; an S-06 conflict found later takes precedence. null for every other provider.</summary>
    public SkipReason? Skip { get; }

    /// <summary>F-035 FR-3: size of a single file the provider has already seen (a shortcut); null — unknown.</summary>
    public long? SizeBytes { get; }

    public FindingTarget Target { get; }

    public FindingGroup Group { get; }

    /// <summary>Exact duplicates collapsed, order kept. Read-only.</summary>
    public IReadOnlyList<Evidence> Evidence { get; }

    /// <summary>Max over <see cref="Evidence"/> (S-01).</summary>
    public Confidence Confidence { get; }

    /// <summary>Normalized paths from the values of the key (F-030 FR-5), deduplicated; empty for other candidates.</summary>
    public ImmutableArray<NormalizedPath> ReferencedPaths { get; }

    internal ImmutableArray<Evidence> Items { get; }
}
