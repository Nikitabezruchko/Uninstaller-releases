using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NSubstitute;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-1..4: chip and go buttons with their size variants.</summary>
public sealed class ButtonStyleTests
{
    private static readonly string[] AllStyles =
    [
        "Button.Chip", "Button.Chip.Dialog", "Button.Chip.Action", "Button.Chip.Icon",
        "Button.Go", "Button.Go.Dialog", "Button.Go.Action",
    ];

    public static TheoryData<string> Styles { get; } = new(AllStyles);

    [Theory]
    [InlineData("Button.Chip", 30, 15)]
    [InlineData("Button.Chip.Dialog", 38, 19)]
    [InlineData("Button.Chip.Action", 44, 22)]
    [InlineData("Button.Chip.Icon", 36, 18)]
    [InlineData("Button.Go", 30, 15)]
    [InlineData("Button.Go.Dialog", 38, 19)]
    [InlineData("Button.Go.Action", 44, 22)]
    public void SizeVariant_HasHeightAndRadius(string key, double height, double radius) => WpfHost.Run(() =>
    {
        var button = WpfHost.Styled(key, new Button { Content = "OK", VerticalAlignment = VerticalAlignment.Top });

        Assert.Equal(height, button.ActualHeight);
        Assert.Equal(new CornerRadius(radius), WpfHost.Part<Border>(button, "Root").CornerRadius);
        Assert.NotNull(button.FocusVisualStyle);
    });

    [Theory]
    [InlineData("Button.Chip")]
    [InlineData("Button.Go")]
    public void DialogAndActionVariants_HaveSpecifiedWidth(string family) => WpfHost.Run(() =>
    {
        var dialog = WpfHost.Styled(family + ".Dialog", new Button { Content = "OK", HorizontalAlignment = HorizontalAlignment.Left });
        var action = WpfHost.Styled(family + ".Action", new Button { Content = "OK" });

        Assert.True(dialog.ActualWidth >= 96, $"dialog width {dialog.ActualWidth}");
        Assert.Equal(400, action.ActualWidth);
    });

    [Fact]
    public void IconVariant_HasSpecifiedWidth() => WpfHost.Run(() =>
        Assert.Equal(48, WpfHost.Styled("Button.Chip.Icon", new Button()).ActualWidth));

    [Fact]
    public void Chip_UsesChipFillAndEdgeBorder() => WpfHost.Run(() =>
    {
        var button = WpfHost.Styled("Button.Chip", new Button { Content = "Удалить" });
        var root = WpfHost.Part<Border>(button, "Root");

        Assert.Equal(WpfHost.Argb((Brush)button.FindResource("Brush.Chip")), WpfHost.Argb(root.Background));
        Assert.Equal(WpfHost.Argb((Brush)button.FindResource("Brush.Edge")), WpfHost.Argb(root.BorderBrush));
        Assert.Equal(new Thickness(1), root.BorderThickness);
        var text = Assert.Single(WpfHost.Descendants<TextBlock>(button), t => t.Text == "Удалить");
        Assert.Equal((13d, FontWeights.Medium), (text.FontSize, text.FontWeight));
        Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
    });

    [Fact]
    public void Go_UsesTheAccentFillWithReadableTextAndNoShadow() => WpfHost.Run(() =>
    {
        var button = WpfHost.Styled("Button.Go", new Button { Content = "OK" });
        var root = WpfHost.Part<Border>(button, "Root");

        Assert.Equal(WpfHost.Argb((Brush)button.FindResource("Brush.Accent")), WpfHost.Argb(root.Background));
        Assert.Equal(WpfHost.Argb((Brush)button.FindResource("Brush.GoBorder")), WpfHost.Argb(root.BorderBrush));
        Assert.Equal(WpfHost.Argb((Brush)button.FindResource("Brush.OnAccent")), WpfHost.Argb(button.Foreground));
        Assert.All(WpfHost.Descendants<Border>(button), b => Assert.Null(b.Effect));
    });

    [Theory]
    [MemberData(nameof(Styles))]
    public void Disabled_IsDimmedAndDoesNotExecute(string key) => WpfHost.Run(() =>
    {
        var command = Substitute.For<ICommand>();
        command.CanExecute(Arg.Any<object?>()).Returns(true);
        var button = WpfHost.Styled(key, new Button { Content = "OK", Command = command, IsEnabled = false });

        Assert.Equal(0.4, button.Opacity);
        var invoke = (IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke);
        Assert.Throws<ElementNotEnabledException>(invoke.Invoke);
        WpfHost.Pump();
        command.DidNotReceive().Execute(Arg.Any<object?>());
    });

    [Fact]
    public void LongText_DoesNotGrowTheButton() => WpfHost.Run(() =>
    {
        var button = WpfHost.Styled("Button.Chip", new Button { Content = new string('W', 200), Width = 120 });

        Assert.Equal(30, button.ActualHeight);
        Assert.True(Assert.Single(WpfHost.Descendants<TextBlock>(button), t => t.Text.StartsWith('W')).ActualWidth <= 120);
    });
}
