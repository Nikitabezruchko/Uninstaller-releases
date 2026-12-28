using System.Windows;
using System.Windows.Controls;
using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Shell;

/// <summary>F-013 AC-7, AC-8: parameters and measured areas of the window (created on the STA thread, laid out, never shown).</summary>
public sealed class MainWindowLayoutTests
{
    private static T WithWindow<T>(Func<MainWindow, T> check)
    {
        WpfApplication.Ensure();
        return WpfHost.Run(() =>
        {
            var window = new MainWindow(
                new ShellViewModel(new NavigationService(), new ImmediateDispatcher(), new DialogHostViewModel()),
                Substitute.For<IDialogService>());
            try
            {
                var root = (FrameworkElement)window.Content;
                root.Measure(new Size(1100, 720));
                root.Arrange(new Rect(0, 0, 1100, 720));
                root.UpdateLayout();
                return check(window);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ReportButton_DisplaysTheLocalizedCaption()
    {
        WithWindow(window =>
        {
            var button = (Button)window.FindName("ReportButton");
            button.Visibility = Visibility.Visible;
            button.Width = 84;
            button.Height = 36;
            ((FrameworkElement)window.Content).UpdateLayout();
            var caption = Assert.Single(WpfHost.Descendants<TextBlock>(button), text => text.ActualWidth > 0);
            Assert.Equal(LocalizationService.Shared["Report.Button"], caption.Text);
            Assert.Equal(TextWrapping.Wrap, caption.TextWrapping);
            return true;
        });
    }

    [Fact]
    public void Window_HasSizesFromDesign_NoTransparency_AndTitle_AC7()
    {
        var parameters = WithWindow(w => (w.Width, w.Height, w.MinWidth, w.MinHeight, w.AllowsTransparency, w.WindowStyle, w.Title));

        Assert.Equal((1100d, 720d, 1100d, 640d, false, WindowStyle.None), (parameters.Width, parameters.Height, parameters.MinWidth, parameters.MinHeight, parameters.AllowsTransparency, parameters.WindowStyle));
        Assert.Equal("Uninstaller", parameters.Title);
    }

    [Fact]
    public void Areas_HaveTheMeasuresOfTheDesign_AC8()
    {
        var m = WithWindow(w =>
        {
            var root = (FrameworkElement)w.Content;
            double Left(string name) => ((FrameworkElement)w.FindName(name)).TransformToAncestor(root).Transform(new Point(0, 0)).X;
            var buttons = WpfHost.Descendants<Button>(root).Where(b => b.Width == 34).ToList();
            var center = (FrameworkElement)w.FindName("Center");
            var inspector = (FrameworkElement)w.FindName("Inspector");
            return new
            {
                TitleHeight = ((FrameworkElement)w.FindName("TitleBar")).ActualHeight,
                Sidebar = ((FrameworkElement)w.FindName("Sidebar")).ActualWidth,
                Inspector = inspector.ActualWidth,
                Gap = Left("Inspector") - (Left("Center") + center.ActualWidth),
                LayerPadding = ((Control)w.FindName("Layer")).Padding,
                Buttons = buttons.Select(b => (b.ActualWidth, b.ActualHeight)).ToList(),
            };
        });

        Assert.Equal(32, m.TitleHeight);
        Assert.Equal(196, m.Sidebar);
        Assert.Equal(316, m.Inspector);
        Assert.Equal(10, m.Gap);
        Assert.Equal(new Thickness(10), m.LayerPadding);
        Assert.Equal(3, m.Buttons.Count);
        Assert.All(m.Buttons, size => Assert.Equal((34d, 26d), size));
    }

    [Fact]
    public void MaximizeButton_ShowsRestore_WhenWindowIsMaximized()
    {
        var (normal, maximized) = WithWindow(w =>
        {
            var button = (Button)w.FindName("MaximizeButton");
            var before = button.Command;
            w.WindowState = WindowState.Maximized;
            ((FrameworkElement)w.Content).UpdateLayout();
            return (before, button.Command);
        });

        Assert.Same(SystemCommands.MaximizeWindowCommand, normal);
        Assert.Same(SystemCommands.RestoreWindowCommand, maximized);
    }
}
