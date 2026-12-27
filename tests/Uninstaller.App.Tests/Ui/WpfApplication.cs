using System.Windows;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace Uninstaller.App.Tests.Ui;

/// <summary>
/// The window tests need application-level resources (the window XAML references styles by StaticResource, as in the real app).
/// One non-running Application on the shared STA thread carries the same dictionaries as App.xaml.
/// </summary>
internal static class WpfApplication
{
    public static void Ensure() => WpfHost.Run(() =>
    {
        if (Application.Current is not null)
        {
            return;
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var dictionaries = app.Resources.MergedDictionaries;
        dictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        dictionaries.Add(new ControlsDictionary());
        dictionaries.Add(WpfHost.Load("Themes/Tokens.Shared.xaml"));
        dictionaries.Add(WpfHost.Load("Themes/Colors.Dark.xaml"));
        dictionaries.Add(WpfHost.Load("Themes/Controls/All.xaml"));
    });
}
