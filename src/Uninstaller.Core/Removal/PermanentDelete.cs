using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Removal;

/// <summary>
/// F-055 FR-1: the known size of the selected files and folders against the threshold of F-004. Only a sum STRICTLY above the threshold
/// opens the question. <see cref="IsIncomplete"/>: some counted object has an unknown size, so the real sum may be larger.
/// <see cref="QuarantineDisabled"/> (P-77): the user switched the file quarantine off; that setting is the consent, nothing is asked.
/// </summary>
public sealed record PermanentDeleteAssessment(long KnownBytes, long ThresholdBytes, bool IsIncomplete, bool QuarantineDisabled = false)
{
    public bool Exceeds => KnownBytes > ThresholdBytes;
}

/// <summary>
/// F-055 FR-2 / P-77: the user's one-time consent (the answer of the question, or the switched-off quarantine) to delete permanently for exactly this selection. It cannot be created outside
/// Core (internal constructor) and is accepted by the executor once, for the same findings (by reference), while the reason of the
/// question still holds (<see cref="PermanentDeleteGate.Warrants"/>; S-11, S-12).
/// </summary>
public sealed class PermanentDeleteConsent
{
    private readonly HashSet<Finding> _selected;
    private int _used;

    internal PermanentDeleteConsent(ImmutableArray<Finding> selected, PermanentDeleteAssessment assessment,
        IReadOnlyDictionary<string, FileObjectIdentity> identities)
    {
        Assessment = assessment;
        Identities = identities;
        _selected = new HashSet<Finding>(selected, ReferenceEqualityComparer.Instance);
    }

    public PermanentDeleteAssessment Assessment { get; }

    /// <summary>S1-1: path -> identity. Threshold: the selected top-level files, read at the question; only these are deleted
    /// permanently. Quarantine off (P-77): the selectable files and folders with their content, read at the end of the scan, before
    /// the list was shown; only these are erased, everything else stays in quarantine.</summary>
    internal IReadOnlyDictionary<string, FileObjectIdentity> Identities { get; }

    internal bool Matches(ImmutableArray<Finding> selected) =>
        !selected.IsDefaultOrEmpty && selected.Length == _selected.Count && selected.All(_selected.Contains);

    /// <summary>The answer is valid once: a second use (a re-run of the same plan) is refused.</summary>
    internal bool TryUse() => Interlocked.Exchange(ref _used, 1) == 0;
}

/// <summary>F-055: the estimate and the consent of the permanent deletion. No I/O, no second walk of the tree (FR-1).</summary>
public static class PermanentDeleteGate
{
    /// <summary>Counts selected, selectable file-system findings only. A finding inside a counted folder (its size known) is not counted
    /// again; inside a folder of unknown size the known children are counted (FR-1). Registry and other objects are never counted.</summary>
    public static PermanentDeleteAssessment Assess(ImmutableArray<Finding> selected, long thresholdBytes, bool quarantineDisabled = false)
    {
        if (selected.IsDefaultOrEmpty)
        {
            return new(0, thresholdBytes, false, quarantineDisabled);
        }

        var files = selected.Where(f => f.IsSelectable && f.Target is FileSystemTarget).ToArray();
        var counted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var incomplete = false;
        foreach (var finding in files)
        {
            var path = ((FileSystemTarget)finding.Target).Path;
            if (!counted.Add(path.Value)
                || files.Any(other => other.SizeBytes is not null && other.Target is FileSystemTarget { IsDirectory: true } parent
                    && path.IsDescendantOf(parent.Path)))
            {
                continue;
            }

            if (finding.SizeBytes is { } size)
            {
                total = size > long.MaxValue - total ? long.MaxValue : total + size;
            }
            else
            {
                incomplete = true;
            }
        }

        return new(total, thresholdBytes, incomplete, quarantineDisabled);
    }

    /// <summary>Is there a reason for a permanent deletion: with the quarantine switched off (P-77) — anything is selected (files and
    /// the copies of registry entries, services, tasks alike); otherwise — the known sum is above the threshold.</summary>
    public static bool Warrants(ImmutableArray<Finding> selected, PermanentDeleteAssessment assessment) =>
        !selected.IsDefaultOrEmpty && (assessment.QuarantineDisabled
            ? selected.Any(f => f.IsSelectable)
            : assessment.Exceeds);

    /// <summary>The consent exists only for a confirmed reason (<see cref="Warrants"/>) AND the explicit "delete permanently" answer of the same selection.</summary>
    internal static PermanentDeleteConsent? TryConsent(ImmutableArray<Finding> selected, PermanentDeleteAssessment assessment,
        bool permanentChosen, IReadOnlyDictionary<string, FileObjectIdentity>? identities = null) =>
        permanentChosen && Warrants(selected, assessment)
        && Assess(selected, assessment.ThresholdBytes, assessment.QuarantineDisabled) == assessment
            ? new PermanentDeleteConsent(selected, assessment, identities ?? new Dictionary<string, FileObjectIdentity>()) : null;

    /// <summary>S1-1: the identity of each selectable top-level file of <paramref name="selected"/>. Unreadable = absent = that file
    /// is not deleted permanently. With <paramref name="withFolders"/> (P-77, quarantine off, called at the end of the scan) the
    /// folders and everything in them are recorded too: only recorded objects are erased after the removal. A link is recorded
    /// itself and never entered.</summary>
    internal static Dictionary<string, FileObjectIdentity> CaptureIdentities(ImmutableArray<Finding> selected, IFileSystem files,
        bool withFolders = false, Action? checkCancelled = null)
    {
        var result = new Dictionary<string, FileObjectIdentity>(StringComparer.OrdinalIgnoreCase);
        foreach (var finding in selected.Where(f => f.IsSelectable && f.Target is FileSystemTarget t && (withFolders || !t.IsDirectory)))
        {
            var target = (FileSystemTarget)finding.Target;
            var pending = new Stack<(string Path, bool Enter)>();
            pending.Push((target.Path.Value, target.IsDirectory));
            while (pending.TryPop(out var next))
            {
                checkCancelled?.Invoke();
                try
                {
                    if (files.GetQuarantineSourceIdentity(next.Path) is not { } identity)
                    {
                        continue;
                    }

                    result[next.Path] = identity;
                    if (next.Enter && files.GetQuarantineSource(next.Path) is { IsDirectory: true, IsReparsePoint: false })
                    {
                        foreach (var child in files.ListQuarantineSource(next.Path))
                        {
                            pending.Push((child.Path, child.IsDirectory && !child.IsReparsePoint));
                        }
                    }
                }
                catch (Exception e) when (e is SystemIoException or ArgumentException)
                {
                    // Not recorded - not erased.
                }
            }
        }

        return result;
    }
}
