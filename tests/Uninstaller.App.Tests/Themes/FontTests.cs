using System.IO;
using System.Windows;
using System.Windows.Media;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-011 AC-7, AC-8, AC-13: the interface font and the license of the shipped Inter.</summary>
public sealed class FontTests
{
    [Theory]
    [InlineData(400)]
    [InlineData(600)]
    [InlineData(700)]
    public void Typeface_IsSegoeUiWithCyrillic(int weight) => WpfHost.Run(() =>
    {
        var family = (FontFamily)WpfHost.Load("Themes/Tokens.Shared.xaml")["Font.Ui"];
        var typeface = new Typeface(family, FontStyles.Normal, FontWeight.FromOpenTypeWeight(weight), FontStretches.Normal);

        Assert.True(typeface.TryGetGlyphTypeface(out var glyphs));

        Assert.Contains("/seg", glyphs.FontUri.ToString(), StringComparison.OrdinalIgnoreCase); // segoeui, seguisb, segoeuib
        Assert.Equal(weight, glyphs.Weight.ToOpenTypeWeight());
        Assert.Equal(StyleSimulations.None, glyphs.StyleSimulations);
        Assert.All("АаЯяЁёЩщ0123456789—«»", c => Assert.True(glyphs.CharacterToGlyphMap.ContainsKey(c), $"no glyph for '{c}'"));
    });

    [Fact]
    public void FontFamily_IsSegoeUi() => WpfHost.Run(() =>
    {
        var family = (FontFamily)WpfHost.Load("Themes/Tokens.Shared.xaml")["Font.Ui"];

        // The user chose the Windows font over the embedded Inter (2026-12-24).
        Assert.Equal("Segoe UI", family.Source);
    });

    [Fact]
    public void FontLicense_ShipsWithTheApplication()
    {
        var notices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt"));

        Assert.Contains("Inter Project Authors", notices, StringComparison.Ordinal);
        Assert.Contains("SIL OPEN FONT LICENSE Version 1.1", notices, StringComparison.Ordinal);
    }
}
