using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Shell;

namespace Uninstaller.Core.Safety.Rules;

/// <summary>S-04, lexical (FR-15 – FR-19). Physical form only, so both views of one key are judged the same.</summary>
internal sealed class ProtectedRegistryRule : ISafetyRule
{
    public SafetyRuleId Id => SafetyRuleId.S04;

    public SafetyVerdict? Check(SafetyCheck check) => check.Target switch
    {
        RegistryKeyTarget key => CheckKey(key),
        RegistryValueTarget value => CheckValue(value),
        AssociationResetTarget reset => CheckReset(reset),
        _ => null,
    };

    private static SafetyVerdict? CheckKey(RegistryKeyTarget target)
    {
        var key = target.Key;
        if (key.IsHiveRoot)
        {
            return Reject(SafetyReason.ProtectedKey, key);
        }

        if (!ProtectedRegistryKeys.IsInAllowedSubtrees(key))
        {
            return Reject(SafetyReason.OutsideAllowedSubtrees, key);
        }

        // S-04: the keys of the own context menu item and the own list entry are not leftovers of any program.
        if (ProtectedRegistryKeys.IsProtectedKey(key) || ExplorerMenuKeys.Covers(key) || InstallerIdentity.Covers(key))
        {
            return Reject(SafetyReason.ProtectedKey, key);
        }

        // FR-17: an extension key and any of its subkeys are never deleted (S-16).
        return ProtectedRegistryKeys.ExtensionSegmentIndex(key) >= 0 ? Reject(SafetyReason.ExtensionKey, key) : null;
    }

    private static SafetyVerdict? CheckValue(RegistryValueTarget target)
    {
        var key = target.Key;
        if (!ProtectedRegistryKeys.IsInAllowedSubtrees(key))
        {
            return Reject(SafetyReason.OutsideAllowedSubtrees, key);
        }

        if (ExplorerMenuKeys.Covers(key) || InstallerIdentity.Covers(key)
            || (SharedRegistryLocations.CoversCompatibilityLayers(key) && SharedRegistryLocations.Classify(key) != SharedLocation.CompatibilityLayers))
        {
            return Reject(SafetyReason.ProtectedKey, key);
        }

        if (target.ValueName.Length == 0)
        {
            if (ProtectedRegistryKeys.IsProtectedKey(key))
            {
                return Reject(SafetyReason.ProtectedKeyDefaultValue, key);
            }

            if (ProtectedRegistryKeys.IsExtensionKeyItself(key))
            {
                // For an extension only the handler is reset (FR-19), never by deleting its default value.
                return Reject(SafetyReason.ExtensionKey, key);
            }
        }

        // S-08: a value in a shared key is allowed; ownership is the provider's proof.
        return null;
    }

    private static SafetyVerdict? CheckReset(AssociationResetTarget target)
    {
        var key = target.ExtensionKey;
        var valid = ProtectedRegistryKeys.IsInAllowedSubtrees(key)
            && ProtectedRegistryKeys.IsResettableExtensionKey(key)
            && !string.IsNullOrWhiteSpace(target.ProgId);
        return valid ? null : Reject(SafetyReason.InvalidAssociationReset, key);
    }

    private static SafetyVerdict Reject(SafetyReason reason, Paths.RegistryPath key) =>
        SafetyVerdict.Reject(SafetyRuleId.S04, reason, key.ToString());
}
