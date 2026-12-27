using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;

namespace Uninstaller.App.Tests.Ui;

/// <summary>
/// One shared STA thread with a dispatcher for all resource and control tests. No Application is created and
/// nothing is shown; elements are laid out with Measure/Arrange inside a Grid carrying the App.xaml dictionaries.
/// </summary>
internal static class WpfHost
{
    private static readonly Lazy<Dispatcher> SharedDispatcher = new(Start);

    public static void Run(Action action) => Run(() =>
    {
        action();
        return true;
    });

    public static T Run<T>(Func<T> function)
    {
        T result = default!;
        ExceptionDispatchInfo? error = null;
        SharedDispatcher.Value.Invoke(() =>
        {
            try
            {
                result = function();
            }
            catch (Exception ex)
            {
                error = ExceptionDispatchInfo.Capture(ex);
            }
        });
        error?.Throw();
        return result;
    }

    /// <summary>Processes everything queued on the host dispatcher. Call from inside <see cref="Run(Action)"/>.</summary>
    public static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }

    /// <summary>Loads one compiled dictionary of the App assembly, e.g. "Themes/Colors.Dark.xaml".</summary>
    public static ResourceDictionary Load(string path) =>
        new() { Source = new Uri($"pack://application:,,,/Uninstaller.App;component/{path}") };

    public static Grid CreateRoot()
    {
        var root = new Grid();
        var dictionaries = root.Resources.MergedDictionaries;
        dictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        dictionaries.Add(new ControlsDictionary());
        dictionaries.Add(Load("Themes/Tokens.Shared.xaml"));
        dictionaries.Add(Load("Themes/Colors.Dark.xaml"));
        dictionaries.Add(Load("Themes/Controls/All.xaml"));
        return root;
    }

    /// <summary>Puts the element into a fresh resource root and lays it out.</summary>
    public static Grid Layout(FrameworkElement element, double width = 400, double height = 300)
    {
        var root = CreateRoot();
        root.Children.Add(element);
        Arrange(root, width, height);
        return root;
    }

    public static void Arrange(FrameworkElement root, double width = 400, double height = 300)
    {
        root.Measure(new Size(width, height));
        root.Arrange(new Rect(0, 0, width, height));
        root.UpdateLayout();
        Pump();
    }

    public static Style Style(FrameworkElement scope, string key) => (Style)scope.FindResource(key);

    /// <summary>Creates an element with a keyed style from the dictionaries and lays it out.</summary>
    public static T Styled<T>(string styleKey, T element, double width = 400, double height = 300)
        where T : FrameworkElement
    {
        var root = CreateRoot();
        element.Style = Style(root, styleKey);
        root.Children.Add(element);
        Arrange(root, width, height);
        return element;
    }

    /// <summary>A named part of the control template, or null when the template has no such part.</summary>
    public static T? FindPart<T>(Control control, string name)
        where T : class => control.Template.FindName(name, control) as T;

    public static T Part<T>(Control control, string name)
        where T : class => FindPart<T>(control, name) ?? throw new InvalidOperationException($"No template part '{name}'.");

    public static IEnumerable<T> Descendants<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in Descendants<T>(child))
            {
                yield return nested;
            }
        }
    }

    /// <summary>ARGB of a solid brush, for comparing brushes that come from different dictionary instances.</summary>
    public static string Argb(Brush? brush) => brush switch
    {
        SolidColorBrush solid => solid.Color.ToString(System.Globalization.CultureInfo.InvariantCulture),
        null => "null",
        _ => brush.GetType().Name,
    };

    private static Dispatcher Start()
    {
        var ready = new TaskCompletionSource<Dispatcher>();
        var thread = new Thread(() =>
        {
            // The static constructor of Application registers the pack: scheme; no instance is needed.
            _ = Application.Current;
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        })
        {
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    }
}
