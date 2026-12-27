using System.Windows.Controls;
using Uninstaller.App.Controls;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>The smooth progress bar must still hold the value once the animation is over.</summary>
public sealed class SmoothValueTests
{
    [Fact]
    public void ValueStaysAfterTheAnimation() => WpfHost.Run(() =>
    {
        var bar = WpfHost.Styled("ProgressBar.Striped", new ProgressBar());

        Motion.SetSmoothValue(bar, 60);
        var until = DateTime.UtcNow.AddSeconds(1);
        while (DateTime.UtcNow < until)
        {
            WpfHost.Pump();
        }

        Assert.Equal(60, bar.Value);
    });
}
