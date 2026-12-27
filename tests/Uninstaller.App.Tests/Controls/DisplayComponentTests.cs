using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Uninstaller.App.Controls;
using Uninstaller.App.Tests.Ui;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-9, AC-11, AC-12, AC-13: icon tile, badges and metric cell.</summary>
public sealed class DisplayComponentTests
{
    private static readonly Color Blue = Color.FromRgb(0x0A, 0x84, 0xFF);

    [Fact]
    public void IconTile_TintsTheBackgroundAndColorsTheLetter() => WpfHost.Run(() =>
    {
        var tile = new IconTile { BaseColor = Blue, Letter = "D" };
        WpfHost.Layout(tile);
        var root = WpfHost.Part<Border>(tile, "Root");
        var letter = WpfHost.Part<TextBlock>(tile, "Label");

        Assert.Equal((36d, 36d), (tile.ActualWidth, tile.ActualHeight));
        Assert.Equal(new CornerRadius(10), root.CornerRadius);
        Assert.Equal("#290A84FF", WpfHost.Argb(root.Background));
        Assert.Equal(("D", "#FF0A84FF", Visibility.Visible), (letter.Text, WpfHost.Argb(letter.Foreground), letter.Visibility));
        Assert.Equal((15d, FontWeights.Bold), (letter.FontSize, letter.FontWeight));
        Assert.True(tile.TintBrush.IsFrozen && tile.GlyphBrush.IsFrozen);
    });

    [Fact]
    public void IconTile_ShowsSymbolInsteadOfLetter_OrImageWithoutTint() => WpfHost.Run(() =>
    {
        var tile = new IconTile { BaseColor = Blue, Letter = "D", Symbol = SymbolRegular.Apps24 };
        var root = WpfHost.Layout(tile);

        Assert.Equal(Visibility.Visible, WpfHost.Part<SymbolIcon>(tile, "Icon").Visibility);
        Assert.Equal(Visibility.Collapsed, WpfHost.Part<TextBlock>(tile, "Label").Visibility);

        tile.Image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        WpfHost.Arrange(root);

        Assert.Equal(WpfHost.Argb(Brushes.Transparent), WpfHost.Argb(WpfHost.Part<Border>(tile, "Root").Background));
        Assert.Equal(Visibility.Collapsed, WpfHost.Part<Grid>(tile, "Glyphs").Visibility);
    });

    [Theory]
    [InlineData("Badge.Status", "Brush.PillText", "Brush.PillBackground", null, 0)]
    [InlineData("Badge.Confidence.High", "Brush.SuccessText", "Brush.SuccessBackground", null, 0)]
    [InlineData("Badge.Confidence.Medium", "Brush.Warning", "Brush.WarningBackground", null, 0)]
    [InlineData("Badge.Confidence.Low", "Brush.Sub", null, "Brush.Sub", 1)]
    public void Badge_HasPillShapeAndVariantColors(string key, string text, string? fill, string? outline, double thickness) =>
        WpfHost.Run(() =>
        {
            var badge = WpfHost.Styled(key, new ContentControl { Content = "Загрузка", VerticalAlignment = VerticalAlignment.Top });
            var root = WpfHost.Part<Border>(badge, "Root");
            var label = Assert.Single(WpfHost.Descendants<TextBlock>(badge));
            string Resource(string name) => WpfHost.Argb((Brush)badge.FindResource(name));

            Assert.Equal(20, badge.ActualHeight);
            Assert.True(badge.ActualWidth < 200, "width follows the text");
            Assert.Equal(new CornerRadius(10), root.CornerRadius);
            Assert.Equal((11d, FontWeights.SemiBold), (label.FontSize, label.FontWeight));
            Assert.Equal(Resource(text), WpfHost.Argb(label.Foreground));
            Assert.Equal(fill is null ? WpfHost.Argb(Brushes.Transparent) : Resource(fill), WpfHost.Argb(root.Background));
            Assert.Equal(new Thickness(thickness), root.BorderThickness);
            if (outline is not null)
            {
                Assert.Equal(Resource(outline), WpfHost.Argb(root.BorderBrush));
            }

            Assert.False(badge.Focusable);
        });

    [Fact]
    public void MetricCell_HasCaptionAboveValue() => WpfHost.Run(() =>
    {
        var cell = WpfHost.Styled("Metric.Cell", new HeaderedContentControl { Header = "Размер", Content = "1,2 ГБ" });
        var root = WpfHost.Part<Border>(cell, "Root");
        var label = WpfHost.Part<TextBlock>(cell, "Label");
        var value = WpfHost.Part<TextBlock>(cell, "Value");
        string Resource(string name) => WpfHost.Argb((Brush)cell.FindResource(name));

        Assert.Equal(new Thickness(10, 7, 10, 7), root.Padding);
        Assert.Equal(new CornerRadius(12), root.CornerRadius);
        Assert.Equal((Resource("Brush.Chip"), Resource("Brush.Edge")), (WpfHost.Argb(root.Background), WpfHost.Argb(root.BorderBrush)));
        Assert.Equal(("Размер", 12d, FontWeights.Normal), (label.Text, label.FontSize, label.FontWeight));
        Assert.Equal(("1,2 ГБ", 13d, FontWeights.SemiBold), (value.Text, value.FontSize, value.FontWeight));
        Assert.Equal((Resource("Brush.Sub"), Resource("Brush.Text")), (WpfHost.Argb(label.Foreground), WpfHost.Argb(value.Foreground)));
        Assert.True(label.TranslatePoint(default, cell).Y < value.TranslatePoint(default, cell).Y);
    });

    [Fact]
    public void MetricCell_LimitsLongValueToTwoLinesAndKeepsItInTheTooltip() => WpfHost.Run(() =>
    {
        var content = string.Concat(Enumerable.Repeat("value ", 50));
        var cell = WpfHost.Styled("Metric.Cell", new HeaderedContentControl { Header = "Path", Content = content, Width = 150 });
        var value = WpfHost.Part<TextBlock>(cell, "Value");

        Assert.Equal(34, value.ActualHeight);
        Assert.Equal(TextTrimming.CharacterEllipsis, value.TextTrimming);
        Assert.Equal(content, cell.ToolTip);
    });
}
