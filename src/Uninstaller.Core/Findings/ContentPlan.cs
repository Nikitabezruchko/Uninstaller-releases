using System.Collections.Immutable;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Findings;

/// <summary>S-10 (F-082 FR-7): how a folder / registry key finding may be removed.</summary>
public enum ContentMode
{
    /// <summary>The folder/key as a whole: High, covering evidence and nothing foreign or rejected inside.</summary>
    Whole = 1,

    /// <summary>Only the allowed elements of the contents; the folder/key itself only if it becomes empty.</summary>
    ElementWise,

    /// <summary>Only the child findings; the folder/key itself only if it becomes empty (the evidence does not cover the contents).</summary>
    IfEmpty,
}

/// <summary>Why an element of the contents is excluded (F-082 FR-9).</summary>
public enum ExclusionReason
{
    /// <summary>The root of a program outside the owner (foreign or another target): <see cref="ExcludedElement.Programs"/>.</summary>
    ProgramRoot = 1,

    /// <summary>A finding of another removal target.</summary>
    OtherTarget,

    /// <summary>S-06: possibly owned by another program (<see cref="ExcludedElement.Programs"/>).</summary>
    PossiblyOwnedByOtherProgram,

    /// <summary>Rejected by the safety guard; <see cref="ExcludedElement.RuleCode"/> — "S-03", "S-09", …</summary>
    SafetyRule,

    /// <summary>The element could not be read (listing or link state).</summary>
    Inaccessible,

    /// <summary>A registry link inside a key (FR-10): never walked.</summary>
    RegistryLink,

    /// <summary>The contents were not walked (a volume other than a local fixed one).</summary>
    NotWalked,

    /// <summary>S-11 (F-071): a folder of the saves of the same game inside its folder — kept unless its own finding is ticked.</summary>
    OwnSaves,
}

/// <summary>One excluded element of the contents. <paramref name="RuleCode"/> — "S-09" (Findings does not depend on Safety).</summary>
public sealed record ExcludedElement(FindingTarget Target, ExclusionReason Reason, string? RuleCode, ImmutableArray<ProgramId> Programs)
{
    public FindingTarget Target { get; init => field = value ?? throw new ArgumentNullException(nameof(Target)); }
        = Target ?? throw new ArgumentNullException(nameof(Target));

    public ImmutableArray<ProgramId> Programs { get; init => field = value.IsDefault ? [] : value; } = Programs.IsDefault ? [] : Programs;
}

/// <summary>
/// S-10 decision for a folder / key finding (F-082 FR-7..FR-10). Immutable. Invariants: Whole ⇒ no exclusions, complete and no
/// whole subtrees; whole subtrees only for ElementWise. Data for F-049, which re-checks every element before removal (FR-11).
/// </summary>
public sealed class ContentPlan
{
    private ContentPlan(ContentMode mode, ImmutableArray<ExcludedElement> excluded, ImmutableArray<FindingTarget> wholeSubtrees, bool isComplete)
    {
        Mode = mode;
        Excluded = excluded;
        WholeSubtrees = wholeSubtrees;
        IsComplete = isComplete;
    }

    // Post-order allow-list from the actual walk. Publicly constructed plans cannot authorize children.
    internal ImmutableArray<FindingTarget> Included { get; private init; }

    internal ContentPlan WithIncluded(ImmutableArray<FindingTarget> included) =>
        new(Mode, Excluded, WholeSubtrees, IsComplete) { Included = included, TakesEverything = TakesEverything };

    /// <summary>BUG-049-03: a folder of %TEMP% which goes with everything in it, names of other programs too. The screen says so, and
    /// only such a plan is removed that way.</summary>
    public bool TakesEverything { get; private init; }

    internal ContentPlan AsTakingEverything() => Mode == ContentMode.Whole
        ? new(Mode, Excluded, WholeSubtrees, IsComplete) { Included = Included, TakesEverything = true }
        : throw new InvalidOperationException("Only a whole plan takes everything.");

    /// <summary>IfEmpty only: something that is not removed lies inside, so the folder / key itself would stay. For the list, not for the removal.</summary>
    public bool KeepsOthers { get; private init; }

    internal ContentPlan WithOthers() =>
        new(Mode, Excluded, WholeSubtrees, IsComplete) { Included = Included, TakesEverything = TakesEverything, KeepsOthers = true };

    public ContentMode Mode { get; }

    /// <summary>Every excluded element of the subtree (FR-9), in walk order.</summary>
    public ImmutableArray<ExcludedElement> Excluded { get; }

    /// <summary>FR-7: top-most subfolders/subkeys that qualify as "whole" inside an ElementWise plan.</summary>
    public ImmutableArray<FindingTarget> WholeSubtrees { get; }

    /// <summary>The contents were walked completely.</summary>
    public bool IsComplete { get; }

    /// <exception cref="ArgumentException">An undefined mode, a null element, or a broken invariant.</exception>
    public static ContentPlan Create(ContentMode mode, IEnumerable<ExcludedElement> excluded, IEnumerable<FindingTarget> wholeSubtrees, bool isComplete)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        ArgumentNullException.ThrowIfNull(wholeSubtrees);
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentException($"Undefined content mode {mode}.", nameof(mode));
        }

        var excludedList = excluded.ToImmutableArray();
        var wholeList = wholeSubtrees.ToImmutableArray();
        if (excludedList.Any(e => e is null) || wholeList.Any(w => w is null))
        {
            throw new ArgumentException("A content plan element is null.");
        }

        if (mode == ContentMode.Whole && (!excludedList.IsEmpty || !isComplete || !wholeList.IsEmpty))
        {
            throw new ArgumentException("A whole plan has no exclusions, no whole subtrees and a complete walk (S-10).", nameof(mode));
        }

        if (mode != ContentMode.ElementWise && !wholeList.IsEmpty)
        {
            throw new ArgumentException("Whole subtrees exist only inside an element-wise plan.", nameof(wholeSubtrees));
        }

        return new ContentPlan(mode, excludedList, wholeList, isComplete);
    }

    public override string ToString() => $"{Mode} ({Excluded.Length} excluded, complete: {IsComplete})";
}
