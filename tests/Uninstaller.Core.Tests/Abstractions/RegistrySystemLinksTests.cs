using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Abstractions;

/// <summary>ADR-009 p.6: the single definition of a system registry link. "True" cases are real pairs seen on Windows 11.</summary>
public sealed class RegistrySystemLinksTests
{
    private const string Sid = "S-1-5-21-1000-1000-1000-1001";

    [Theory]
    [InlineData(RegistryHive.CurrentUser, @"Software\Classes", @"\REGISTRY\USER\" + Sid + "_Classes")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Classes", @"\REGISTRY\MACHINE\SOFTWARE\Classes\Wow6432Node")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths", @"\REGISTRY\MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Wow6432Node\RegisteredApplications", @"\Registry\Machine\Software\RegisteredApplications")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\WOW6432Node\TypeLib", @"\REGISTRY\MACHINE\SOFTWARE\Classes\TypeLib")]
    public void LayoutLinks_AreSystem(RegistryHive hive, string location, string target) =>
        Assert.True(RegistrySystemLinks.IsSystemLink(hive, location, target, Sid));

    [Theory]
    [InlineData(RegistryHive.CurrentUser, @"Software\Acme\Startup", @"\REGISTRY\USER\" + Sid + @"\Software\Microsoft\Windows\CurrentVersion\Run")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\Y")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\X\")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\X\Sub")]
    [InlineData(RegistryHive.CurrentUser, @"Software\Classes", @"\REGISTRY\USER\S-1-5-21-9-9-9-500_Classes")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Acme", @"\REGISTRY\MACHINE\SYSTEM\CurrentControlSet\Services")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Classes\X", @"\REGISTRY\MACHINE\SOFTWARE\Classes\X")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\WOW6432Node", @"\REGISTRY\MACHINE\SOFTWARE\Classes")]
    [InlineData(RegistryHive.CurrentUser, @"SOFTWARE\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\X")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\X", @"REGISTRY\MACHINE\SOFTWARE\X")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\Classes\X\Sub")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\WOW6432Node\X\Sub", @"\REGISTRY\MACHINE\SOFTWARE\Classes\X")]
    [InlineData(RegistryHive.LocalMachine, @"SOFTWARE\Classes\WOW6432Node\X", @"\REGISTRY\MACHINE\SOFTWARE\Classes")]
    [InlineData(RegistryHive.CurrentUser, @"Software\Classes", @"\REGISTRY\USER\" + Sid + @"_Classes\Sub")]
    [InlineData(RegistryHive.LocalMachine, @"Software\Classes", @"\REGISTRY\USER\" + Sid + "_Classes")]
    public void OtherLinks_AreForeign(RegistryHive hive, string location, string target) =>
        Assert.False(RegistrySystemLinks.IsSystemLink(hive, location, target, Sid));

    [Fact]
    public void EmptySid_UserClassesLink_IsForeign() =>
        Assert.False(RegistrySystemLinks.IsSystemLink(RegistryHive.CurrentUser, @"Software\Classes", @"\REGISTRY\USER\_Classes", string.Empty));
}
