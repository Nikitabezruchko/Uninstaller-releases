using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Tests.Settings;

/// <summary>F-004 FR-9 (form of the current folder) and FR-11 (elements of the previous list).</summary>
public sealed class QuarantineFolderRulesTests
{
    [Theory]
    [InlineData(@"C:\Q", @"C:\Q")]
    [InlineData(@"C:\Quarantine\", @"C:\Quarantine")]
    [InlineData(@"c:\$uninstallerquarantine", @"c:\$uninstallerquarantine")]
    [InlineData(@"C:\Карантин\Sub dir", @"C:\Карантин\Sub dir")]
    public void Current_Valid(string raw, string expected)
    {
        Assert.True(QuarantineFolderRules.TryNormalizeCurrent(raw, @"C:\", out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(@"D:\Q")]
    [InlineData(@"\\srv\q")]
    [InlineData(@"\\?\C:\Q")]
    [InlineData(@"C:\")]
    [InlineData("C:")]
    [InlineData("Q")]
    [InlineData(@"C:Q")]
    [InlineData("C:/Q")]
    [InlineData(@"C:\a\..\b")]
    [InlineData(@"C:\a\.\b")]
    [InlineData(@"C:\a\\b")]
    [InlineData(@"C:\Q\\")]
    [InlineData(@"C:\Q.")]
    [InlineData(@"C:\Q ")]
    [InlineData(@"C:\Q|x")]
    [InlineData(@"%TEMP%\q")]
    [InlineData(@"C:\%X%")]
    public void Current_Invalid(string? raw) =>
        Assert.False(QuarantineFolderRules.TryNormalizeCurrent(raw, @"C:\", out _));

    [Theory]
    [InlineData(@"E:\Old", @"E:\Old")]
    [InlineData(@"E:\Old\", @"E:\Old")]
    [InlineData(@"\\srv\share\q", @"\\srv\share\q")]
    [InlineData(@"C:\a\..\b", @"C:\a\..\b")]
    [InlineData("C:/Old", @"C:\Old")]
    [InlineData("//srv/share/q/", @"\\srv\share\q")]
    public void Former_Valid_KeptAsIs(string raw, string expected)
    {
        Assert.True(QuarantineFolderRules.TryNormalizeFormer(raw, out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("relative")]
    [InlineData(@"E:\")]
    [InlineData(@"\\srv\share")]
    [InlineData(@"\\srv\share\")]
    [InlineData(@"\\?\C:\Q")]
    [InlineData(@"%TEMP%\q")]
    public void Former_Invalid(string? raw) =>
        Assert.False(QuarantineFolderRules.TryNormalizeFormer(raw, out _));
}
