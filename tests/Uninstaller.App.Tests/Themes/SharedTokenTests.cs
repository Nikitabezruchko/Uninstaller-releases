using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-011 AC-5, AC-6: sizes, radii, spacing, text styles and the shadow effects built from them.</summary>
public sealed class SharedTokenTests
{
    private static readonly Dictionary<string, object> Metrics = BuildMetrics();

    [Fact]
    public void EverySizeRadiusAndSpacing_HasTheSpecifiedValue() => WpfHost.Run(() =>
    {
        var shared = WpfHost.Load("Themes/Tokens.Shared.xaml");

        Assert.All(Metrics, pair => Assert.Equal(pair.Value, shared[pair.Key]));
    });

    [Theory]
    [InlineData("Text.Body", 13, 400, "Brush.Text")]
    [InlineData("Text.SectionTitle", 18, 700, "Brush.Text")]
    [InlineData("Text.Subtitle", 12, 400, "Brush.Sub")]
    [InlineData("Text.InspectorTitle", 20, 600, "Brush.Text")]
    [InlineData("Text.BigNumber", 32, 700, "Brush.Text")]
    [InlineData("Text.ColumnHeader", 12, 600, "Brush.Sub")]
    [InlineData("Text.MetricLabel", 12, 400, "Brush.Sub")]
    [InlineData("Text.MetricValue", 13, 600, "Brush.Text")]
    public void TextStyle_HasSizeWeightAndDynamicColor(string key, double size, int weight, string brushKey) => WpfHost.Run(() =>
    {
        var style = (Style)WpfHost.Load("Themes/Tokens.Shared.xaml")[key];
        object Value(DependencyProperty property) => style.Setters.OfType<Setter>().Single(s => s.Property == property).Value;

        Assert.Equal(typeof(TextBlock), style.TargetType);
        Assert.Equal(size, Value(TextBlock.FontSizeProperty));
        Assert.Equal(weight, ((FontWeight)Value(TextBlock.FontWeightProperty)).ToOpenTypeWeight());
        Assert.Equal(brushKey, Assert.IsType<DynamicResourceExtension>(Value(TextBlock.ForegroundProperty)).ResourceKey);
    });

    private static Dictionary<string, object> BuildMetrics()
    {
        var metrics = new Dictionary<string, object>(StringComparer.Ordinal);

        const string doubles =
            "Size.Window.Width=1100 Size.Window.Height=720 Size.Window.MinWidth=1100 Size.Window.MinHeight=640 " +
            "Size.TitleBar.Height=32 Size.WindowButton.Width=34 Size.WindowButton.Height=26 Size.WindowButton.Icon=11 " +
            "Opacity.WindowButtonIcon=0.78 Opacity.WindowButtonIconHover=1 Size.Sidebar.Width=196 Size.Inspector.Width=316 " +
            "Space.InspectorGap=10 Size.MenuItem.Height=32 Size.MenuItem.Icon=16 Size.MenuItem.CounterFont=12 " +
            "Size.Button.Height=30 Size.RoundButton.Width=48 Size.RoundButton.Height=36 Size.ActionButton.Height=44 " +
            "Size.ActionColumn.Width=72 Size.DialogButton.Height=38 Size.DialogButton.MinWidth=96 Size.RowIcon=36 " +
            "Space.RowGap=4 Size.Switch.Width=36 Size.Switch.Height=22 Size.Switch.Knob=18 Size.Modal.Width=480";
        foreach (var pair in doubles.Split(' '))
        {
            var parts = pair.Split('=');
            metrics[parts[0]] = double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
        }

        const string radii =
            "WindowButton=9 Panel=16 MenuItem=10 Button=15 RoundButton=18 ActionButton=22 DialogButton=19 " +
            "Row=14 RowIcon=10 Metric=12 Modal=24 ModalGroup=14";
        foreach (var pair in radii.Split(' '))
        {
            var parts = pair.Split('=');
            metrics["Radius." + parts[0]] = new CornerRadius(double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
        }

        metrics["Space.WindowLayer"] = new Thickness(10);
        metrics["Space.Row"] = new Thickness(12, 10, 12, 10);
        metrics["Space.Metric"] = new Thickness(10, 7, 10, 7);
        return metrics;
    }
}
