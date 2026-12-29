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
/// F-060: the estimates of the freed space from the already known selection and sizes (no disk walk, FR-2). Pure and O(n).
/// Quarantine: now = 0, after purge = all selected.
/// </summary>
public static class SpaceEstimator
{
    public static SpaceEstimates ForQuarantine(ImmutableArray<Finding> selected) => new(SpaceFigure.Zero, Total(selected));

    private static SpaceFigure Total(ImmutableArray<Finding> selected)
    {
        if (selected.IsDefaultOrEmpty)
        {
            return SpaceFigure.Zero;
        }

        var files = new List<(FileSystemTarget Target, long? Size)>();
        var knownFolders = new HashSet<NormalizedPath>();
        foreach (var finding in selected)
        {
            if (!finding.IsSelectable || finding.Target is not FileSystemTarget target)
            {
                continue; // registry, tasks, services: no bytes (FR-2)
            }

            files.Add((target, finding.SizeBytes));
            if (target.IsDirectory && finding.SizeBytes is not null)
            {
                knownFolders.Add(target.Path);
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
