using System.Runtime.InteropServices;

using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;

namespace Uninstaller.Platform.Firewall;

/// <summary>
/// Windows Firewall (COM "HNetCfg.FwPolicy2", late bound) — F-037 reads <c>Rules</c> and the getters of a rule; F-052 (the Write part)
/// removes ONE rule by name and adds ONE rule (nothing else: no groups, profiles or general settings). The constructor touches nothing. A rule that cannot be read is its own entry (with its
/// name when known), the rest are read. <c>Rules</c> mixes local and policy rules, so the ORIGIN is proved from the registry stores
/// (read-only): a rule is <see cref="FirewallRuleSource.Local"/> only if the local store has it and no policy store does; a store that
/// cannot be read makes every rule <see cref="FirewallRuleSource.Unknown"/> (fail closed), and so does a rule the local store does not show.
/// A COM object is passed to a method as <c>object</c>: a call with a <c>dynamic</c> argument is bound anew for every COM object
/// (about 0.5 ms each, so a pass over hundreds of rules took half a second instead of 15 ms).
/// </summary>
internal sealed partial class WindowsFirewall(IRegistry registry) : IFirewall
{
    private const string ProgId = "HNetCfg.FwPolicy2";
    private const int DirectionIn = 1; // NET_FW_RULE_DIR_IN
    private const int ActionAllow = 1; // NET_FW_ACTION_ALLOW
    private const int HResultAccessDenied = unchecked((int)0x80070005);

    public Task<IReadOnlyList<FirewallRuleRead>> GetRulesAsync(CancellationToken ct) => Task.Run(() => ReadAll(registry, ct), ct);

    private static IReadOnlyList<FirewallRuleRead> ReadAll(IRegistry registry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (local, policy) = FirewallSources.ReadStores(registry, ct);
        dynamic? policyObject = null;
        dynamic? rules = null;
        try
        {
            var type = Type.GetTypeFromProgID(ProgId) ?? throw NativeErrorMapper.Create(IoErrorKind.NotFound, ProgId, "The firewall policy is not available.");
            policyObject = Activator.CreateInstance(type) ?? throw NativeErrorMapper.Create(IoErrorKind.Other, ProgId, "The firewall policy cannot be created.");
            rules = policyObject.Rules;
            var result = new List<FirewallRuleRead>();
            foreach (object rule in rules)
            {
                ct.ThrowIfCancellationRequested();
                result.Add(ReadEntry(rule, local, policy));
            }

            return result;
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

    private static FirewallRuleRead ReadEntry(object comRule, HashSet<string>? local, List<HashSet<string>?> policy)
    {
        string? name = null;
        try
        {
            dynamic rule = comRule;
            name = (string?)rule.Name;
            int direction = rule.Direction;
            bool enabled = rule.Enabled;
            int action = rule.Action;
            int profiles = rule.Profiles;
            var package = (string?)rule.LocalAppPackageId; // INetFwRule3; a failure is a read error of this one rule

            return new FirewallRuleRead(name, name is null ? null : DefinitionOf(comRule, name, direction, enabled, action, profiles, package, local, policy),
                name is null ? IoErrorKind.Other : null);
        }
        catch (Exception e) when (IsComFailure(e))
        {
            return new FirewallRuleRead(name, null, Map(e, name ?? ProgId).Kind);
        }
        finally
        {
            Release(comRule);
        }
    }

    /// <summary>The ONE place a definition is made of a rule, for the pass over all rules and for the details of one rule: both must agree (S-14).</summary>
    private static FirewallRuleDefinition DefinitionOf(
        object comRule, string name, int direction, bool enabled, int action, int profiles, string? package, HashSet<string>? local, List<HashSet<string>?> policy)
    {
        dynamic rule = comRule;
        return new FirewallRuleDefinition(name, (string?)rule.Description, (string?)rule.ApplicationName, (string?)rule.ServiceName,
            direction == DirectionIn ? FirewallDirection.In : FirewallDirection.Out, enabled, action == ActionAllow, profiles,
            FirewallSources.SourceOf(name, local, policy), HasPackage: !string.IsNullOrEmpty(package));
    }

    private static bool IsComFailure(Exception e) =>
        e is COMException or UnauthorizedAccessException or IOException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException;

    private static SystemIoException Map(Exception e, string target)
    {
        var kind = e.HResult == HResultAccessDenied ? IoErrorKind.AccessDenied : IoErrorKind.Other;
        return NativeErrorMapper.Create(kind, target, $"The firewall call failed (0x{e.HResult:X8}).", e.HResult);
    }

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com))
        {
            Marshal.FinalReleaseComObject(com);
        }
    }
}
