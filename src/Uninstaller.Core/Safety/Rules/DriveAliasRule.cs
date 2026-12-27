using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>S-03 FR-13: a drive letter that is an alias (subst) of a folder may hide a protected folder. "Cannot tell" throws —
/// the guard turns it into CheckFailed (AC-46). S-12 also rejects UNC and unsupported volumes.</summary>
internal sealed class DriveAliasRule(GuardServices services) : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S03;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        if (check.Target is not FileSystemTarget target)
        {
            return null;
        }

        var root = target.Path.RootValue;
        if (target.Path.IsUnc)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S12, SafetyReason.UnsupportedVolume, root);
        }

        var alias = check.IsRecheck
            ? services.Environment.GetDriveAliasTarget(root)
            : check.Context.Cache.GetDriveAlias(root[0], () => services.Environment.GetDriveAliasTarget(root));
        if (alias is not null)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S03, SafetyReason.DriveAlias, alias);
        }

        bool Supported() => VolumePolicy.Resolve(services.Environment, root) is not null;
        var supported = check.IsRecheck ? Supported() : check.Context.Cache.SupportsVolume(root[0], Supported);
        return supported ? null : SafetyVerdict.Reject(SafetyRuleId.S12, SafetyReason.UnsupportedVolume, root);
    }
}
