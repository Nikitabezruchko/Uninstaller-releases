namespace Uninstaller.Core.Quarantine;

public sealed partial class QuarantineSession
{
    /// <summary>
    /// F-052: the firewall rules of one name into the quarantine (copy → remove). Called by the removal handler of rules after F-049's <c>Recheck</c>;
    /// <paramref name="validate"/> repeats the ownership checks on every fresh pass over all rules (S-03, S-05, S-06, S-14).
    /// Once started, the item runs to its outcome (indivisible, S-14); cancellation applies between items.
    /// </summary>
    internal Task<FirewallQuarantineResult> QuarantineFirewallRuleChecked(
        Abstractions.IFirewall firewall, string name,
        Func<IReadOnlyList<Abstractions.FirewallRuleRead>, string?> validate)
    {
        ArgumentNullException.ThrowIfNull(firewall);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(validate);
        return FirewallQuarantine.RunAsync(this, firewall, Files, name, validate);
    }
}
