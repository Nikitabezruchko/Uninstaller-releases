using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-010 FR-1, FR-2.</summary>
public sealed class NameCleanerTests
{
    /// <summary>AC-1 + boundaries.</summary>
    [Theory]
    [InlineData("Discord 1.0.9", "Discord")]
    [InlineData("Mozilla Firefox (x64 en-US)", "Mozilla Firefox")]
    [InlineData("7-Zip 23.01 (x64)", "7-Zip")]
    [InlineData("Foo v2.3", "Foo")]
    [InlineData("Foo v2 x64", "Foo")]
    [InlineData("Foo 64-bit (remove only)", "Foo")]
    [InlineData("Visual Studio 2019", "Visual Studio 2019")]
    [InlineData("  Notepad++   Portable  ", "Notepad++ Portable")]
    [InlineData("1.0.9", "1.0.9")]
    [InlineData("(x64)", "(x64)")]
    [InlineData("Foo(x64)", "Foo(x64)")]
    [InlineData(null, "")]
    public void CleanProgramName(string? input, string expected)
    {
        Assert.Equal(expected, NameCleaner.CleanProgramName(input));
    }

    /// <summary>AC-2 + forms with dots and commas.</summary>
    [Theory]
    [InlineData("Discord Inc.", "Discord")]
    [InlineData("Valve Corporation", "Valve")]
    [InlineData("Igor Pavlov", "Igor Pavlov")]
    [InlineData("Foo Co., Ltd.", "Foo")]
    [InlineData("Contoso, Ltd.", "Contoso")]
    [InlineData("Ubisoft S.A.", "Ubisoft")]
    [InlineData("Foo B.V.", "Foo")]
    [InlineData("Рога и копыта ООО", "Рога и копыта")]
    [InlineData("AB", "AB")]
    [InlineData("Inc.", "Inc.")]
    [InlineData(null, "")]
    public void CleanPublisherName(string? input, string expected)
    {
        Assert.Equal(expected, NameCleaner.CleanPublisherName(input));
    }

    [Fact]
    public void LongName_IsHandled()
    {
        var name = string.Join(' ', Enumerable.Repeat("(x64)", 500));

        Assert.Equal("App", NameCleaner.CleanProgramName("App " + name));
        Assert.Equal(1000, NameCleaner.CleanProgramName(new string('a', 1000)).Length);
    }
}
