using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Abstractions;

/// <summary>F-003 FR-2, FR-25: the single view → physical key table (ADR-009 p.8). Pure.</summary>
public sealed class RegistryViewMappingTests
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryHive Hkcu = RegistryHive.CurrentUser;

    [Theory]
    // Registry64: unchanged, also for WOW6432Node paths written explicitly.
    [InlineData(Hklm, RegistryView.Registry64, @"SOFTWARE\Classes\CLSID", @"SOFTWARE\Classes\CLSID")]
    [InlineData(Hklm, RegistryView.Registry64, @"SOFTWARE\WOW6432Node\Acme", @"SOFTWARE\WOW6432Node\Acme")]
    [InlineData(Hkcu, RegistryView.Registry64, @"Software\Classes\CLSID", @"Software\Classes\CLSID")]
    // Registry32, HKLM: SOFTWARE itself and ordinary subkeys go to WOW6432Node, never doubled.
    [InlineData(Hklm, RegistryView.Registry32, "SOFTWARE", @"SOFTWARE\WOW6432Node")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\WOW6432Node", @"SOFTWARE\WOW6432Node")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\wow6432node\Acme", @"SOFTWARE\WOW6432Node\Acme")]
    // Registry32, HKLM Classes: shared, except the redirected keys; WOW6432Node\Classes is the shared Classes.
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes", @"SOFTWARE\Classes")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes\.txt", @"SOFTWARE\Classes\.txt")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes\CLSID\{X}", @"SOFTWARE\Classes\Wow6432Node\CLSID\{X}")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes\clsid", @"SOFTWARE\Classes\Wow6432Node\clsid")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes\Media Type", @"SOFTWARE\Classes\Wow6432Node\Media Type")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\Classes\Wow6432Node\CLSID", @"SOFTWARE\Classes\Wow6432Node\CLSID")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\WOW6432Node\Classes", @"SOFTWARE\Classes")]
    [InlineData(Hklm, RegistryView.Registry32, @"SOFTWARE\WOW6432Node\Classes\Interface", @"SOFTWARE\Classes\Wow6432Node\Interface")]
    // Registry32 outside SOFTWARE — unchanged.
    [InlineData(Hklm, RegistryView.Registry32, @"SYSTEM\CurrentControlSet", @"SYSTEM\CurrentControlSet")]
    [InlineData(Hklm, RegistryView.Registry32, "", "")]
    // Registry32, HKCU: only Classes is redirected (for the redirected keys).
    [InlineData(Hkcu, RegistryView.Registry32, @"Software\Acme", @"Software\Acme")]
    [InlineData(Hkcu, RegistryView.Registry32, @"Software\Classes", @"Software\Classes")]
    [InlineData(Hkcu, RegistryView.Registry32, @"Software\Classes\CLSID\{X}", @"Software\Classes\Wow6432Node\CLSID\{X}")]
    [InlineData(Hkcu, RegistryView.Registry32, @"Software\Classes\TypeLib", @"Software\Classes\TypeLib")]
    [InlineData(Hkcu, RegistryView.Registry32, @"Software\WOW6432Node\Acme", @"Software\WOW6432Node\Acme")]
    public void ToPhysical_MapsEveryBranch(RegistryHive hive, RegistryView view, string subKey, string expected)
    {
        Assert.Equal(expected, RegistryViewMapping.ToPhysical(hive, view, subKey));
    }

    [Fact]
    public void RedirectedClassesKeys_AreTheMeasuredTable()
    {
        Assert.Equal(["CLSID", "DirectShow", "Interface", "Media Type", "MediaFoundation"], RegistryViewMapping.RedirectedClassesKeys);
    }

    [Theory]
    [InlineData(@"\SOFTWARE")]
    [InlineData(@"SOFTWARE\")]
    [InlineData(@"SOFTWARE\\Acme")]
    public void ToPhysical_MalformedSubKey_ArgumentException(string subKey)
    {
        Assert.Throws<ArgumentException>(() => RegistryViewMapping.ToPhysical(Hklm, RegistryView.Registry32, subKey));
    }

    [Fact]
    public void ToPhysical_UndefinedHiveOrView_ArgumentOutOfRange()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RegistryViewMapping.ToPhysical((RegistryHive)0, RegistryView.Registry64, "A"));
        Assert.Throws<ArgumentOutOfRangeException>(() => RegistryViewMapping.ToPhysical(Hklm, (RegistryView)0, "A"));
        Assert.Throws<ArgumentNullException>(() => RegistryViewMapping.ToPhysical(Hklm, RegistryView.Registry64, null!));
    }
}
