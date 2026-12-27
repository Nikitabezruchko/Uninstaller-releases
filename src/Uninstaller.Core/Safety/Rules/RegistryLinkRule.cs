using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>
/// S-04/S-08 for registry links (FR-24 – FR-26, ADR-009 p.6). Always reads the key kind afresh (cheap): IRegistry.GetKeyInfo
/// describes the last segment without following it; System links in intermediate segments are transparent, a Foreign one is
/// LinkInPath. Other errors propagate — CheckFailed (AC-44).
/// </summary>
internal sealed class RegistryLinkRule(GuardServices services) : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S04;

    public SafetyVerdict? Check(SafetyCheck check)
    {
        var (key, isKeyTarget) = check.Target switch
        {
            RegistryKeyTarget k => (k.Key, true),
            RegistryValueTarget v => (v.Key, false),
            AssociationResetTarget r => (r.ExtensionKey, false),
            _ => ((RegistryPath?)null, false),
        };
        if (key is null)
        {
            return null;
        }

        RegistryKeyInfo? info;
        try
        {
            info = services.Registry.GetKeyInfo(key.Hive, RegistryView.Registry64, key.PhysicalSubKey);
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.LinkInPath)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S04, SafetyReason.LinkInRegistryPath, key.ToString());
        }

        if (info is null || !info.IsLink)
        {
            return null;
        }

        if (!isKeyTarget)
        {
            return SafetyVerdict.Reject(SafetyRuleId.S04, SafetyReason.RegistryLink, key.ToString());
        }

        return info.Link == RegistryLinkKind.System
            ? SafetyVerdict.Reject(SafetyRuleId.S04, SafetyReason.SystemRegistryLink, key.ToString())
            : SafetyVerdict.Allow(check.Target, TargetLinkKind.RegistryLink);
    }
}
