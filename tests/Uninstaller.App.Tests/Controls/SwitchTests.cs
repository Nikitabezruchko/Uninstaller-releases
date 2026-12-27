using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-10: the switch. Space toggling comes with the ToggleButton type.</summary>
public sealed class SwitchTests
{
    [Fact]
    public void Toggle_MovesTheKnobAndChangesTheTrack() => WpfHost.Run(() =>
    {
        var toggle = WpfHost.Styled("Toggle.Switch", new ToggleButton { VerticalAlignment = VerticalAlignment.Top });
        var track = WpfHost.Part<Border>(toggle, "Track");
        var knob = WpfHost.Part<Ellipse>(toggle, "Knob");
        var provider = (IToggleProvider)new ToggleButtonAutomationPeer(toggle).GetPattern(PatternInterface.Toggle);

        Assert.Equal((36d, 22d), (toggle.ActualWidth, toggle.ActualHeight));
        Assert.Equal((18d, 18d), (knob.ActualWidth, knob.ActualHeight));
        AssertOff();

        provider.Toggle();
        WpfHost.Arrange((FrameworkElement)toggle.Parent);
        Assert.True(toggle.IsChecked);
        Assert.Equal(WpfHost.Argb((Brush)toggle.FindResource("Brush.Accent")), WpfHost.Argb(track.Background));
        Assert.Equal(16, VisualTreeHelper.GetOffset(knob).X);

        provider.Toggle();
        WpfHost.Arrange((FrameworkElement)toggle.Parent);
        Assert.False(toggle.IsChecked);
        AssertOff();

        void AssertOff()
        {
            Assert.Equal(WpfHost.Argb((Brush)toggle.FindResource("Brush.Track")), WpfHost.Argb(track.Background));
            Assert.Equal(2, VisualTreeHelper.GetOffset(knob).X);
        }
    });

    [Fact]
    public void Caption_IsLeftOfTheTrack_AndDisabledIsDimmed() => WpfHost.Run(() =>
    {
        var toggle = WpfHost.Styled("Toggle.Switch", new ToggleButton { Content = "Limit", IsEnabled = false });
        var track = WpfHost.Part<Border>(toggle, "Track");
        var caption = WpfHost.Part<ContentPresenter>(toggle, "Label");

        Assert.Equal(0.4, toggle.Opacity);
        Assert.True(caption.ActualWidth > 0);
        Assert.True(caption.TranslatePoint(default, toggle).X < track.TranslatePoint(default, toggle).X);
        Assert.NotNull(toggle.FocusVisualStyle);
    });
}
