using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>
/// One top-down pass over the existing part of a file target's path, using directory listings (design §5.4):
/// the quarantine marker in any ancestor or in the target folder (S-03 FR-12), case twins (S-19, ADR-010 p.3), a reparse point
/// as an ancestor below the volume root (S-13 FR-21), the target itself being a link (FR-22 — allowed, only the link is
/// removed), a file in a volume root (S-03). Missing ancestors are not checked (AC-37).
/// </summary>
internal sealed class FileSystemWalkRule(GuardServices services) : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S13;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        if (check.Target is not FileSystemTarget target)
        {
            return null;
        }

        var path = target.Path;
        var segments = path.Segments;
        var count = segments.Count;
        if (check.Context.IsRestore && count == 1 && !target.IsDirectory)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.VolumeRootFile, path.Value);
        }

        for (var i = 0; i < count; i++)
        {
            var listing = services.Listing(check, path.Prefix(i).Value, segments[i]);
            if (Problem(listing) is { } problem)
            {
                return problem.IsAllowed ? null : problem;
            }

            var matches = listing.Find(segments[i]);
            if (matches.Count == 0)
            {
                // A custom short alias can contain no tilde. A missing name which still opens is ambiguous.
                var prefix = path.Prefix(i + 1).Value;
                return (check.Context.IsRestore ? services.FileSystem.GetQuarantineSource(prefix) is null
                    : services.FileSystem.TryGetLongPath(prefix) is null) ? null
                    : SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.NotNormalizable, prefix);
            }

            if (matches.Count > 1)
            {
                return SafetyVerdict.Reject(SafetyRuleId.S19, SafetyReason.AmbiguousCaseName, matches[0].Path);
            }

            var entry = matches[0];
            if (i < count - 1)
            {
                if (entry.IsReparsePoint)
                {
                    return SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.ReparsePointInPath, entry.Path);
                }

                if (!entry.IsDirectory)
                {
                    // Nothing below a file exists.
                    return null;
                }

                continue;
            }

            if (count == 1 && !entry.IsDirectory)
            {
                return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.VolumeRootFile, entry.Path);
            }

            if (entry.IsReparsePoint)
            {
                if (entry.Attributes.HasFlag(FileAttributes.System))
                {
                    return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.ProtectedFolder, entry.Path);
                }

                // FR-22: the link itself is the target; what is behind it is never looked at.
                return SafetyVerdict.Allow(target, TargetLinkKind.ReparsePoint);
            }

            if (entry.IsDirectory)
            {
                // FR-12: the marker inside the target folder itself.
                var own = services.Listing(check, path.Value, string.Empty);
                if (Problem(own) is { IsAllowed: false } ownProblem)
                {
                    return ownProblem;
                }
            }
        }

        return null;
    }

    /// <summary>Allowed verdict — the path ends here (NotFound); a rejection — stop; null — the listing is usable and has no marker.</summary>
    private static SafetyVerdict? Problem(DirectoryListing listing)
    {
        switch (listing.Error)
        {
            case null:
                return listing.Marker is { } marker
                    ? SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.QuarantineMarker, marker.Path)
                    : null;
            case IoErrorKind.NotFound:
                return PathEnds;
            case IoErrorKind.WrongEntryType:
                // The folder was replaced by a link (or a file) between the levels of the walk.
                return SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.ReparsePointInPath, listing.Path);
            default:
                return SafetyVerdict.Reject(SafetyRuleId.S13, SafetyReason.CheckFailed, listing.Path);
        }
    }

    private static readonly SafetyVerdict PathEnds = new() { IsAllowed = true };
}
