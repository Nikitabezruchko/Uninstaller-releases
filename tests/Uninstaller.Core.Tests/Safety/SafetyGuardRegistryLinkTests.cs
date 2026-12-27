using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Safety;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 FR-24 – FR-26: registry links (ADR-009 p.6).</summary>
public sealed class SafetyGuardRegistryLinkTests
{
    private const RegistryHive CU = RegistryHive.CurrentUser;
    private const RegistryHive LM = RegistryHive.LocalMachine;
    private const RegistryView View64 = RegistryView.Registry64;

    private static string UserRun => $@"\REGISTRY\USER\{FakeSystemEnvironment.DefaultCurrentUserSid}\Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>AC-40: a foreign link is a link target; its target is not part of the verdict.</summary>
    [Fact]
    public void ForeignLinkKey_IsAllowedAsLink()
    {
        using var world = new GuardWorld();
        world.Registry.AddValue(CU, View64, @"Software\Microsoft\Windows\CurrentVersion\Run", "Other", new RegistryStringValue("x.exe"));
        world.Registry.AddLink(CU, View64, @"Software\Acme\Startup", UserRun);
        var target = world.Key(@"HKCU\Software\Acme\Startup");

        var evaluated = world.Evaluate(target);
        var rechecked = world.Recheck(target);

        VerdictAssert.Allowed(evaluated, TargetLinkKind.RegistryLink);
        VerdictAssert.Allowed(rechecked, TargetLinkKind.RegistryLink);
        Assert.Equal(target, evaluated.Target);
        Assert.DoesNotContain("Run", evaluated.Subject ?? string.Empty, StringComparison.Ordinal);
    }

    /// <summary>AC-41, FR-25: a system link (shared 32/64 key) is rejected in both spellings; a system link in the middle is transparent.</summary>
    [Fact]
    public void SystemLink_IsRejected_TransparentInTheMiddle()
    {
        using var world = new GuardWorld();
        world.Registry.AddKey(LM, View64, @"SOFTWARE\Vendor\Sub");
        world.Registry.AddLink(LM, View64, @"SOFTWARE\WOW6432Node\Vendor", @"\REGISTRY\MACHINE\SOFTWARE\Vendor");

        VerdictAssert.Rejected(world.Evaluate(world.Key(@"HKLM\SOFTWARE\Vendor", RegistryView.Registry32)), SafetyRuleId.S04, SafetyReason.SystemRegistryLink);
        VerdictAssert.Rejected(world.Evaluate(world.Key(@"HKLM\SOFTWARE\WOW6432Node\Vendor")), SafetyRuleId.S04, SafetyReason.SystemRegistryLink);
        VerdictAssert.Allowed(world.Evaluate(world.Key(@"HKLM\SOFTWARE\Vendor")));
        VerdictAssert.Allowed(world.Evaluate(world.Key(@"HKLM\SOFTWARE\WOW6432Node\Vendor\Sub")));
    }

    /// <summary>AC-42, FR-26.</summary>
    [Fact]
    public void ForeignLinkInPath_AndValueOfLink_AreRejected()
    {
        using var world = new GuardWorld();
        world.Registry.AddLink(CU, View64, @"Software\Acme\Link", $@"\REGISTRY\USER\{FakeSystemEnvironment.DefaultCurrentUserSid}\Software\Microsoft");

        VerdictAssert.Rejected(world.Evaluate(world.Key(@"HKCU\Software\Acme\Link\Windows")), SafetyRuleId.S04, SafetyReason.LinkInRegistryPath);
        VerdictAssert.Rejected(world.Evaluate(world.Value(@"HKCU\Software\Acme\Link\Windows", "X")), SafetyRuleId.S04, SafetyReason.LinkInRegistryPath);
        VerdictAssert.Rejected(world.Evaluate(world.Value(@"HKCU\Software\Acme\Link", "X")), SafetyRuleId.S04, SafetyReason.RegistryLink);
    }

    /// <summary>AC-43, S-14: the kind of key is read again by Recheck.</summary>
    [Fact]
    public void KeyReplacedByLinkAfterEvaluate_RecheckSeesIt()
    {
        using var world = new GuardWorld();
        world.Registry.AddKey(CU, View64, @"Software\Acme\Data");
        world.Registry.AddKey(LM, View64, @"SOFTWARE\WOW6432Node\Acme");
        var data = world.Key(@"HKCU\Software\Acme\Data");
        var acme = world.Key(@"HKLM\SOFTWARE\WOW6432Node\Acme");

        VerdictAssert.Allowed(world.Evaluate(data));
        VerdictAssert.Allowed(world.Evaluate(acme));
        world.Registry.ReplaceWithLink(CU, View64, @"Software\Acme\Data", UserRun);
        world.Registry.ReplaceWithLink(LM, View64, @"SOFTWARE\WOW6432Node\Acme", @"\REGISTRY\MACHINE\SOFTWARE\Acme");

        VerdictAssert.Allowed(world.Recheck(data), TargetLinkKind.RegistryLink);
        VerdictAssert.Rejected(world.Recheck(acme), SafetyRuleId.S04, SafetyReason.SystemRegistryLink);
    }

    /// <summary>AC-44, FR-4.</summary>
    [Fact]
    public void KeyInfoAccessDenied_IsCheckFailed()
    {
        using var world = new GuardWorld();
        world.Registry.AddKey(CU, View64, @"Software\Acme");
        world.Registry.InjectFault(FakeRegistryOperation.GetKeyInfo, CU, View64, @"Software\Acme", IoErrorKind.AccessDenied, times: 2);
        var target = world.Key(@"HKCU\Software\Acme");

        VerdictAssert.Rejected(world.Evaluate(target), SafetyRuleId.S04, SafetyReason.CheckFailed);
        VerdictAssert.Rejected(world.Recheck(target), SafetyRuleId.S04, SafetyReason.CheckFailed);
    }

    /// <summary>AC-45.</summary>
    [Fact]
    public void AssociationResetOnLinkedExtensionKey_IsRejected()
    {
        using var world = new GuardWorld();
        world.Registry.AddLink(CU, View64, @"Software\Classes\.txt", $@"\REGISTRY\USER\{FakeSystemEnvironment.DefaultCurrentUserSid}\Software\Classes\.log");

        var verdict = world.Evaluate(new AssociationResetTarget(world.KeyPath(@"HKCU\Software\Classes\.txt"), "Discord.File"));

        VerdictAssert.Rejected(verdict, SafetyRuleId.S04, SafetyReason.RegistryLink);
    }
}
