using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>S-03, lexical part (FR-9 – FR-11, FR-14): volume roots, protected locations, the marker name, files in a volume
/// root, quarantine folders of the settings (read on every call).</summary>
internal sealed class ProtectedPathRule(GuardServices services) : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S03;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        if (check.Target is not FileSystemTarget target)
        {
            return null;
        }

        // Read first: a failure is a rejection for ANY file target (AC-4), whatever else would decide.
        var settings = services.Settings.Current;
        var protectedPaths = services.ProtectedPaths(check);
        if (protectedPaths.MissingRequired is { } missing)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.CheckFailed, missing);
        }

        var path = target.Path;
        if (path.IsVolumeRoot)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.VolumeRoot, path.Value);
        }

        if (path.Segments.Any(s => s.Equals(QuarantineMarker.FileName, StringComparison.OrdinalIgnoreCase)))
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.QuarantineMarker, path.Value);
        }

        if (protectedPaths.Match(path) is { } match)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, match.Reason, match.Subject);
        }

        if (path.Segments.Count == 1 && !target.IsDirectory)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.VolumeRootFile, path.Value);
        }

        foreach (var folder in services.QuarantineFolders(check, settings).Folders)
        {
            if (path.Equals(folder) || path.IsAncestorOf(folder))
            {
                return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.ProtectedFolder, folder.Value);
            }

            if (path.IsDescendantOf(folder))
            {
                return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.InsideProtectedFolder, folder.Value);
            }
        }

        return null;
    }
}
