using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-022 AC-3…AC-10: texts of a row, the placeholder tile, the total.</summary>
[Collection(CultureCollection.Name)]
public sealed class RowFormatterTests : IDisposable
{
    private readonly CultureScope _culture = new();

    public void Dispose() => _culture.Dispose();

    [Theory]
    [InlineData(AppLanguage.Ru, 0L, "0 КБ")]
    [InlineData(AppLanguage.Ru, 512L, "1 КБ")]
    [InlineData(AppLanguage.Ru, 1_572_864L, "1,5 МБ")]
    [InlineData(AppLanguage.Ru, 1_288_490_189L, "1,2 ГБ")]
    [InlineData(AppLanguage.En, 0L, "0 KB")]
    [InlineData(AppLanguage.En, 512L, "1 KB")]
    [InlineData(AppLanguage.En, 1_572_864L, "1.5 MB")]
    [InlineData(AppLanguage.En, 1_288_490_189L, "1.2 GB")]
    [InlineData(AppLanguage.En, 1_048_575L, "1.0 MB")] // 1023.999 KB does not show as "1024 KB"
    public void Size_AC7(AppLanguage language, long bytes, string expected)
    {
        var l = Localizer(language);

        Assert.Equal(expected, RowFormatter.Size(new ProgramData { SizeBytes = bytes }, l));
    }

    [Fact]
    public void Size_UnknownCalculatingAndAtLeast()
    {
        var l = Localizer(AppLanguage.En);

        Assert.Equal("—", RowFormatter.Size(new ProgramData(), l));
        Assert.Equal("…", RowFormatter.Size(new ProgramData { SizeBytes = 5, SizeState = SizeState.Calculating }, l));
        Assert.Equal("≥ 1.5 MB", RowFormatter.Size(new ProgramData { SizeBytes = 1_572_864, SizeState = SizeState.AtLeast }, l));
    }

    [Theory]
    [InlineData(AppLanguage.Ru, "15.03.2024")]
    [InlineData(AppLanguage.En, "3/15/2024")]
    public void Date_AC8(AppLanguage language, string expected)
    {
        var l = Localizer(language);

        Assert.Equal(expected, RowFormatter.Date(new ProgramData { InstallDate = new DateOnly(2024, 3, 15) }, l));
        Assert.Equal("—", RowFormatter.Date(new ProgramData(), l));
    }

    [Fact]
    public void Badges_AreInTheFixedOrder_AndOnlyTheSetOnes() // AC-3, AC-4
    {
        var l = Localizer(AppLanguage.Ru);

        var all = RowFormatter.Badges(ProgramTraits.Broken | ProgramTraits.New | ProgramTraits.Is32Bit | ProgramTraits.AntiCheat | ProgramTraits.Launcher, l);
        var some = RowFormatter.Badges(ProgramTraits.Broken | ProgramTraits.New | ProgramTraits.Is32Bit, l);

        Assert.Equal(["Лаунчер", "Античит", "32-бит", "Новое", "Нет на диске"], all.Select(b => b.Text));
        Assert.Equal(["32-бит", "Новое", "Нет на диске"], some.Select(b => b.Text));
        Assert.Equal([false, false, true], some.Select(b => b.IsWarning));
        Assert.Empty(RowFormatter.Badges(ProgramTraits.System | ProgramTraits.Game, l));
    }

    [Theory]
    [InlineData("Discord", "D")]
    [InlineData("7-Zip", "7")]
    [InlineData("{A403-1}", "A")] // the spec example "{4A03-…}" gives "4" by FR-4 (a digit counts), see dev-notes
    [InlineData("—", "?")]
    [InlineData("ёлка", "Ё")]
    public void PlaceholderLetter_AC5(string name, string letter) => Assert.Equal(letter, PlaceholderTile.For(name).Letter);

    [Fact]
    public void PlaceholderColor_IsStable_AC6()
    {
        // FNV-1a 32 reference values: the color must not depend on the machine or the run.
        Assert.Equal(0x811C9DC5u, PlaceholderTile.Fnv1a32(string.Empty));
        Assert.Equal(0xE40C292Cu, PlaceholderTile.Fnv1a32("a"));
        Assert.Equal(0xBF9CF968u, PlaceholderTile.Fnv1a32("foobar"));
        Assert.Equal(PlaceholderTile.For("Discord").Index, PlaceholderTile.For("DISCORD").Index);
        Assert.Equal((int)(PlaceholderTile.Fnv1a32("discord") % 8), PlaceholderTile.For("Discord").Index);
        Assert.All(new[] { "a", "b", "Яблоко", "7-Zip", "x" }, n => Assert.InRange(PlaceholderTile.For(n).Index, 0, 7));
    }

    [Theory]
    [InlineData(AppLanguage.Ru, 21, "21 программа")]
    [InlineData(AppLanguage.Ru, 22, "22 программы")]
    [InlineData(AppLanguage.Ru, 25, "25 программ")]
    [InlineData(AppLanguage.Ru, 11, "11 программ")]
    [InlineData(AppLanguage.Ru, 1, "1 программа")]
    [InlineData(AppLanguage.En, 21, "21 programs")]
    [InlineData(AppLanguage.En, 1, "1 program")]
    public void SummaryCount_AC9(AppLanguage language, int count, string expected)
    {
        var l = Localizer(language);
        var rows = Enumerable.Range(0, count).Select(i => new ProgramRowViewModel(P("p" + i, "P" + i), l)).ToList();

        Assert.StartsWith(expected + " · ", SummaryFormatter.Format(rows, l), StringComparison.Ordinal);
    }

    [Fact]
    public void SummaryTotal_CountsOnlyKnownSizes_AC10()
    {
        var l = Localizer(AppLanguage.Ru);
        var rows = new[]
        {
            new ProgramRowViewModel(P("a", "A", size: 1L << 30), l),
            new ProgramRowViewModel(P("b", "B", size: 512L << 20), l),
            new ProgramRowViewModel(P("c", "C"), l),
            new ProgramRowViewModel(P("d", "D", size: 999, sizeState: SizeState.Calculating), l),
        };

        Assert.Equal("4 программы · 1,5 ГБ", SummaryFormatter.Format(rows, l));
        Assert.Equal("0 программ · 0 КБ", SummaryFormatter.Format([], l)); // F-024 AC-8
    }
}
