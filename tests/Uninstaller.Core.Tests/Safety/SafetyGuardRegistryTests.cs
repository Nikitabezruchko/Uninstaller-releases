using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 S-04 FR-15 – FR-19: protected keys, allowed subtrees, extension keys, values in shared keys.</summary>
public sealed class SafetyGuardRegistryTests
{
    private const string CurrentVersion = @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion";

    /// <summary>AC-27.</summary>
    [Theory]
    [InlineData("HKLM", RegistryView.Registry64)]
    [InlineData("HKCU", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE", RegistryView.Registry64)]
    [InlineData(@"HKCU\Software", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows", RegistryView.Registry64)]
    [InlineData(CurrentVersion, RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\Run", RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\RunOnce", RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\Uninstall", RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\App Paths", RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\SharedDLLs", RegistryView.Registry64)]
    [InlineData(CurrentVersion + @"\Explorer\FileExts", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Policies", RegistryView.Registry64)]
    [InlineData(@"HKCU\Software\Classes", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Classes\CLSID", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE", RegistryView.Registry32)]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", RegistryView.Registry32)]
    [InlineData(@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Winlogon", RegistryView.Registry64)]
    [InlineData(@"HKLM\SOFTWARE\Classes\WOW6432Node\CLSID", RegistryView.Registry64)]
    public void ProtectedKeys_AreRejected(string key, RegistryView view)
    {
        using var world = new GuardWorld();
        var target = world.Key(key, view);

        var verdict = world.Evaluate(target);

        VerdictAssert.Rejected(verdict, SafetyRuleId.S04, SafetyReason.ProtectedKey);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04, SafetyReason.ProtectedKey);
    }

    /// <summary>AC-28.</summary>
    [Theory]
    [InlineData(CurrentVersion + @"\Uninstall\Discord")]
    [InlineData(CurrentVersion + @"\App Paths\Discord.exe")]
    [InlineData(@"HKCU\Software\Discord")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Discord")]
    [InlineData(@"HKCU\Software\Classes\Discord")]
    [InlineData(@"HKLM\SOFTWARE\Classes\CLSID\{12345678-1234-1234-1234-123456789ABC}")]
    [InlineData(CurrentVersion + @"\Installer\UserData\S-1-5-18\Products\ABC")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\Steam")]
    public void ProgramKeys_AreAllowed(string key)
    {
        using var world = new GuardWorld();

        VerdictAssert.Allowed(world.Evaluate(world.Key(key)));
    }

    /// <summary>AC-29, FR-15.</summary>
    [Theory]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services")]
    [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\DiscordSvc")]
    [InlineData(@"HKCU\Environment")]
    [InlineData(@"HKCU\System\GameConfigStore\Children\x")]
    public void KeysOutsideSoftware_AreRejected(string key)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Key(key)), SafetyRuleId.S04, SafetyReason.OutsideAllowedSubtrees);
    }

    [Fact]
    public void ValueOutsideSoftware_IsRejected()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Value(@"HKCU\Environment", "Path")), SafetyRuleId.S04, SafetyReason.OutsideAllowedSubtrees);
    }

    /// <summary>AC-30, FR-18, S-08: a value in a shared key is allowed, its default value is not.</summary>
    [Fact]
    public void ValuesInSharedKeys_AllowedExceptDefault()
    {
        using var world = new GuardWorld();

        VerdictAssert.Allowed(world.Evaluate(world.Value(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "Discord")));
        VerdictAssert.Allowed(world.Evaluate(world.Value(CurrentVersion + @"\SharedDLLs", @"C:\Program Files\Common Files\Vendor\shared.dll")));
        VerdictAssert.Rejected(world.Evaluate(world.Value(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", "")), SafetyRuleId.S04, SafetyReason.ProtectedKeyDefaultValue);
    }

    /// <summary>AC-31, FR-17.</summary>
    [Theory]
    [InlineData(@"HKCU\Software\Classes\.txt")]
    [InlineData(@"HKLM\SOFTWARE\Classes\.discord")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.txt")]
    [InlineData(@"HKCU\Software\Classes\.txt\OpenWithProgids")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.txt\UserChoice")]
    public void ExtensionKeys_AreRejected(string key)
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Key(key)), SafetyRuleId.S04, SafetyReason.ExtensionKey);
    }

    [Fact]
    public void ExtensionValues_OnlyNonDefaultAllowed()
    {
        using var world = new GuardWorld();

        VerdictAssert.Rejected(world.Evaluate(world.Value(@"HKCU\Software\Classes\.txt", "")), SafetyRuleId.S04, SafetyReason.ExtensionKey);
        VerdictAssert.Allowed(world.Evaluate(world.Value(@"HKCU\Software\Classes\.txt\OpenWithProgids", "Discord.File")));
    }

    /// <summary>AC-32, FR-19.</summary>
    [Fact]
    public void AssociationReset_OnlyForExtensionKeyWithProgId()
    {
        using var world = new GuardWorld();

        VerdictAssert.Allowed(world.Evaluate(new AssociationResetTarget(world.KeyPath(@"HKCU\Software\Classes\.txt"), "Discord.File")));
        // F-009 FR-2: a target with an empty ProgId can't be created; the guard rejects the raw request before creating it (P-04 §3.3).
        VerdictAssert.Rejected(world.Evaluate(new TargetRequest.AssociationReset(@"HKCU\Software\Classes\.txt", RegistryView.Registry64, "", PathInputKind.Literal)), SafetyRuleId.S04, SafetyReason.InvalidAssociationReset);
        VerdictAssert.Rejected(world.Evaluate(new TargetRequest.AssociationReset(@"HKCU\Software\Classes\.txt", RegistryView.Registry64, "  ", PathInputKind.Literal)), SafetyRuleId.S04, SafetyReason.InvalidAssociationReset);
        VerdictAssert.Rejected(world.Evaluate(new AssociationResetTarget(world.KeyPath(@"HKCU\Software\Discord\.txt"), "Discord.File")), SafetyRuleId.S04, SafetyReason.InvalidAssociationReset);
        VerdictAssert.Rejected(world.Evaluate(new AssociationResetTarget(world.KeyPath(@"HKCU\Software\Classes\.txt\OpenWithProgids"), "Discord.File")), SafetyRuleId.S04, SafetyReason.InvalidAssociationReset);
    }
}
