using System.Windows;
using System.Windows.Threading;

namespace Uninstaller.App.SettingsWindow;

/// <summary>F-062 FR-7: the settings scroll; a message that appears (or is there when the window comes back) is scrolled into view.</summary>
public static class BringIntoViewWhenShown
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(BringIntoViewWhenShown), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(FrameworkElement element) => (bool?)element?.GetValue(IsEnabledProperty) == true;

    public static void SetIsEnabled(FrameworkElement element, bool value) => element?.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || e.NewValue is not true)
        {
            return;
        }

        element.Loaded += (_, _) => Scroll(element);
        element.IsVisibleChanged += (_, _) => Scroll(element);
    }

    // After the layout: a block that has just become visible has no place yet.
    private static void Scroll(FrameworkElement element) => element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
    {
        if (element.IsVisible)
        {
            element.BringIntoView();
        }
    });
}
