using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-011 AC-1..4, AC-10: the dark color dictionary.</summary>
public sealed class ColorTokenTests
{
    private const string Expected =
        "Text=#FFE9EAEE Sub=#FFA0A2AD Accent=#FF5566C0 OnAccent=#FFFFFFFF Icon=#FFA3B0F2 " +
        "Chip=#FF282A32 ChipHover=#FF31343E Hover=#FF23252E Sel=#FF323645 Edge=#12FFFFFF " +
        "Track=#FF33353C PillText=#FFB4B7C4 PillBackground=#FF282A32 Success=#FF86C79B SuccessText=#FF86C79B " +
        "SuccessBackground=#2686C79B Warning=#FFDCC07E WarningBackground=#26DCC07E Error=#FFEB948C Backdrop=#AD0A0B0D " +
        "WindowBackground=#FF17181D Panel=#FF1E2026 Modal=#FF1E2026 GoBorder=#1FFFFFFF GoHoverOverlay=#1FFFFFFF " +
        "SwitchKnob=#FFFFFFFF Tile1=#FFA3B0F2 Tile2=#FFC6A6E8 Tile3=#FFE89AB0 Tile4=#FFE0A080 " +
        "Tile5=#FFD8C480 Tile6=#FF93CBA4 Tile7=#FF86C3DA Tile8=#FFD9A877";

    [Fact]
    public void EveryToken_HasTheSpecifiedColor() => WpfHost.Run(() =>
    {
        var colors = LoadColors();

        foreach (var pair in Expected.Split(' '))
        {
            var (token, hex) = (pair.Split('=')[0], pair.Split('=')[1]);
            var expected = (Color)ColorConverter.ConvertFromString(hex);
            var actual = Assert.IsType<Color>(colors[$"Color.{token}"]);

            Assert.True(
                Math.Abs(expected.A - actual.A) <= 1 && expected.R == actual.R && expected.G == actual.G && expected.B == actual.B,
                $"{token}: expected {hex}, got {actual.ToString(CultureInfo.InvariantCulture)}");
        }
    });

    [Fact]
    public void ColorsAndBrushes_ComeInPairs() => WpfHost.Run(() =>
    {
        var colors = LoadColors();
        var colorTokens = Tokens(colors, "Color.");

        Assert.Equal(colorTokens, Tokens(colors, "Brush."));
        Assert.All(colorTokens, token =>
            Assert.Equal((Color)colors[$"Color.{token}"], Assert.IsType<SolidColorBrush>(colors[$"Brush.{token}"]).Color));
    });

    [Fact]
    public void AllBrushesAndEffects_AreFrozen() => WpfHost.Run(() =>
    {
        var colors = LoadColors();
        var freezables = colors.Keys.Cast<string>().Select(k => (Key: k, Value: colors[k] as Freezable))
            .Where(x => x.Value is not null).ToList();

        Assert.NotEmpty(freezables);
        Assert.All(freezables, x => Assert.True(x.Value!.IsFrozen, x.Key));
    });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public void BrandColor_IsReadableOnButtonsAndAsIcons(string theme) => WpfHost.Run(() =>
    {
        var colors = WpfHost.Load($"Themes/Colors.{theme}.xaml");
        double Contrast(string a, string b) => LightColorTokenTests.Contrast((Color)colors["Color." + a], (Color)colors["Color." + b]);

        Assert.True(Contrast("OnAccent", "Accent") >= 4.5, "text on the main button");
        Assert.All(new[] { "WindowBackground", "Panel", "Chip", "Sel" }, on =>
        {
            Assert.True(Contrast("Icon", on) >= 3, $"icon on {on}");
            Assert.True(Contrast("Text", on) >= 4.5, $"text on {on}");
            Assert.True(Contrast("Sub", on) >= 4.5, $"secondary text on {on}: {Contrast("Sub", on):F2}");
        });
    });

    private static ResourceDictionary LoadColors() => WpfHost.Load("Themes/Colors.Dark.xaml");

    private static List<string> Tokens(ResourceDictionary dictionary, string prefix) =>
        dictionary.Keys.Cast<string>()
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => k[prefix.Length..])
            .Order(StringComparer.Ordinal)
            .ToList();
}
