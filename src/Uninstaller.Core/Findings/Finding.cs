using System.Collections.Immutable;

namespace Uninstaller.Core.Findings;

/// <summary>
/// A found trace (F-009 FR-8, FR-9, FR-14). Immutable, thread-safe: no public constructor and no mutators; With* return new
/// instances with the confidence and default selection recomputed. Invariants (checked on every creation): non-empty evidence,
/// owner ∈ targets (by reference), every evidence.Program ∈ targets, children share the owner, size unknown or ≥ 0.
/// </summary>
public sealed class Finding
{
    private readonly RemovalTargets _targets;
    private readonly FindingGroup _providerGroup;
    private readonly ImmutableArray<Evidence> _evidence;
    private readonly ImmutableArray<Finding> _children;

    private Finding(
        FindingTarget target,
        FindingGroup providerGroup,
        ImmutableArray<Evidence> evidence,
        RemovalTarget owner,
        RemovalTargets targets,
        long? sizeBytes,
        SkipReason? skipReason,
        ImmutableArray<Finding> children,
        ContentPlan? contents)
    {
        _targets = targets;
        _providerGroup = providerGroup;
        _evidence = evidence;
        _children = children;
        Target = target;
        Owner = owner;
        SizeBytes = sizeBytes;
        SkipReason = skipReason;
        Group = skipReason is null ? providerGroup : FindingGroup.Skipped;
        Evidence = evidence;
        Children = children;
        Contents = contents;
        Confidence = EvidenceList.MaxConfidence(evidence);
        var selection = DefaultSelection.Evaluate(skipReason is not null, owner, Group, Confidence, target);
        IsSelectable = selection.IsSelectable;
        IsSelectedByDefault = selection.IsSelected;
    }

    public FindingTarget Target { get; }

    /// <summary><see cref="FindingGroup.Skipped"/> iff <see cref="SkipReason"/> is set, else the candidate's group.</summary>
    public FindingGroup Group { get; }

    public IReadOnlyList<Evidence> Evidence { get; }

    /// <summary>Max over <see cref="Evidence"/> — no other way to set it (FR-9).</summary>
    public Confidence Confidence { get; }

    public RemovalTarget Owner { get; }

    /// <summary>null = unknown (≠ 0).</summary>
    public long? SizeBytes { get; }

    public IReadOnlyList<Finding> Children { get; }

    public SkipReason? SkipReason { get; }

    /// <summary>F-082 S-10: null — not a container (file, link, value, service…) or not decided. <see cref="SizeBytes"/> of a folder
    /// with a plan = bytes of the INCLUDED elements of its subtree (FR-9); a link — 0.</summary>
    public ContentPlan? Contents { get; }

    public bool IsSelectable { get; }

    public bool IsSelectedByDefault { get; }

    /// <exception cref="ArgumentNullException">A null required argument.</exception>
    /// <exception cref="ArgumentException">owner ∉ targets (reference); an evidence.Program not in targets; a null child or a child
    /// with another owner; <paramref name="sizeBytes"/> &lt; 0 (ArgumentOutOfRangeException).</exception>
    public static Finding Create(
        Candidate candidate,
        RemovalTarget owner,
        RemovalTargets targets,
        long? sizeBytes = null,
        SkipReason? skipReason = null,
        IEnumerable<Finding>? children = null)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(targets);
        if (!targets.Contains(owner))
        {
            throw new ArgumentException($"The owner '{owner}' is not in the removal targets (FR-12).", nameof(owner));
        }

        RequireProgramsInTargets(candidate.Items, targets, nameof(candidate));
        RequireSize(sizeBytes);
        var childList = children is null ? ImmutableArray<Finding>.Empty : BuildChildren(children, owner);
        return new Finding(candidate.Target, candidate.Group, candidate.Items, owner, targets, sizeBytes, skipReason, childList, null);
    }

    /// <summary>F-028 merge: append, collapse exact duplicates; the confidence is recomputed.</summary>
    /// <exception cref="ArgumentException">A null element or an evidence.Program not in the targets.</exception>
    public Finding WithMergedEvidence(IEnumerable<Evidence> evidence)
    {
        var merged = EvidenceList.Append(_evidence, evidence, nameof(evidence));
        RequireProgramsInTargets(merged, _targets, nameof(evidence));
        return new Finding(Target, _providerGroup, merged, Owner, _targets, SizeBytes, SkipReason, _children, Contents);
    }

    /// <summary>F-082/F-083: the finding moves to <see cref="FindingGroup.Skipped"/> and becomes non-selectable.</summary>
    public Finding WithSkipReason(SkipReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        return new Finding(Target, _providerGroup, _evidence, Owner, _targets, SizeBytes, reason, _children, Contents);
    }

    /// <summary>F-028 FR-8.</summary>
    /// <exception cref="ArgumentException">A null child or a child with another owner.</exception>
    public Finding WithChildren(IEnumerable<Finding> children) =>
        new(Target, _providerGroup, _evidence, Owner, _targets, SizeBytes, SkipReason, BuildChildren(children, Owner), Contents);

    /// <exception cref="ArgumentOutOfRangeException"><paramref name="sizeBytes"/> &lt; 0.</exception>
    public Finding WithSize(long? sizeBytes)
    {
        RequireSize(sizeBytes);
        return new Finding(Target, _providerGroup, _evidence, Owner, _targets, sizeBytes, SkipReason, _children, Contents);
    }

    /// <summary>F-082: the S-10 plan of a folder / registry key finding (null clears it).</summary>
    /// <exception cref="ArgumentException">A plan for a target that is neither a folder nor a registry key.</exception>
    public Finding WithContents(ContentPlan? plan)
    {
        if (plan is not null && Target is not (FileSystemTarget { IsDirectory: true } or RegistryKeyTarget))
        {
            throw new ArgumentException($"A content plan needs a folder or a registry key, not {Target}.", nameof(plan));
        }

        return new Finding(Target, _providerGroup, _evidence, Owner, _targets, SizeBytes, SkipReason, _children, plan);
    }

    public override string ToString() => $"{Target} [{Group}, {Confidence}, owner {Owner}]";

    private static void RequireProgramsInTargets(ImmutableArray<Evidence> evidence, RemovalTargets targets, string paramName)
    {
        foreach (var item in evidence)
        {
            if (targets.Find(item.Program) is null)
            {
                throw new ArgumentException($"Evidence of '{item.Program}' does not belong to a removal target (S-05).", paramName);
            }
        }
    }

    private static void RequireSize(long? sizeBytes)
    {
        if (sizeBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sizeBytes), sizeBytes, "The size must be unknown (null) or non-negative.");
        }
    }

    private static ImmutableArray<Finding> BuildChildren(IEnumerable<Finding> children, RemovalTarget owner)
    {
        ArgumentNullException.ThrowIfNull(children);
        var list = children.ToImmutableArray();
        foreach (var child in list)
        {
            if (child is null)
            {
                throw new ArgumentException("A child finding is null.", nameof(children));
            }

            if (!ReferenceEquals(child.Owner, owner))
            {
                throw new ArgumentException($"A child of '{owner}' is owned by '{child.Owner}'.", nameof(children));
            }
        }

        return list;
    }
}
