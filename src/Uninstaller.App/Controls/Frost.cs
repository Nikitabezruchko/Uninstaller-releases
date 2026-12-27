using System.Windows;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Controls;

/// <summary>Attached properties read by the Frost control templates.</summary>
public static class Frost
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached(
        "Icon", typeof(SymbolRegular), typeof(Frost), new FrameworkPropertyMetadata(SymbolRegular.Empty));

    /// <summary>Menu item counter; null or empty collapses it.</summary>
    public static readonly DependencyProperty CounterProperty = DependencyProperty.RegisterAttached(
        "Counter", typeof(string), typeof(Frost), new FrameworkPropertyMetadata(null));

    /// <summary>Button outline radius, set by the size-variant styles.</summary>
    public static readonly DependencyProperty CornerRadiusProperty = DependencyProperty.RegisterAttached(
        "CornerRadius", typeof(CornerRadius), typeof(Frost), new FrameworkPropertyMetadata(default(CornerRadius)));

    /// <summary>Mouse over a window button while Windows owns the mouse (Snap Layouts non-client hit test); the style reads it instead of IsMouseOver.</summary>
    public static readonly DependencyProperty IsCaptionHoverProperty = DependencyProperty.RegisterAttached(
        "IsCaptionHover", typeof(bool), typeof(Frost), new FrameworkPropertyMetadata(false));

    public static readonly DependencyProperty IsCaptionPressedProperty = DependencyProperty.RegisterAttached(
        "IsCaptionPressed", typeof(bool), typeof(Frost), new FrameworkPropertyMetadata(false));

    /// <summary>Placeholder color slot 0..7 of an <see cref="IconTile"/>: its base color follows "Color.Tile1".."Color.Tile8" of the theme (F-022 FR-4).</summary>
    public static readonly DependencyProperty TileIndexProperty = DependencyProperty.RegisterAttached(
        "TileIndex", typeof(int), typeof(Frost), new FrameworkPropertyMetadata(-1, OnTileIndexChanged));

    /// <summary>On the root of a list row template: the element asks for the icon of its row while it is shown (F-021 FR-4).</summary>
    public static readonly DependencyProperty IconRequestProperty = DependencyProperty.RegisterAttached(
        "IconRequest", typeof(bool), typeof(Frost), new FrameworkPropertyMetadata(false, OnIconRequestChanged));

    public static SymbolRegular GetIcon(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (SymbolRegular)element.GetValue(IconProperty);
    }

    public static void SetIcon(DependencyObject element, SymbolRegular value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(IconProperty, value);
    }

    public static string? GetCounter(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (string?)element.GetValue(CounterProperty);
    }

    public static void SetCounter(DependencyObject element, string? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(CounterProperty, value);
    }

    public static CornerRadius GetCornerRadius(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (CornerRadius)element.GetValue(CornerRadiusProperty);
    }

    public static void SetCornerRadius(DependencyObject element, CornerRadius value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(CornerRadiusProperty, value);
    }

    public static bool GetIsCaptionHover(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(IsCaptionHoverProperty);
    }

    public static void SetIsCaptionHover(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(IsCaptionHoverProperty, value);
    }

    public static bool GetIsCaptionPressed(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(IsCaptionPressedProperty);
    }

    public static void SetIsCaptionPressed(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(IsCaptionPressedProperty, value);
    }

    public static int GetTileIndex(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (int)element.GetValue(TileIndexProperty);
    }

    public static void SetTileIndex(DependencyObject element, int value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(TileIndexProperty, value);
    }

    public static bool GetIconRequest(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(IconRequestProperty);
    }

    public static void SetIconRequest(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(IconRequestProperty, value);
    }

    private static void OnTileIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is IconTile tile)
        {
            var slot = Math.Clamp((int)e.NewValue, 0, 7) + 1;
            tile.SetResourceReference(IconTile.BaseColorProperty, "Color.Tile" + slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static void OnIconRequestChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            RowIconBinding.Set(element, (bool)e.NewValue);
        }
    }
}
