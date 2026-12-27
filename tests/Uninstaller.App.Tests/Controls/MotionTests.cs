using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>The pointer motion of the buttons: a light under the pointer and a press. Off together with the animations of Windows.</summary>
public sealed class MotionTests
{
    [Theory]
    [InlineData("Button.Chip")]
    [InlineData("Button.Go")]
    public void Button_LightsUpUnderThePointerAndGivesWayWhenPressed(string style) => WpfHost.Run(() =>
    {
        var button = WpfHost.Styled(style, new Button { Content = "OK" });
        var animated = SystemParameters.ClientAreaAnimation;

        button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
        button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseMoveEvent });
        button.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });

        Assert.Equal(animated, WpfHost.Part<Border>(button, "Glow").BorderBrush is RadialGradientBrush);
        Assert.Equal(animated, button.RenderTransform is ScaleTransform);

        button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseLeaveEvent });
        var until = DateTime.UtcNow.AddSeconds(5);
        while (button.RenderTransform is ScaleTransform { ScaleX: not 1 } && DateTime.UtcNow < until)
        {
            WpfHost.Pump();
        }

        Assert.True(button.RenderTransform is not ScaleTransform scale || scale.ScaleX == 1); // back to its own size
    });
}
