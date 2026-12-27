using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Controls;

/// <summary>Program icon tile: a letter or symbol on a 16% tint of <see cref="BaseColor"/>, or an image.</summary>
public sealed class IconTile : Control
{
    private const byte TintAlpha = 0x29;

    public static readonly DependencyProperty BaseColorProperty = DependencyProperty.Register(
        nameof(BaseColor), typeof(Color), typeof(IconTile),
        new FrameworkPropertyMetadata(default(Color), OnBaseColorChanged));

    public static readonly DependencyProperty LetterProperty = DependencyProperty.Register(
        nameof(Letter), typeof(string), typeof(IconTile), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(
        nameof(Symbol), typeof(SymbolRegular), typeof(IconTile), new FrameworkPropertyMetadata(SymbolRegular.Empty));

    public static readonly DependencyProperty ImageProperty = DependencyProperty.Register(
        nameof(Image), typeof(ImageSource), typeof(IconTile), new FrameworkPropertyMetadata(null));

    private static readonly DependencyPropertyKey TintBrushKey = DependencyProperty.RegisterReadOnly(
        nameof(TintBrush), typeof(Brush), typeof(IconTile), new FrameworkPropertyMetadata(Brushes.Transparent));

    private static readonly DependencyPropertyKey GlyphBrushKey = DependencyProperty.RegisterReadOnly(
        nameof(GlyphBrush), typeof(Brush), typeof(IconTile), new FrameworkPropertyMetadata(Brushes.Transparent));

    public static readonly DependencyProperty TintBrushProperty = TintBrushKey.DependencyProperty;

    public static readonly DependencyProperty GlyphBrushProperty = GlyphBrushKey.DependencyProperty;

    public Color BaseColor
    {
        get => (Color)GetValue(BaseColorProperty);
        set => SetValue(BaseColorProperty, value);
    }

    public string? Letter
    {
        get => (string?)GetValue(LetterProperty);
        set => SetValue(LetterProperty, value);
    }

    public SymbolRegular Symbol
    {
        get => (SymbolRegular)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    public ImageSource? Image
    {
        get => (ImageSource?)GetValue(ImageProperty);
        set => SetValue(ImageProperty, value);
    }

    public Brush TintBrush => (Brush)GetValue(TintBrushProperty);

    public Brush GlyphBrush => (Brush)GetValue(GlyphBrushProperty);

    private static void OnBaseColorChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var color = (Color)e.NewValue;
        d.SetValue(TintBrushKey, Frozen(Color.FromArgb(TintAlpha, color.R, color.G, color.B)));
        d.SetValue(GlyphBrushKey, Frozen(color));
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
