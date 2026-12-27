using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Firewall;

/// <summary>F-037 FR-1: the proof of where a firewall rule comes from, from the registry stores (read only). Fail closed everywhere.</summary>
internal static class FirewallSources
{
    private const string NameField = "Name=";
    private const string GroupPolicyStore = @"SOFTWARE\Policies\Microsoft\WindowsFirewall\FirewallRules";

    // Below the control set in use.
    private const string LocalStore = @"Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";
    private const string DeviceManagerStore = @"Services\SharedAccess\Parameters\FirewallPolicy\Mdm\FirewallRules";

    /// <summary>The names of the local store and of every policy store. Null = that store cannot be proved, also when it is not known
    /// which control set is in use.</summary>
    public static (HashSet<string>? Local, List<HashSet<string>?> Policy) ReadStores(IRegistry registry, CancellationToken ct)
    {
        HashSet<string>? InUse(string store)
        {
            try
            {
                return NamesOf(registry, ControlSet.Path(registry, store), ct);
            }
            catch (SystemIoException)
            {
                return null;
            }
        }

        return (InUse(LocalStore), [NamesOf(registry, GroupPolicyStore, ct), InUse(DeviceManagerStore)]);
    }

    /// <summary>The names of the rules of one store (the "Name=" field of every value). Null = the store cannot be proved (unreadable, a link,
    /// or a value with more than one "Name=" field — free text such as a description could forge a name). A missing store is an empty set.</summary>
    public static HashSet<string>? NamesOf(IRegistry registry, string subKey, CancellationToken ct)
    {
        try
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            var info = registry.GetKeyInfo(RegistryHive.LocalMachine, RegistryView.Registry64, subKey);
            if (info is null || info.Link != RegistryLinkKind.None)
            {
                return info is null ? names : null; // a missing store is empty; a link is never followed
            }

            foreach (var valueName in registry.GetValueNames(RegistryHive.LocalMachine, RegistryView.Registry64, subKey))
            {
                ct.ThrowIfCancellationRequested();
                if (registry.GetValue(RegistryHive.LocalMachine, RegistryView.Registry64, subKey, valueName) is RegistryStringValue { Value: var data })
                {
                    var fields = data.Split('|').Where(f => f.StartsWith(NameField, StringComparison.Ordinal)).ToList();
                    if (fields.Count > 1)
                    {
                        return null;
                    }

                    if (fields.Count == 1)
                    {
                        names.Add(fields[0][NameField.Length..]);
                    }
                }
            }

            return names;
        }
        catch (SystemIoException)
        {
            return null;
        }
    }

    /// <summary>Local only if the local store has the name and NO policy store does; any store that could not be proved makes it Unknown.</summary>
    public static FirewallRuleSource SourceOf(string? name, HashSet<string>? local, IReadOnlyList<HashSet<string>?> policy)
    {
        if (name is null || local is null || policy.Any(p => p is null))
        {
            return FirewallRuleSource.Unknown;
        }

        return policy.Any(p => p!.Contains(name)) ? FirewallRuleSource.Policy
            : local.Contains(name) ? FirewallRuleSource.Local : FirewallRuleSource.Unknown;
    }
}
