using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-1–FR-3: target validation and equality.</summary>
public sealed class FindingTargetTests
{
    /// <summary>AC-3.</summary>
    [Fact]
    public void FileTargets_EqualByNormalizedPath_NotEqualToKeyWithSimilarText()
    {
        var a = new FileSystemTarget(TestPaths.File(@"C:\Users\u\AppData\Roaming\Discord"), IsDirectory: true);
        var b = new FileSystemTarget(TestPaths.File(@"c:\users\U\appdata\roaming\discord\"), IsDirectory: true);
        FindingTarget key = new RegistryKeyTarget(TestPaths.Key(@"HKCU\Software\Discord"));
        FindingTarget file = new FileSystemTarget(TestPaths.File(@"C:\Software\Discord"), IsDirectory: true);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.True(a == b);
        Assert.NotEqual(file, key);
        Assert.NotEqual(key, file);
    }

    /// <summary>Design §8 p.3: "file X" and "folder X" are different targets.</summary>
    [Fact]
    public void FileAndFolder_SamePath_AreNotEqual()
    {
        var path = TestPaths.File(@"C:\Users\u\AppData\Roaming\Discord");

        Assert.NotEqual(new FileSystemTarget(path, IsDirectory: true), new FileSystemTarget(path, IsDirectory: false));
    }

    /// <summary>AC-4.</summary>
    [Fact]
    public void RegistryValues_NameIgnoresCase_DefaultValueIsDistinct()
    {
        var key = TestPaths.Key(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run");
        var upper = new RegistryValueTarget(key, "DISCORD");
        var lower = new RegistryValueTarget(TestPaths.Key(@"hkcu\software\microsoft\windows\currentversion\run"), "Discord");
        var defaultValue = new RegistryValueTarget(key, "");

        Assert.Equal(upper, lower);
        Assert.Equal(upper.GetHashCode(), lower.GetHashCode());
        Assert.NotEqual(defaultValue, lower);
        Assert.Equal("", defaultValue.ValueName);
    }

    /// <summary>AC-5.</summary>
    [Fact]
    public void RegistryKeys_32BitViewEqualsWow6432Node()
    {
        var view32 = new RegistryKeyTarget(TestPaths.Key(@"HKLM\SOFTWARE\Valve", RegistryView.Registry32));
        var wow = new RegistryKeyTarget(TestPaths.Key(@"HKLM\SOFTWARE\WOW6432Node\Valve"));

        Assert.Equal(view32, wow);
        Assert.Equal(view32.GetHashCode(), wow.GetHashCode());
    }

    [Fact]
    public void Identifiers_CompareByKindRules()
    {
        Assert.Equal(new ServiceTarget("DiscordSvc"), new ServiceTarget("discordsvc"));
        Assert.Equal(new ServiceTarget("DiscordSvc").GetHashCode(), new ServiceTarget("discordsvc").GetHashCode());
        Assert.Equal(new ScheduledTaskTarget(@"\Vendor\Task"), new ScheduledTaskTarget(@"\VENDOR\task"));
        Assert.Equal(
            new AssociationResetTarget(TestPaths.Key(@"HKCU\Software\Classes\.txt"), "Discord.File"),
            new AssociationResetTarget(TestPaths.Key(@"HKCU\Software\Classes\.TXT"), "discord.file"));
        Assert.NotEqual(new FirewallRuleTarget("a"), new FirewallRuleTarget("A"));
        Assert.NotEqual<FindingTarget>(new ServiceTarget("Discord"), new ScheduledTaskTarget("Discord"));
    }

    /// <summary>AC-6, FR-2 — also through <c>with</c>, which the guard uses for re-normalized targets.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void EmptyIdentifiers_Throw(string empty)
    {
        var key = TestPaths.Key(@"HKCU\Software\Classes\.txt");

        Assert.Throws<ArgumentException>(() => new ServiceTarget(empty));
        Assert.Throws<ArgumentException>(() => new ScheduledTaskTarget(empty));
        Assert.Throws<ArgumentException>(() => new FirewallRuleTarget(empty));
        Assert.Throws<ArgumentException>(() => new AssociationResetTarget(key, empty));

        Assert.Throws<ArgumentException>(() => new ServiceTarget("Svc") with { ServiceName = empty });
        Assert.Throws<ArgumentException>(() => new ScheduledTaskTarget(@"\T") with { TaskPath = empty });
        Assert.Throws<ArgumentException>(() => new FirewallRuleTarget("R") with { RuleId = empty });
        Assert.Throws<ArgumentException>(() => new AssociationResetTarget(key, "P") with { ProgId = empty });
    }

    [Fact]
    public void NullData_Throws_EvenThroughWith_WhitespaceValueNameIsLegal()
    {
        var path = TestPaths.File(@"C:\x");

        Assert.Throws<ArgumentNullException>(() => new ServiceTarget(null!));
        Assert.Throws<ArgumentNullException>(() => new FileSystemTarget(null!, IsDirectory: false));
        Assert.Throws<ArgumentNullException>(() => new FileSystemTarget(path, IsDirectory: false) with { Path = null! });
        Assert.Throws<ArgumentNullException>(() => new RegistryValueTarget(TestPaths.Key(@"HKCU\Software\X"), "v") with { ValueName = null! });
        Assert.Equal(" ", new RegistryValueTarget(TestPaths.Key(@"HKCU\Software\X"), " ").ValueName);
    }
}
