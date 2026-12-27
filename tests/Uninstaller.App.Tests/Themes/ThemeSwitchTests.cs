using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Uninstaller.App.Theming;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Themes;

/// <summary>F-015 AC-6: elements already on screen take the new brushes (DynamicResource) without being recreated.</summary>
public sealed class ThemeSwitchTests
{
    [Fact]
    public void Switch_UpdatesBrushesOfExistingElements_AC6()
    {
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var resources = Application.Current.Resources;
            var surface = new AppThemeSurface(resources, (Color)resources["Color.Accent"]);
            var elements = new[] { Create(), Create() };
            var host = new StackPanel();
            elements.ToList().ForEach(e => host.Children.Add(e));
            var window = new Window { Content = host }; // not shown: windows of the application get the resource change
            try
            {
                surface.Show(light: true);
                WpfHost.Pump();
                Assert.All(elements, e =>
                {
                    Assert.Equal("#FFE9EBF2", WpfHost.Argb(e.Background));
                    Assert.Equal("#FF22252B", WpfHost.Argb(((TextBlock)e.Child).Foreground));
                });

                surface.Show(light: false);
                WpfHost.Pump();
                Assert.All(elements, e =>
                {
                    Assert.Equal("#FF282A32", WpfHost.Argb(e.Background));
                    Assert.Equal("#FFE9EAEE", WpfHost.Argb(((TextBlock)e.Child).Foreground));
                });
            }
            finally
            {
                surface.Show(light: false);
            }
        });
    }

    private static Border Create()
    {
        var text = new TextBlock();
        text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text");
        var border = new Border { Child = text };
        border.SetResourceReference(Border.BackgroundProperty, "Brush.Chip");
        return border;
    }
}
