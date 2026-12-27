using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Firewall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Platform.IntegrationTests.Firewall;

/// <summary>F-037 FR-1: the proof of the origin of a rule, on a fake registry (S-17: the real one is never read).</summary>
public sealed class FirewallSourcesTests
{
    private const string Store = @"SOFTWARE\Test\FirewallRules";
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static FakeRegistry With(params (string Value, string Data)[] values)
    {
        var registry = new FakeRegistry().AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, Store);
        foreach (var (name, data) in values)
        {
            registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, Store, name, RegistryValue.String(data));
        }

        return registry;
    }

    [Fact]
    public void NamesOf_ReadsTheNameField_MissingStoreIsEmpty()
    {
        var registry = With(("{1}", "v2.31|Action=Allow|Name=Zorbix|Desc=x"), ("{2}", "v2.31|Name=@FirewallAPI.dll,-80201|Dir=In"));

        Assert.Equal(["Zorbix", "@FirewallAPI.dll,-80201"], FirewallSources.NamesOf(registry, Store, Ct)!.Order(StringComparer.Ordinal).Reverse());
        Assert.Empty(FirewallSources.NamesOf(new FakeRegistry(), Store, Ct)!);
    }

    [Fact]
    public void NamesOf_ValueWithTwoNameFields_OrALink_StoreIsNotProved()
    {
        Assert.Null(FirewallSources.NamesOf(With(("{1}", "v2.31|Name=A|Desc=x|Name=B")), Store, Ct));

        var link = new FakeRegistry().AddLink(RegistryHive.LocalMachine, RegistryView.Registry64, Store, @"SOFTWARE\Elsewhere");
        Assert.Null(FirewallSources.NamesOf(link, Store, Ct));
    }

    /// <summary>P-86: on a real Windows the stores lie in a numbered control set, "CurrentControlSet" is a link that is never followed.</summary>
    [Fact]
    public void ReadStores_AreTheOnesOfTheControlSetInUse()
    {
        const string policy = @"Services\SharedAccess\Parameters\FirewallPolicy";
        var registry = new FakeRegistry().AddControlSet(2);
        foreach (var (store, name) in new[]
        {
            ($@"SYSTEM\ControlSet002\{policy}\FirewallRules", "Own"),
            ($@"SYSTEM\ControlSet002\{policy}\Mdm\FirewallRules", "Managed"),
            (@"SOFTWARE\Policies\Microsoft\WindowsFirewall\FirewallRules", "Company"),
            ($@"SYSTEM\ControlSet001\{policy}\FirewallRules", "Old"),
        })
        {
            registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, store, "{1}", RegistryValue.String("v2.31|Name=" + name));
        }

        var (local, policies) = FirewallSources.ReadStores(registry, Ct);

        Assert.Equal([FirewallRuleSource.Local, FirewallRuleSource.Policy, FirewallRuleSource.Policy, FirewallRuleSource.Unknown],
            new[] { "Own", "Managed", "Company", "Old" }.Select(n => FirewallSources.SourceOf(n, local, policies)));
    }

    [Fact]
    public void ReadStores_ControlSetInUseIsNotKnown_NoRuleIsLocal()
    {
        var (local, policies) = FirewallSources.ReadStores(new FakeRegistry(), Ct);

        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf("Own", local, policies));
        Assert.Null(local);
        Assert.Contains(null, policies);
    }

    [Fact]
    public void SourceOf_LocalOnlyIfLocalAndNoPolicy_EverythingDoubtfulIsUnknownOrPolicy()
    {
        HashSet<string> local = ["Own", "Both"], policy = ["Both", "Managed"];

        Assert.Equal(FirewallRuleSource.Local, FirewallSources.SourceOf("Own", local, [policy]));
        Assert.Equal(FirewallRuleSource.Policy, FirewallSources.SourceOf("Both", local, [policy]));
        Assert.Equal(FirewallRuleSource.Policy, FirewallSources.SourceOf("Managed", local, [policy]));
        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf("Missing", local, [policy])); // not in the local store
        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf("@FirewallAPI.dll,-80201", local, [policy])); // resource name never equals the COM name
        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf("Own", null, [policy])); // local store unreadable
        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf("Own", local, [policy, null])); // a policy store unreadable
        Assert.Equal(FirewallRuleSource.Unknown, FirewallSources.SourceOf(null, local, [policy]));
    }
}
