using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>A null or empty text hides its element (an optional line of a row).</summary>
public sealed class NullToCollapsed : IValueConverter
{
    public static NullToCollapsed Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
