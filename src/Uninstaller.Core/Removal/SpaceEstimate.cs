using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Removal;

/// <summary>F-060 FR-2: how complete a byte figure is.</summary>
public enum SpaceCompleteness
{
    /// <summary>Every counted object has a known size (also: nothing to count = 0 B).</summary>
    Exact = 0,

    /// <summary>Some sizes are unknown; the figure is only the known part.</summary>
    KnownPart,

    /// <summary>There are selected files, but no size is known at all.</summary>
    Unknown,
}

/// <summary>One byte figure of F-060.</summary>
public readonly record struct SpaceFigure(long Bytes, SpaceCompleteness Completeness)
{
    public static SpaceFigure Zero => new(0, SpaceCompleteness.Exact);
}

/// <summary>F-060 FR-1: what is freed at once and what only after the quarantine is purged. Estimates only: they never change the selection or the mode.</summary>
public readonly record struct SpaceEstimates(SpaceFigure Now, SpaceFigure AfterPurge)
{
    public static SpaceEstimates Empty => new(SpaceFigure.Zero, SpaceFigure.Zero);
}

/// <summary>
/// F-060: the two estimates of the freed space from the already known selection and sizes (no disk walk, FR-2). Pure and O(n).
/// Quarantine: now = 0, after purge = all selected. Permanent: only single files of the top level of the selection (not inside a
/// selected folder, S-12 of F-055) are freed now; folders and what is inside them go to quarantine. Files waiting for a restart (F-053)
/// free nothing now, which is why "now" is an upper bound for the permanent mode.
/// </summary>
public static class SpaceEstimator
{
    public static SpaceEstimates ForQuarantine(ImmutableArray<Finding> selected) => new(SpaceFigure.Zero, Total(selected, topLevelFilesOnly: false, inverse: false));

    /// <summary>The estimates for the answer "delete permanently". Used only to show the option; it does not enable the mode.</summary>
    public static SpaceEstimates ForPermanent(ImmutableArray<Finding> selected) =>
        new(Total(selected, topLevelFilesOnly: true, inverse: false), Total(selected, topLevelFilesOnly: true, inverse: true));

    // topLevelFilesOnly=false: every counted object. true: only single files outside selected folders (inverse: everything else).
    private static SpaceFigure Total(ImmutableArray<Finding> selected, bool topLevelFilesOnly, bool inverse)
    {
        if (selected.IsDefaultOrEmpty)
        {
            return SpaceFigure.Zero;
        }

        var files = new List<(FileSystemTarget Target, long? Size)>();
        var knownFolders = new HashSet<NormalizedPath>();
        var anyFolders = new HashSet<NormalizedPath>();
        foreach (var finding in selected)
        {
            if (!finding.IsSelectable || finding.Target is not FileSystemTarget target)
            {
                continue; // registry, tasks, services: no bytes (FR-2)
            }

            files.Add((target, finding.SizeBytes));
            if (target.IsDirectory)
            {
                anyFolders.Add(target.Path);
                if (finding.SizeBytes is not null)
                {
                    knownFolders.Add(target.Path);
                }
            }
        }

        long total = 0;
        var incomplete = false;
        var counted = new HashSet<NormalizedPath>();
        var any = false;
        foreach (var (target, size) in files)
        {
            if (!counted.Add(target.Path) || HasAncestorIn(target.Path, knownFolders))
            {
                continue; // a duplicate, or already part of a folder whose size is known (FR-2)
            }

            if (topLevelFilesOnly && (!target.IsDirectory && !HasAncestorIn(target.Path, anyFolders)) == inverse)
            {
                continue;
            }

            any = true;
            if (size is { } known)
            {
                total = known > long.MaxValue - total ? long.MaxValue : total + known;
            }
            else
            {
                incomplete = true;
            }
        }

        if (!any)
        {
            return SpaceFigure.Zero;
        }

        return new(total, !incomplete ? SpaceCompleteness.Exact : total == 0 ? SpaceCompleteness.Unknown : SpaceCompleteness.KnownPart);
    }

    private static bool HasAncestorIn(NormalizedPath path, HashSet<NormalizedPath> folders)
    {
        if (folders.Count == 0)
        {
            return false;
        }

        for (var parent = path.Parent; parent is { } p; parent = p.Parent)
        {
            if (folders.Contains(p))
            {
                return true;
            }
        }

        return false;
    }
}
