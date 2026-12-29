using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;

namespace Uninstaller.Platform.Firewall;

/// <summary>
/// F-052: the details of ONE rule, the removal of ONE rule and the creation of ONE rule. Nothing else is ever changed: no rule groups
/// (<c>EnableRuleGroup</c>), no profile or general settings (<c>RestoreLocalFirewallDefaults</c> and the like), no existing rule.
/// Every operation first walks ALL names (also policy, disabled and foreign rules): a name that cannot be read makes the number of
/// rules of a name unprovable — an exception, nothing is changed. Not run in the sandbox (S-17); what Remove/Add do with a repeated name is
/// checked by hand in a virtual machine.
/// </summary>
internal sealed partial class WindowsFirewall
{
    private const string RuleProgId = "HNetCfg.FWRule";
    private const int DirectionOut = 2; // NET_FW_RULE_DIR_OUT
    private const int ActionBlock = 0; // NET_FW_ACTION_BLOCK

    public Task<FirewallRuleDetailsRead> GetRuleDetailsAsync(string name, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return Task.Run(() => ReadDetails(registry, name, ct), ct);
    }

    public Task<FirewallRemoveResult> RemoveAsync(string name, int expectedCount, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(expectedCount, 1);
        return Task.Run(() => RemoveRule(name, expectedCount, ct), ct);
    }

    public Task<FirewallAddResult> AddAsync(FirewallRuleData data, int expectedExisting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(expectedExisting);
        return Task.Run(() => AddRule(data, expectedExisting, ct), ct);
    }

    // The same comparison as FirewallLocations.SameName in Core (internal there): trimmed, without case. Keep them equal.
    private static bool SameName(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static dynamic OpenRules(out dynamic policyObject)
    {
        var type = Type.GetTypeFromProgID(ProgId) ?? throw NativeErrorMapper.Create(IoErrorKind.NotFound, ProgId, "The firewall policy is not available.");
        policyObject = Activator.CreateInstance(type) ?? throw NativeErrorMapper.Create(IoErrorKind.Other, ProgId, "The firewall policy cannot be created.");
        return policyObject.Rules;
    }

    /// <summary>The name of a rule; a name that cannot be read (or is empty) is an exception: uniqueness would be unprovable.</summary>
    private static string NameOf(object rule)
    {
        string? name;
        try
        {
            name = (string?)((dynamic)rule).Name;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, ProgId);
        }

        return string.IsNullOrWhiteSpace(name)
            ? throw NativeErrorMapper.Create(IoErrorKind.Other, ProgId, "A rule without a readable name exists: uniqueness cannot be proved.")
            : name;
    }

    private static FirewallRuleDetailsRead ReadDetails(IRegistry registry, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (local, policy) = FirewallSources.ReadStores(registry, ct);
        dynamic? policyObject = null;
        dynamic? rules = null;
        try
        {
            rules = OpenRules(out policyObject);
            var matches = 0;
            var found = new List<FirewallRuleDetails>();
            foreach (object rule in rules)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (SameName(NameOf(rule), name) && ++matches <= FirewallRuleDetailsRead.MaxRulesPerName)
                    {
                        found.Add(ReadRule(rule, local, policy));
                    }
                }
                finally
                {
                    Release(rule);
                }
            }

            return new FirewallRuleDetailsRead(matches, found);
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, ProgId);
        }
        finally
        {
            Release((object?)rules);
            Release((object?)policyObject);
        }
    }

    /// <summary>Every parameter of one rule; a property that cannot be read is named in <c>Unreadable</c> (the rule is then never copied).</summary>
    private static FirewallRuleDetails ReadRule(object comRule, HashSet<string>? local, List<HashSet<string>?> policy)
    {
        dynamic rule = comRule;
        var bad = new List<string>();
        T? Get<T>(string property, Func<T?> getter)
        {
            try
            {
                return getter();
            }
            catch (Exception e) when (IsComFailure(e))
            {
                bad.Add(property);
                return default;
            }
        }

        var name = (string)rule.Name;
        var direction = Get("Direction", () => (int)rule.Direction);
        var enabled = Get("Enabled", () => (bool)rule.Enabled);
        var action = Get("Action", () => (int)rule.Action);
        var profiles = Get("Profiles", () => (int)rule.Profiles);
        var package = Get("LocalAppPackageId", () => (string?)rule.LocalAppPackageId);
        var interfaces = Get("Interfaces", () => (object?)rule.Interfaces);
        // R1-1: only null (no interface restriction) or an array of strings is understood; anything else must not read as "all interfaces".
        var interfaceList = interfaces is null ? [] : interfaces is object[] list && list.All(i => i is string) ? list.Cast<string>().ToList() : null;
        if (interfaceList is null)
        {
            bad.Add("Interfaces");
            interfaceList = [];
        }

        var data = new FirewallRuleData(
            name,
            Get("Description", () => (string?)rule.Description),
            Get("ApplicationName", () => (string?)rule.ApplicationName),
            Get("ServiceName", () => (string?)rule.ServiceName),
            Get("Protocol", () => (int)rule.Protocol),
            Get("LocalPorts", () => (string?)rule.LocalPorts),
            Get("RemotePorts", () => (string?)rule.RemotePorts),
            Get("LocalAddresses", () => (string?)rule.LocalAddresses),
            Get("RemoteAddresses", () => (string?)rule.RemoteAddresses),
            Get("IcmpTypesAndCodes", () => (string?)rule.IcmpTypesAndCodes),
            direction == DirectionIn ? FirewallDirection.In : FirewallDirection.Out,
            interfaceList,
            Get("InterfaceTypes", () => (string?)rule.InterfaceTypes),
            enabled,
            Get("Grouping", () => (string?)rule.Grouping),
            profiles,
            Get("EdgeTraversal", () => (bool)rule.EdgeTraversal),
            Get("EdgeTraversalOptions", () => (int)rule.EdgeTraversalOptions),
            action == ActionAllow,
            package,
            Get("LocalUserOwner", () => (string?)rule.LocalUserOwner),
            Get("LocalUserAuthorizedList", () => (string?)rule.LocalUserAuthorizedList),
            Get("RemoteUserAuthorizedList", () => (string?)rule.RemoteUserAuthorizedList),
            Get("RemoteMachineAuthorizedList", () => (string?)rule.RemoteMachineAuthorizedList),
            Get("SecureFlags", () => (int)rule.SecureFlags));
        return new FirewallRuleDetails(DefinitionOf(comRule, name, direction, enabled, action, profiles, package, local, policy), data, bad);
    }

    private static FirewallRemoveResult RemoveRule(string name, int expectedCount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        dynamic? policyObject = null;
        dynamic? rules = null;
        try
        {
            rules = OpenRules(out policyObject);
            var matches = 0;
            string? exact = null;
            foreach (object rule in rules)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var candidate = NameOf(rule);
                    if (SameName(candidate, name))
                    {
                        matches++;
                        exact = candidate;
                    }
                }
                finally
                {
                    Release(rule);
                }
            }

            if (matches == 0)
            {
                return FirewallRemoveResult.NotFound;
            }

            if (matches != expectedCount)
            {
                return FirewallRemoveResult.Ambiguous; // Remove(name) does not say which one: only a set the caller has proved
            }

            ct.ThrowIfCancellationRequested();
            rules.Remove(exact);
            return FirewallRemoveResult.Removed;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, name);
        }
        finally
        {
            Release((object?)rules);
            Release((object?)policyObject);
        }
    }

    private static FirewallAddResult AddRule(FirewallRuleData data, int expectedExisting, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        dynamic? policyObject = null;
        dynamic? rules = null;
        dynamic? created = null;
        try
        {
            rules = OpenRules(out policyObject);
            var existing = 0;
            foreach (object rule in rules)
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (SameName(NameOf(rule), data.Name))
                    {
                        existing++;
                    }
                }
                finally
                {
                    Release(rule);
                }
            }

            if (existing != expectedExisting)
            {
                return FirewallAddResult.AlreadyExists;
            }

            var type = Type.GetTypeFromProgID(RuleProgId) ?? throw NativeErrorMapper.Create(IoErrorKind.NotFound, RuleProgId, "A firewall rule cannot be created.");
            created = Activator.CreateInstance(type) ?? throw NativeErrorMapper.Create(IoErrorKind.Other, RuleProgId, "A firewall rule cannot be created.");

            // The whole rule is built first and added with ONE call: a failure while setting leaves nothing in the firewall.
            // The order matters: the protocol before ports and ICMP types.
            created.Name = data.Name;
            created.Direction = data.Direction == FirewallDirection.In ? DirectionIn : DirectionOut;
            created.Action = data.Allow ? ActionAllow : ActionBlock;
            created.Protocol = data.Protocol;
            SetText((object)created, "Description", data.Description);
            SetText((object)created, "ApplicationName", data.ApplicationName);
            SetText((object)created, "ServiceName", data.ServiceName);
            SetText((object)created, "LocalPorts", data.LocalPorts);
            SetText((object)created, "RemotePorts", data.RemotePorts);
            SetText((object)created, "LocalAddresses", data.LocalAddresses);
            SetText((object)created, "RemoteAddresses", data.RemoteAddresses);
            SetText((object)created, "IcmpTypesAndCodes", data.IcmpTypesAndCodes);
            SetText((object)created, "InterfaceTypes", data.InterfaceTypes);
            SetText((object)created, "Grouping", data.Grouping);
            if (data.Interfaces.Count > 0)
            {
                created.Interfaces = data.Interfaces.Cast<object>().ToArray();
            }

            created.Profiles = data.Profiles;
            if (data.EdgeTraversalOptions != 0)
            {
                created.EdgeTraversalOptions = data.EdgeTraversalOptions;
            }
            else if (data.EdgeTraversal)
            {
                created.EdgeTraversal = true;
            }

            created.Enabled = data.Enabled;
            ct.ThrowIfCancellationRequested();
            rules.Add(created);
            return FirewallAddResult.Created;
        }
        catch (Exception e) when (IsComFailure(e))
        {
            throw Map(e, data.Name);
        }
        finally
        {
            Release((object?)created);
            Release((object?)rules);
            Release((object?)policyObject);
        }
    }

    private static void SetText(object comRule, string property, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return;
        }

        dynamic rule = comRule;
        switch (property)
        {
            case "Description": rule.Description = value; break;
            case "ApplicationName": rule.ApplicationName = value; break;
            case "ServiceName": rule.ServiceName = value; break;
            case "LocalPorts": rule.LocalPorts = value; break;
            case "RemotePorts": rule.RemotePorts = value; break;
            case "LocalAddresses": rule.LocalAddresses = value; break;
            case "RemoteAddresses": rule.RemoteAddresses = value; break;
            case "IcmpTypesAndCodes": rule.IcmpTypesAndCodes = value; break;
            case "InterfaceTypes": rule.InterfaceTypes = value; break;
            case "Grouping": rule.Grouping = value; break;
            default: throw new ArgumentOutOfRangeException(nameof(property), property, "Unknown rule property.");
        }
    }
}
