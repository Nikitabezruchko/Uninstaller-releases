using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Services;

/// <summary>Switches the stock WPF-UI controls to the dark or light theme with the Frost accent.</summary>
public static class WpfUiTheme
{
    public static void Apply(bool light, Color accent)
    {
        ApplicationThemeManager.Apply(light ? ApplicationTheme.Light : ApplicationTheme.Dark, WindowBackdropType.None, updateAccent: false);

        // All four shades are passed explicitly, otherwise the theme lightens or darkens the accent.
        ApplicationAccentColorManager.Apply(accent, accent, accent, accent);
    }
}
