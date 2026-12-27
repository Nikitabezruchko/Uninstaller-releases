using System.Windows;
using System.Windows.Media;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;

namespace Uninstaller.App.Controls;

/// <summary>
/// Ties the root element of a list row to the icon loader: a request when the element is loaded (or its DataContext — a recycled
/// row container gets another row), a cancellation when it is unloaded or gets another row (F-021 FR-4, AC-10). Visual only.
/// </summary>
internal static class RowIconBinding
{
    private static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached(
        "State", typeof(State), typeof(RowIconBinding), new PropertyMetadata(null));

    public static void Set(FrameworkElement element, bool enabled)
    {
        if (enabled)
        {
            element.Loaded += OnLoaded;
            element.Unloaded += OnUnloaded;
            element.DataContextChanged += OnDataContextChanged;
            if (element.IsLoaded)
            {
                Bind(element);
            }
        }
        else
        {
            element.Loaded -= OnLoaded;
            element.Unloaded -= OnUnloaded;
            element.DataContextChanged -= OnDataContextChanged;
            Unbind(element);
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e) => Bind((FrameworkElement)sender);

    private static void OnUnloaded(object sender, RoutedEventArgs e) => Unbind((FrameworkElement)sender);

    private static void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var element = (FrameworkElement)sender;
        Unbind(element);
        if (element.IsLoaded)
        {
            Bind(element);
        }
    }

    private static void Bind(FrameworkElement element)
    {
        Unbind(element);
        if (element.DataContext is not ProgramRowViewModel row || ProgramIconLoader.Current is not { } loader)
        {
            return;
        }

        var state = new State(element, row, loader);
        element.SetValue(StateProperty, state);
        row.IconSourceChanged += state.OnIconSourceChanged;
        state.Request();
    }

    private static void Unbind(FrameworkElement element)
    {
        if (element.GetValue(StateProperty) is State state)
        {
            state.Row.IconSourceChanged -= state.OnIconSourceChanged;
            state.Loader.Cancel(state.Row);
            element.ClearValue(StateProperty);
        }
    }

    private sealed class State(FrameworkElement element, ProgramRowViewModel row, ProgramIconLoader loader)
    {
        public ProgramRowViewModel Row { get; } = row;

        public ProgramIconLoader Loader { get; } = loader;

        public void Request() => Loader.Request(Row, VisualTreeHelper.GetDpi(element).DpiScaleY);

        public void OnIconSourceChanged(object? sender, EventArgs e) => Loader.Refresh(Row, VisualTreeHelper.GetDpi(element).DpiScaleY);
    }
}
