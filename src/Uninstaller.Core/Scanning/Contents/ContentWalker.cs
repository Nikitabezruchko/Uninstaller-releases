using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Diagnostics;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Scanning.Contents;

/// <summary>Result of the consolidation for one finding (applied when the tree is rebuilt).</summary>
internal sealed record Outcome(ContentPlan? Plan, long? Size, bool SizeFromChildren = false, bool Removed = false, bool HasOthers = false)
{
    public static Outcome Vanished { get; } = new(null, null, Removed: true);

    /// <summary>Fail-safe: "whole" impossible, size unknown.</summary>
    public static Outcome Failed { get; } = new(PlanBuilder.IfEmpty(), null);

    public static Outcome IfEmptyFromChildren { get; } = new(PlanBuilder.IfEmpty(), null, SizeFromChildren: true);
}

/// <summary>Every finding of the scan by target: the walk recognizes other findings among the contents (step 1).</summary>
internal sealed class FindingLookup
{
    private readonly Dictionary<NormalizedPath, Finding> _paths = [];
    private readonly Dictionary<FindingTarget, Finding> _others = [];

    public FindingLookup(IEnumerable<Finding> top)
    {
        var stack = new Stack<Finding>(top);
        while (stack.TryPop(out var finding))
        {
            if (finding.Target is FileSystemTarget file)
            {
                _paths.TryAdd(file.Path, finding);
            }
            else
            {
                _others.TryAdd(finding.Target, finding);
            }

            foreach (var child in finding.Children)
            {
                stack.Push(child);
            }
        }
    }

    /// <summary>The file findings strictly inside the folder.</summary>
    public IEnumerable<Finding> Below(NormalizedPath folder) => _paths.Where(p => p.Key.IsDescendantOf(folder)).Select(p => p.Value);

    public Finding? Find(FindingTarget target) => target is FileSystemTarget file ? _paths.GetValueOrDefault(file.Path) : _others.GetValueOrDefault(target);
}

internal enum ElementKind
{
    File,
    Container,

    /// <summary>A file-system reparse point: included as the link itself (0 bytes), never entered (S-13, AC-14).</summary>
    Link,

    /// <summary>A registry link (FR-10): excluded, never entered.</summary>
    RegistryLink,
    Value,

    /// <summary>Its state could not be read.</summary>
    Inaccessible,
}

internal readonly record struct Element(FindingTarget Target, ElementKind Kind, long Length = 0, ImmutableArray<NormalizedPath> ReferencedPaths = default);

/// <summary>
/// S-10 walk of one folder / key finding (F-082 FR-7..FR-10): an iterative DFS with an explicit stack (no recursion, no link is ever
/// followed), the cancellation token checked on every element (AC-20). For every element: (1) another finding → excluded or a nested
/// holder of the same owner; (2) a root of another program → excluded (files only); (3) the SafetyGuard — the same one as for the
/// candidates, no rule is duplicated here; (4) S-06 with the inherited confidence; (5) included. Read-only.
/// </summary>
internal abstract class ContentWalker(ConsolidationInput input, FindingLookup lookup, ConcurrentDictionary<Finding, Outcome> results, ILogger log)
{
    protected ConsolidationInput Input { get; } = input;

    protected ILogger Log { get; } = log;

    /// <summary>Sizes are counted (files) or unknown (registry).</summary>
    protected abstract bool CountsSize { get; }

    /// <summary>Children of a container. Throws SystemIoException when it cannot be listed.</summary>
    protected abstract List<Element> List(FindingTarget container);

    /// <summary>Step 2 (files only): the excluded element when the path is the root of a program other than the owner.</summary>
    protected virtual ExcludedElement? OtherProgramRoot(Element element, RemovalTarget owner) => null;

    /// <summary>Walks the finding; nested holders of the same owner get their outcomes too. Never throws but for cancellation.</summary>
    /// <param name="kept">Elements which stay whatever else says, with the rule (BUG-049-03: what kept a folder of %TEMP% from
    /// going whole).</param>
    public void Walk(Finding root, CancellationToken ct, IReadOnlyDictionary<NormalizedPath, string>? kept = null)
    {
        var included = new List<FindingTarget>();
        var excluded = new List<ExcludedElement>();
        var maximal = new List<FindingTarget>();
        List<Element> rootElements;
        try
        {
            rootElements = List(root.Target);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            Log.LogInformation("Scan: {Target} vanished before its contents were inspected; the finding is dropped.", FindingAssembler.Describe(root.Target));
            results[root] = Outcome.Vanished;
            return;
        }

        var stack = new Stack<Frame>();
        var rootHolder = Holder(root, excluded, maximal, included);
        stack.Push(new Frame(root.Target, null, rootElements, rootHolder, root.Confidence) { IsClean = !rootHolder.IsContainer });
        while (stack.TryPeek(out var frame))
        {
            if (frame.Next < frame.Elements.Count)
            {
                ct.ThrowIfCancellationRequested();
                var element = frame.Elements[frame.Next++];
                if (kept is not null && element.Kind != ElementKind.Inaccessible && element.Target is FileSystemTarget named
                    && kept.TryGetValue(named.Path, out var rule))
                {
                    excluded.Add(new ExcludedElement(element.Target, ExclusionReason.SafetyRule, rule, []));
                    frame.IsClean = false;
                }
                else if (Visit(element, frame, root, excluded, maximal, included) is { } child)
                {
                    stack.Push(child);
                }

                continue;
            }

            stack.Pop();
            Finish(frame, excluded, maximal, included);
            if (frame.Parent is not null && !frame.NeverIncludedItself)
            {
                included.Add(frame.Target);
            }
        }
    }

    /// <summary>Is there anything directly inside that is not a finding of the same owner? One listing, nothing is entered.</summary>
    public bool HasOthers(Finding finding)
    {
        try
        {
            return List(finding.Target).Any(e => e.Kind is ElementKind.Inaccessible or ElementKind.RegistryLink
                || lookup.Find(e.Target) is not { SkipReason: null } inner || !ReferenceEquals(inner.Owner, finding.Owner));
        }
        catch (SystemIoException e)
        {
            return e.Kind != IoErrorKind.NotFound;
        }
    }

    private HolderState Holder(Finding finding, List<ExcludedElement> excluded, List<FindingTarget> maximal, List<FindingTarget> included) =>
        new(finding, excluded.Count, maximal.Count, included.Count, Input.Containers.Contains(finding.Target));

    private Frame? Visit(Element element, Frame frame, Finding root, List<ExcludedElement> excluded, List<FindingTarget> maximal, List<FindingTarget> included)
    {
        var owner = root.Owner;

        void Exclude(ExclusionReason reason, string? rule, ImmutableArray<ProgramId> programs)
        {
            excluded.Add(new ExcludedElement(element.Target, reason, rule, programs));
            frame.IsClean = false;
        }

        switch (element.Kind)
        {
            case ElementKind.Inaccessible:
                Exclude(ExclusionReason.Inaccessible, null, []);
                frame.IsComplete = false;
                return null;
            case ElementKind.RegistryLink:
                Exclude(ExclusionReason.RegistryLink, null, []);
                return null;
        }

        // 1. Another finding.
        if (lookup.Find(element.Target) is { } other)
        {
            if (other.SkipReason is { } skip)
            {
                Exclude(ExclusionReason.PossiblyOwnedByOtherProgram, null, [.. skip.Programs.Select(p => p.Id)]);
                return null;
            }

            if (!ReferenceEquals(other.Owner, owner))
            {
                Exclude(ExclusionReason.OtherTarget, null, [other.Owner.Program]);
                return null;
            }

            if (other.Group == FindingGroup.Saves && element.Kind == ElementKind.Container)
            {
                // S-11 (F-071): the saves of the same game stay with the folder unless THEIR finding is chosen; it is walked on its own.
                Exclude(ExclusionReason.OwnSaves, null, []);
                return null;
            }

            if (element.Kind == ElementKind.Container && !PlanBuilder.Covers(other)
                && other.Evidence.Any(e => e.Data.ContainsKey(EvidenceDataKeys.SharedFolder)))
            {
                // S-10 (P-93): a shared folder / key never inherits the coverage of the one around it - only its own findings go,
                // each planned on its own; what else lies there may be anybody's.
                Exclude(ExclusionReason.SafetyRule, "S-10", []);
                return null;
            }

            if (element.Kind != ElementKind.Container)
            {
                included.Add(element.Target);
            }

            // The same owner: its own evidence takes over for its subtree (it passed the guard and S-06 as a candidate).
            switch (element.Kind)
            {
                case ElementKind.Container:
                    var inherited = PlanBuilder.Covers(other) ? other.Confidence : frame.Inherited;
                    var holder = Holder(other, excluded, maximal, included);
                    return Enter(element, frame, holder, inherited, partial: holder.IsContainer);
                case ElementKind.File:
                    results[other] = new Outcome(null, element.Length);
                    frame.Size += element.Length;
                    return null;
                case ElementKind.Link:
                    results[other] = new Outcome(null, 0);
                    return null;
                default:
                    return null;
            }
        }

        // 2. The root of another program (files).
        if (OtherProgramRoot(element, owner) is { } programRoot)
        {
            excluded.Add(programRoot);
            frame.IsClean = false;
            return null;
        }

        // 3. The guard.
        var partial = false;
        Input.BeforeRecheck?.Invoke(element.Target);
        var verdict = Input.BeforeRecheck is null
            ? Input.Guard.Evaluate(element.Target, Input.Safety)
            : Input.Guard.Recheck(element.Target, Input.Safety);
        if (Input.BeforeRecheck is not null && verdict.IsAllowed
            && (verdict.Target != element.Target || (element.Kind == ElementKind.Link) != (verdict.TargetLink == TargetLinkKind.ReparsePoint)))
        {
            Exclude(ExclusionReason.Inaccessible, "S-14", []);
            return null;
        }
        if (!verdict.IsAllowed)
        {
            if (Input.BeforeRecheck is null && element.Kind == ElementKind.Container && element.Target is FileSystemTarget folder
                && verdict is { Rule: SafetyRuleId.S05, Reason: SafetyReason.ContainsOtherProgramRoot }
                && Input.Guard.EvaluateContainer(folder, Input.Safety).IsAllowed)
            {
                partial = true;
            }
            else
            {
                var rule = verdict.Rule ?? SafetyRuleId.S19;
                if (verdict.Reason == SafetyReason.CheckFailed)
                {
                    // The element could not be checked (e.g. access denied): it is shown as inaccessible
                    // and the holder can no longer be removed as a whole.
                    Exclude(ExclusionReason.Inaccessible, rule.ToCode(), verdict.Programs.IsDefault ? [] : verdict.Programs);
                    frame.IsComplete = false;
                }
                else
                {
                    Exclude(ExclusionReason.SafetyRule, rule.ToCode(), verdict.Programs.IsDefault ? [] : verdict.Programs);
                }


                Log.LogRejection(new SafetyRejection(
                    rule,
                    Input.BeforeRecheck is null ? SafetyStage.Search : SafetyStage.Recheck,
                    FindingAssembler.Describe(element.Target),
                    "contents",
                    owner.Program.Value,
                    verdict.Programs.IsDefaultOrEmpty ? null : string.Join(",", verdict.Programs.Select(p => p.Value))));
                return null;
            }
        }

        // 4. S-06 with the inherited confidence.
        var conflicts = Input.Resolver.FindConflicts(element.Target, frame.Inherited, element.ReferencedPaths.IsDefault ? [] : element.ReferencedPaths);
        if (!conflicts.IsEmpty && !OwnedFolderContent.Exempts(lookup, owner, element.Target, conflicts))
        {
            Exclude(ExclusionReason.PossiblyOwnedByOtherProgram, null, [.. conflicts.Select(c => c.Id)]);
            return null;
        }

        // 5. Included. Containers are appended only after a successful listing and after their children.
        if (element.Kind != ElementKind.Container)
        {
            included.Add(element.Target);
        }

        switch (element.Kind)
        {
            case ElementKind.File:
                frame.Size += element.Length;
                return null;
            case ElementKind.Container:
                return Enter(element, frame, null, frame.Inherited, partial);
            default:
                return null; // a link (0 bytes) or a value
        }
    }

    private Frame? Enter(Element element, Frame parent, HolderState? holder, Confidence inherited, bool partial)
    {
        List<Element> children;
        try
        {
            children = List(element.Target);
        }
        catch (SystemIoException e)
        {
            Log.LogInformation(e, "Scan: contents of {Target} cannot be listed ({Kind}); excluded.", FindingAssembler.Describe(element.Target), e.Kind);
            parent.IsClean = false;
            parent.IsComplete = false;
            parent.Excluded.Add(element.Target);
            return null;
        }

        return new Frame(element.Target, parent, children, holder, inherited) { IsClean = !partial, NeverIncludedItself = partial };
    }

    private void Finish(Frame frame, List<ExcludedElement> excluded, List<FindingTarget> maximal, List<FindingTarget> included)
    {
        foreach (var target in frame.Excluded)
        {
            excluded.Add(new ExcludedElement(target, ExclusionReason.Inaccessible, null, []));
        }

        frame.Excluded.Clear();
        var clean = frame.IsClean && frame.IsComplete;
        if (!clean)
        {
            maximal.AddRange(frame.CleanChildren);
        }

        if (frame.Holder is { } holder)
        {
            var walk = new WalkSummary(
                clean,
                frame.IsComplete,
                excluded.GetRange(holder.ExcludedStart, excluded.Count - holder.ExcludedStart),
                maximal.GetRange(holder.WholeStart, maximal.Count - holder.WholeStart));
            var plan = PlanBuilder.Build(holder.Finding, walk, holder.IsContainer);
            if (plan.Mode == ContentMode.ElementWise || Input.BeforeRecheck is not null)
            {
                plan = plan.WithIncluded([.. included.Skip(holder.IncludedStart)]);
            }

            results[holder.Finding] = plan.Mode == ContentMode.IfEmpty
                ? Outcome.IfEmptyFromChildren
                : new Outcome(plan, CountsSize ? frame.Size : null);
        }

        if (frame.Parent is { } parent)
        {
            parent.Size += frame.Size;
            parent.IsComplete &= frame.IsComplete;
            if (clean)
            {
                parent.CleanChildren.Add(frame.Target);
            }
            else
            {
                parent.IsClean = false;
            }
        }
    }

    private sealed record HolderState(Finding Finding, int ExcludedStart, int WholeStart, int IncludedStart, bool IsContainer);

    private sealed class Frame(FindingTarget target, Frame? parent, List<Element> elements, HolderState? holder, Confidence inherited)
    {
        public FindingTarget Target { get; } = target;

        public Frame? Parent { get; } = parent;

        public List<Element> Elements { get; } = elements;

        public HolderState? Holder { get; } = holder;

        public Confidence Inherited { get; } = inherited;

        public int Next { get; set; }

        public bool IsClean { get; set; } = true;

        /// <summary>BUG-P20-01: a folder with roots of other programs below is never removed itself (the guard refuses it, S-05): not "included".</summary>
        public bool NeverIncludedItself { get; init; }

        public bool IsComplete { get; set; } = true;

        public long Size { get; set; }

        public List<FindingTarget> CleanChildren { get; } = [];

        /// <summary>Child containers that could not be listed, reported when the frame finishes.</summary>
        public List<FindingTarget> Excluded { get; } = [];
    }
}
