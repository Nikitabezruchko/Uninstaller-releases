using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 FR-16/FR-17: SystemFileAssociations skeleton, OpenWith\FileExts, Policies\Microsoft, Classes\Local Settings\Software.</summary>
public sealed class SafetyGuardSharedRegistryTests
{
    private const string Sfa = @"HKLM\SOFTWARE\Classes\SystemFileAssociations";
    private const string LocalSettings = @"HKCU\Software\Classes\Local Settings\Software";

    /// <summary>AC-48: the skeleton of SystemFileAssociations and OpenWith\FileExts extension keys are never deleted.</summary>
    [Theory]
    [InlineData(Sfa + @"\.txt")]
    [InlineData(Sfa + @"\.jpg")]
    [InlineData(Sfa + @"\image")]
    [InlineData(Sfa + @"\.txt\shell")]
    [InlineData(Sfa + @"\.txt\shellex")]
    [InlineData(Sfa + @"\.txt\OpenWithList")]
    [InlineData(Sfa + @"\.txt\shellex\ContextMenuHandlers")]
    [InlineData(@"HKCU\Software\Classes\SystemFileAssociations\.mp4")]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\SystemFileAssociations\.txt")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\Roaming\OpenWith\FileExts\.txt")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\Roaming\OpenWith\FileExts\.txt\OpenWithProgids")]
    public void SystemFileAssociationsSkeleton_IsRejected(string key)
    {
        using var world = new GuardWorld();
        var target = world.Key(key);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S04);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04);
    }

    [Fact]
    public void SystemFileAssociations_InThe32BitView_IsRejected()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Key(Sfa + @"\.txt", RegistryView.Registry32)), SafetyRuleId.S04, SafetyReason.ProtectedKey);
    }

    /// <summary>AC-48: verbs and handlers of a program below the skeleton are its registrations.</summary>
    [Theory]
    [InlineData(Sfa + @"\.txt\shell\EditWithDiscord")]
    [InlineData(Sfa + @"\.txt\shell\EditWithDiscord\command")]
    [InlineData(Sfa + @"\image\shellex\ContextMenuHandlers\DiscordShare")]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\SystemFileAssociations\.txt\shell\EditWithDiscord")]
    public void ProgramVerbsBelowSkeleton_AreAllowed(string key)
    {
        using var world = new GuardWorld();
        var target = world.Key(key);

        VerdictAssert.Allowed(world.Evaluate(target));
        VerdictAssert.Allowed(world.Recheck(target));
    }

    /// <summary>AC-48: values — the default one of the skeleton is not, others are (S-08); no association reset here (FR-19).</summary>
    [Fact]
    public void SystemFileAssociations_ValuesAndReset()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Value(Sfa + @"\.txt", "")), SafetyRuleId.S04, SafetyReason.ProtectedKeyDefaultValue);
        VerdictAssert.Allowed(world.Evaluate(world.Value(Sfa + @"\.txt\shell", "X")));
        VerdictAssert.Rejected(
            world.Evaluate(new AssociationResetTarget(world.KeyPath(Sfa + @"\.txt"), "Discord.File")),
            SafetyRuleId.S04,
            SafetyReason.InvalidAssociationReset);
    }

    /// <summary>AC-49: group policies of Windows and the Local Settings mirror of the Software root.</summary>
    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows Defender", RegistryView.Registry64)]
    [InlineData(@"HKCU\Software\Policies\Microsoft\Edge", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Policies\Microsoft", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft", RegistryView.Registry32)]
    [InlineData(LocalSettings, RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows NT", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\CurrentVersion", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\CurrentVersion\AppContainer\Storage", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\Shell", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\Shell\MuiCache", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\Shell\Bags", RegistryView.Registry64)]
    [InlineData(LocalSettings + @"\Microsoft\Windows\Shell\BagMRU", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Classes\Local Settings\Software\Microsoft", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\Local Settings\Software\Microsoft", RegistryView.Registry64)]
    public void PoliciesAndLocalSettings_AreRejected(string key, RegistryView view)
    {
        using var world = new GuardWorld();
        var target = world.Key(key, view);

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S04, SafetyReason.ProtectedKey);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04, SafetyReason.ProtectedKey);
    }

    /// <summary>P-106: one value of the Compatibility Assistant list may go, the list key itself never.</summary>
    [Fact]
    public void CompatibilityAssistantStore_ValueAllowed_KeyRejected()
    {
        const string store = @"HKCU\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store";
        using var world = new GuardWorld();

        VerdictAssert.Allowed(world.Evaluate(world.Value(store, @"C:\Discord\Discord.exe")));
        Assert.False(world.Evaluate(world.Key(store)).IsAllowed);
    }

    [Theory]
    [InlineData("HKCU")]
    [InlineData("HKLM")]
    public void Layers_ProtectsTheTreeAndAllowsOnlyAnExactKeyNamedValue(string hive)
    {
        using var world = new GuardWorld();
        var parent = hive + @"\Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags";
        var layers = parent + @"\Layers";
        var child = layers + @"\Child\Grandchild";
        const string exe = @"C:\Discord\Discord.exe";

        Assert.False(world.Recheck(world.Key(parent)).IsAllowed);
        Assert.False(world.Recheck(world.Key(layers)).IsAllowed);
        Assert.False(world.Recheck(world.Key(child)).IsAllowed);
        Assert.False(world.Recheck(world.Value(child, exe)).IsAllowed);
        Assert.False(world.Recheck(world.Value(layers, "")).IsAllowed);
        VerdictAssert.Allowed(world.Recheck(world.Value(layers, exe)));
    }

    /// <summary>AC-49: other publishers' policies, deeper Microsoft policies and a program's MuiCache entry are allowed.</summary>
    [Fact]
    public void PoliciesAndLocalSettings_ProgramEntriesAllowed()
    {
        using var world = new GuardWorld();
        var muiCache = world.Value(LocalSettings + @"\Microsoft\Windows\Shell\MuiCache", @"C:\Discord\Discord.exe.FriendlyAppName");

        VerdictAssert.Allowed(world.Evaluate(muiCache));
        VerdictAssert.Allowed(world.Recheck(muiCache));
        VerdictAssert.Allowed(world.Evaluate(world.Key(@"HKLM\SOFTWARE\Policies\Google\Chrome")));
        VerdictAssert.Allowed(world.Evaluate(world.Key(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DiscordPolicy")));
        VerdictAssert.Allowed(world.Evaluate(world.Key(LocalSettings + @"\Discord")));
    }
}
