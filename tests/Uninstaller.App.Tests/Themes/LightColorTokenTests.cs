using System.Windows;
using System.Windows.Media;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-015 AC-1, AC-2: the light dictionary has the keys of the dark one, the table values and readable text.</summary>
public sealed class LightColorTokenTests
{
    private const string Table =
        "Text=#FF22252B Sub=#FF5B606B Accent=#FF5566C0 OnAccent=#FFFFFFFF Icon=#FF4C5CB5 " +
        "Chip=#FFE9EBF2 ChipHover=#FFDFE2EC Hover=#FFE5E8F3 Sel=#FFDDE0F1 Edge=#171C232F " +
        "Track=#FFD5D9DF PillText=#FF555A66 PillBackground=#FFE9EBF2 Success=#FF2C7044 SuccessText=#FF2C7044 " +
        "SuccessBackground=#262C7044 Warning=#FF7A5A0C WarningBackground=#2680600F Error=#FFA83C33 Backdrop=#6630363F " +
        "WindowBackground=#FFEEF0F5 Panel=#FFFAFBFD Modal=#FFFAFBFD GoBorder=#1FFFFFFF GoHoverOverlay=#1FFFFFFF " +
        "SwitchKnob=#FFFFFFFF Tile1=#FF4C5CB5 Tile2=#FF6F4BA8 Tile3=#FFA8446A Tile4=#FFA8503F " +
        "Tile5=#FF7A6212 Tile6=#FF3C7550 Tile7=#FF25708C Tile8=#FF8A5A20";

    [Fact]
    public void Light_HasTheKeysAndTypesOfDark_AC1() => WpfHost.Run(() =>
    {
        var dark = WpfHost.Load("Themes/Colors.Dark.xaml");
        var light = WpfHost.Load("Themes/Colors.Light.xaml");

        string Describe(ResourceDictionary d, object key) => $"{key} ({d[key]?.GetType().Name})";
        var onlyDark = dark.Keys.Cast<object>().Where(k => !light.Contains(k) || light[k]?.GetType() != dark[k]?.GetType()).Select(k => Describe(dark, k));
        var onlyLight = light.Keys.Cast<object>().Where(k => !dark.Contains(k)).Select(k => Describe(light, k));

        var problems = onlyDark.Select(s => "missing/different in Light: " + s).Concat(onlyLight.Select(s => "missing in Dark: " + s)).ToList();
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    });

    [Fact]
    public void Light_TableValuesMatch_AC1() => WpfHost.Run(() =>
    {
        var light = WpfHost.Load("Themes/Colors.Light.xaml");
        foreach (var pair in Table.Split(' '))
        {
            var (token, hex) = (pair.Split('=')[0], pair.Split('=')[1]);
            Assert.Equal((Color)ColorConverter.ConvertFromString(hex), Assert.IsType<Color>(light[$"Color.{token}"]));
            Assert.Equal((Color)light[$"Color.{token}"], Assert.IsType<SolidColorBrush>(light[$"Brush.{token}"]).Color);
        }
    });

    [Theory]
    [InlineData("Text")]
    [InlineData("Sub")]
    [InlineData("PillText")]
    [InlineData("Error")]
    [InlineData("SuccessText")]
    [InlineData("Warning")]
    public void TextTokens_HaveContrastOfAtLeast4_5OnTheWindow_AC2(string token) => WpfHost.Run(() =>
    {
        var light = WpfHost.Load("Themes/Colors.Light.xaml");
        var ratio = Contrast((Color)light["Color.WindowBackground"], (Color)light[$"Color.{token}"]);

        Assert.True(ratio >= 4.5, $"{token}: contrast {ratio:F2}");
    });

    /// <summary>WCAG contrast of two opaque colors.</summary>
    internal static double Contrast(Color a, Color b)
    {
        var (l1, l2) = (Luminance(a), Luminance(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
    }
}
