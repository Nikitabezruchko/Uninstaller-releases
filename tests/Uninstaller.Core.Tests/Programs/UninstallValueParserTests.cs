using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Tests.Programs;

/// <summary>F-016 AC-6…AC-14 at the parser level.</summary>
public sealed class UninstallValueParserTests
{
    private static readonly DateOnly MaxDate = new(2026, 12, 8);

    [Theory]
    [InlineData("  Foo\tBar\r\n\0", "Foo Bar")] // AC-6
    [InlineData("A\r\n\r\n\tB", "A B")]
    [InlineData("Foo\0Hidden", "Foo")]
    [InlineData("a\u0001b", "ab")]
    [InlineData("   ", null)]
    [InlineData("\0abc", null)]
    public void Clean_RemovesControlCharactersAndCollapsesBreaks(string raw, string? expected) =>
        Assert.Equal(expected, UninstallValueParser.Clean(raw));

    [Theory]
    [InlineData("\"C:\\Program Files\\Foo\"", "C:\\Program Files\\Foo")] // AC-7
    [InlineData("\"C:\\X\\\"", "C:\\X\\")]
    [InlineData("\"\"", null)]
    [InlineData("C:\\NoQuotes", "C:\\NoQuotes")]
    public void ReadText_StripsEnclosingQuotesWhenAsked(string raw, string? expected) =>
        Assert.Equal(expected, UninstallValueParser.ReadText(RegistryValue.String(raw), stripQuotes: true)?.Value);

    [Fact]
    public void ReadText_TakesOnlyStringTypes_ExpandableIsMarkedAndNotExpanded()
    {
        Assert.Null(UninstallValueParser.ReadText(RegistryValue.DWord(5))); // AC-8
        Assert.Null(UninstallValueParser.ReadText(null));

        var expandable = UninstallValueParser.ReadText(RegistryValue.ExpandString(@"%ProgramFiles%\Foo")); // AC-14
        Assert.Equal(new RegText(@"%ProgramFiles%\Foo", true), expandable);
        Assert.False(UninstallValueParser.ReadText(RegistryValue.String("x"))!.Value.IsExpandable);
    }

    [Fact]
    public void ReadNumber_AcceptsDWordQWordAndDigitsOnlyString()
    {
        Assert.Equal(7, UninstallValueParser.ReadNumber(RegistryValue.DWord(7)));
        Assert.Equal(8, UninstallValueParser.ReadNumber(RegistryValue.QWord(8)));
        Assert.Equal(2048, UninstallValueParser.ReadNumber(RegistryValue.String("2048"))); // AC-8
        Assert.Null(UninstallValueParser.ReadNumber(RegistryValue.String("abc"))); // AC-9
        Assert.Null(UninstallValueParser.ReadNumber(RegistryValue.String("-5")));
        Assert.Null(UninstallValueParser.ReadNumber(RegistryValue.QWord(ulong.MaxValue)));
        Assert.Null(UninstallValueParser.ReadNumber(RegistryValue.Binary(1)));
    }

    [Fact]
    public void ReadFlag_IsSetOnlyForExactlyOne() // AC-13
    {
        Assert.True(UninstallValueParser.ReadFlag(RegistryValue.DWord(1)));
        Assert.True(UninstallValueParser.ReadFlag(RegistryValue.String("1")));
        Assert.False(UninstallValueParser.ReadFlag(RegistryValue.DWord(2)));
        Assert.False(UninstallValueParser.ReadFlag(RegistryValue.DWord(0)));
        Assert.False(UninstallValueParser.ReadFlag(null));
    }

    [Fact]
    public void SizeBytes_IsKilobytesTimes1024_UnknownForZeroOrMissing()
    {
        Assert.Equal(2_097_152, UninstallValueParser.SizeBytes(2048)); // AC-8
        Assert.Null(UninstallValueParser.SizeBytes(0)); // AC-9
        Assert.Null(UninstallValueParser.SizeBytes(null));
        Assert.Null(UninstallValueParser.SizeBytes(long.MaxValue));
    }

    [Fact]
    public void Version_FallsBackToMajorMinor() // AC-12
    {
        Assert.Equal("1.2.3", UninstallValueParser.Version("1.2.3", 5, 1));
        Assert.Equal("5.0", UninstallValueParser.Version(null, 5, null));
        Assert.Equal("5.4", UninstallValueParser.Version(null, 5, 4));
        Assert.Null(UninstallValueParser.Version(null, null, 4));
    }

    [Theory]
    [InlineData("20240315")]
    [InlineData("2024-03-15")]
    [InlineData("2024/03/15")]
    public void ParseInstallDate_AcceptsThreeFormats(string text) => // AC-10
        Assert.Equal(new DateOnly(2024, 3, 15), UninstallValueParser.ParseInstallDate(text, MaxDate));

    [Theory]
    [InlineData("15.03.2024")]
    [InlineData("03/15/2024")]
    [InlineData("20231399")]
    [InlineData("19800101")]
    [InlineData("20261213")] // today + 5
    [InlineData("")]
    [InlineData(null)]
    public void ParseInstallDate_RejectsAmbiguousImpossibleAndOutOfRange(string? text) => // AC-11
        Assert.Null(UninstallValueParser.ParseInstallDate(text, MaxDate));

    [Fact]
    public void ParseInstallDate_TomorrowIsStillAccepted() =>
        Assert.Equal(new DateOnly(2026, 12, 8), UninstallValueParser.ParseInstallDate("20261208", MaxDate));
}
