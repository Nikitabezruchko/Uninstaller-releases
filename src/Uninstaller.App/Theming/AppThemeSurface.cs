using System.Windows;
using System.Windows.Media;
using Uninstaller.App.Services;

namespace Uninstaller.App.Theming;

/// <summary>
/// Replaces the Colors.*.xaml dictionary inside the application resources in place (one change notification; all elements
/// take colors through DynamicResource) and switches the WPF-UI theme (F-015 FR-4).
/// </summary>
public sealed class AppThemeSurface(ResourceDictionary appResources, Color accent) : IThemeSurface
{
    private const string DarkFile = "Colors.Dark.xaml";
    private const string LightFile = "Colors.Light.xaml";
    private readonly Dictionary<bool, ResourceDictionary> _cache = [];

    public void Show(bool light)
    {
        var merged = appResources.MergedDictionaries;
        var index = IndexOfColors(merged);
        if (index < 0)
        {
            throw new InvalidOperationException("The color dictionary is not merged into the application resources.");
        }

        if (!_cache.TryGetValue(light, out var next))
        {
            next = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Uninstaller.App;component/Themes/{(light ? LightFile : DarkFile)}"),
            };
            _cache[light] = next;
        }

        if (!ReferenceEquals(merged[index], next))
        {
            merged[index] = next;
        }

        WpfUiTheme.Apply(light, accent);
    }

    private static int IndexOfColors(IList<ResourceDictionary> merged)
    {
        for (var i = 0; i < merged.Count; i++)
        {
            var source = merged[i].Source?.OriginalString;
            if (source is not null && (source.EndsWith(DarkFile, StringComparison.Ordinal) || source.EndsWith(LightFile, StringComparison.Ordinal)))
            {
                return i;
            }
        }

        return -1;
    }
}
