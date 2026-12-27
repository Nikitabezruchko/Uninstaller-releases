using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Scanning.Contents;

/// <summary>
/// S-10 (F-082 FR-6, FR-7) — the single place where the mode of a folder / key finding is chosen. Whole only when the finding is High,
/// has High evidence that covers the contents, the walk saw everything and nothing was excluded or partial, and the finding is not a
/// container of other programs' roots (FR-8). Evidence that does not cover the contents → IfEmpty (AC-13). Otherwise ElementWise.
/// </summary>
internal static class PlanBuilder
{
    /// <summary>S-10: a Low evidence that covers does not lend its coverage to a stronger one that does not (an unconfirmed root that is also
    /// the publisher's folder is ticked by the publisher's name, which proves nothing about the contents).</summary>
    public static bool Covers(Finding finding) =>
        finding.Evidence.Any(e => e.CoversContents && (e.Confidence > Confidence.Low || finding.Confidence == Confidence.Low))
        // F-027 FR-8: a folder of many programs is never covered,
        // whatever else proves them (a word of the program name in the folder name covers too).
        && !finding.Evidence.Any(e => e.Data.ContainsKey(EvidenceDataKeys.SharedFolder));

    public static ContentPlan IfEmpty() => ContentPlan.Create(ContentMode.IfEmpty, [], [], isComplete: false);

    public static ContentPlan Build(Finding finding, WalkSummary walk, bool isContainer)
    {
        if (!Covers(finding))
        {
            return IfEmpty();
        }

        var highCovering = finding.Confidence == Confidence.High
            && finding.Evidence.Any(e => e.CoversContents && e.Confidence == Confidence.High);
        if (highCovering && walk.IsClean && walk.IsComplete && !isContainer)
        {
            return ContentPlan.Create(ContentMode.Whole, [], [], isComplete: true);
        }

        return ContentPlan.Create(ContentMode.ElementWise, walk.Excluded, highCovering ? walk.WholeSubtrees : [], walk.IsComplete);
    }
}

/// <summary>What the walk saw under one finding: clean = no exclusions and no partial folders in the subtree.</summary>
internal sealed record WalkSummary(bool IsClean, bool IsComplete, IReadOnlyList<ExcludedElement> Excluded, IReadOnlyList<FindingTarget> WholeSubtrees);
