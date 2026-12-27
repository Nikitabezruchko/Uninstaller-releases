using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Controls;

/// <summary>
/// Short interface motion (docs/ui/DESIGN.md). Visual only; everything is skipped when animations are turned off in Windows.
/// </summary>
/// <remarks>Template parts, all optional: "Glow" — a border whose brush follows the pointer, "Body" — content shifted after the pointer.</remarks>
public static class Motion
{
    private const double GlowRadius = 95;
    private const double ShiftX = 2.5;
    private const double ShiftY = 1.5;
    private static readonly Duration Fast = new(TimeSpan.FromMilliseconds(110));
    private static readonly Duration Appear = new(TimeSpan.FromMilliseconds(140));
    private static readonly IEasingFunction Out = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });
    private static readonly IEasingFunction Spring = Freeze(new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 });

    /// <summary>Turns on the pointer motion of a control; the value is the scale while pressed (0 — off).</summary>
    public static readonly DependencyProperty PressScaleProperty = DependencyProperty.RegisterAttached(
        "PressScale", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnPressScaleChanged));

    /// <summary>The element fades in with a small rise whenever this value changes to another one.</summary>
    public static readonly DependencyProperty AppearKeyProperty = DependencyProperty.RegisterAttached(
        "AppearKey", typeof(object), typeof(Motion), new PropertyMetadata(null, OnAppearKeyChanged));

    /// <summary>Stripes of a progress bar: the element slides right by this many pixels, over and over, while it is visible.</summary>
    public static readonly DependencyProperty MarqueeProperty = DependencyProperty.RegisterAttached(
        "Marquee", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnMarqueeChanged));

    /// <summary>Bind this instead of Value: the bar runs to a bigger value and jumps to a smaller one.</summary>
    public static readonly DependencyProperty SmoothValueProperty = DependencyProperty.RegisterAttached(
        "SmoothValue", typeof(double), typeof(Motion), new PropertyMetadata(0d, OnSmoothValueChanged));

    /// <summary>The element turns in whenever this value changes (the icon of the theme button).</summary>
    public static readonly DependencyProperty TurnKeyProperty = DependencyProperty.RegisterAttached(
        "TurnKey", typeof(object), typeof(Motion), new PropertyMetadata(null, OnTurnKeyChanged));

    /// <summary>The element swells once whenever this value changes (a counter).</summary>
    public static readonly DependencyProperty BumpKeyProperty = DependencyProperty.RegisterAttached(
        "BumpKey", typeof(object), typeof(Motion), new PropertyMetadata(null, OnBumpKeyChanged));

    /// <summary>The element springs in each time it becomes visible.</summary>
    public static readonly DependencyProperty PopProperty = DependencyProperty.RegisterAttached(
        "Pop", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnPopChanged));

    /// <summary>The icon turns round and round while this is true. A button passes it on to the icon of its template.</summary>
    public static readonly DependencyProperty SpinningProperty = DependencyProperty.RegisterAttached(
        "Spinning", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnSpinningChanged));

    public static bool GetSpinning(DependencyObject element) => (bool)Get(element, SpinningProperty);

    public static void SetSpinning(DependencyObject element, bool value) => Set(element, SpinningProperty, value);

    public static double GetMarquee(DependencyObject element) => (double)Get(element, MarqueeProperty);

    public static void SetMarquee(DependencyObject element, double value) => Set(element, MarqueeProperty, value);

    public static double GetSmoothValue(DependencyObject element) => (double)Get(element, SmoothValueProperty);

    public static void SetSmoothValue(DependencyObject element, double value) => Set(element, SmoothValueProperty, value);

    public static object? GetTurnKey(DependencyObject element) => Get(element, TurnKeyProperty);

    public static void SetTurnKey(DependencyObject element, object? value) => Set(element, TurnKeyProperty, value);

    public static object? GetBumpKey(DependencyObject element) => Get(element, BumpKeyProperty);

    public static void SetBumpKey(DependencyObject element, object? value) => Set(element, BumpKeyProperty, value);

    public static bool GetPop(DependencyObject element) => (bool)Get(element, PopProperty)!;

    public static void SetPop(DependencyObject element, bool value) => Set(element, PopProperty, value);

    public static double GetPressScale(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (double)element.GetValue(PressScaleProperty);
    }

    public static void SetPressScale(DependencyObject element, double value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(PressScaleProperty, value);
    }

    public static object? GetAppearKey(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.GetValue(AppearKeyProperty);
    }

    public static void SetAppearKey(DependencyObject element, object? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(AppearKeyProperty, value);
    }

    internal static bool Enabled => SystemParameters.ClientAreaAnimation;

    internal static IEasingFunction Freeze(EasingFunctionBase ease)
    {
        ease.Freeze();
        return ease;
    }

    private static object Get(DependencyObject element, DependencyProperty property)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.GetValue(property);
    }

    private static void Set(DependencyObject element, DependencyProperty property, object? value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(property, value);
    }

    private static void OnSpinningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not SymbolIcon icon)
        {
            return; // the button itself: its template hands the value to the icon
        }

        if (!(bool)e.NewValue || !Enabled)
        {
            icon.RenderTransform = null;
            return;
        }

        var turn = new RotateTransform();
        icon.RenderTransformOrigin = new Point(0.5, 0.5);
        icon.RenderTransform = turn;
        turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }

    private static void OnMarqueeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            element.IsVisibleChanged -= OnMarqueeVisible;
            element.IsVisibleChanged += OnMarqueeVisible;
            RunMarquee(element);
        }
    }

    private static void OnMarqueeVisible(object sender, DependencyPropertyChangedEventArgs e) => RunMarquee((FrameworkElement)sender);

    // Only a visible bar is animated: the stages of a flow stay in the tree while collapsed.
    private static void RunMarquee(FrameworkElement element)
    {
        if (!element.IsVisible || !Enabled)
        {
            element.RenderTransform = null;
            return;
        }

        var move = new TranslateTransform();
        element.RenderTransform = move;
        move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, GetMarquee(element), TimeSpan.FromMilliseconds(500))
        {
            RepeatBehavior = RepeatBehavior.Forever,
        });
    }

    private static void OnSmoothValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RangeBase bar)
        {
            return;
        }

        var from = bar.Value;
        var to = (double)e.NewValue;
        bar.BeginAnimation(RangeBase.ValueProperty, null);
        bar.SetValue(RangeBase.ValueProperty, to); // a local value: what is left when the animation stops
        if (Enabled && bar.IsVisible && to > from)
        {
            bar.BeginAnimation(RangeBase.ValueProperty, new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(350))
            {
                EasingFunction = Out,
                FillBehavior = FillBehavior.Stop,
            });
        }
    }

    private static void OnTurnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement { IsLoaded: true } element && e.OldValue is not null && Enabled)
        {
            var turn = new RotateTransform();
            element.RenderTransformOrigin = new Point(0.5, 0.5);
            element.RenderTransform = turn;
            turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(-90, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = Spring, FillBehavior = FillBehavior.Stop });
        }
    }

    private static void OnBumpKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement { IsLoaded: true } element && e.OldValue is string { Length: > 0 } && !Equals(e.OldValue, e.NewValue) && Enabled)
        {
            Grow(element, 1, 1.45, autoReverse: true);
        }
    }

    private static void OnPopChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is FrameworkElement element)
        {
            element.IsVisibleChanged -= OnPopVisible;
            if ((bool)e.NewValue)
            {
                element.IsVisibleChanged += OnPopVisible;
            }
        }
    }

    private static void OnPopVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if ((bool)e.NewValue && Enabled)
        {
            Grow((FrameworkElement)sender, 0.4, 1, autoReverse: false);
        }
    }

    private static void Grow(FrameworkElement element, double from, double to, bool autoReverse)
    {
        var scale = new ScaleTransform();
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var animation = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(autoReverse ? 120 : 260))
        {
            AutoReverse = autoReverse,
            EasingFunction = autoReverse ? Out : Spring,
            FillBehavior = FillBehavior.Stop,
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private static void OnPressScaleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Control control)
        {
            return;
        }

        // Static handlers: no per-control state and nothing that could keep the control alive.
        control.MouseEnter -= OnEnter;
        control.MouseMove -= OnMove;
        control.MouseLeave -= OnLeave;
        control.PreviewMouseLeftButtonDown -= OnDown;
        control.PreviewMouseLeftButtonUp -= OnUp;
        if ((double)e.NewValue > 0)
        {
            control.MouseEnter += OnEnter;
            control.MouseMove += OnMove;
            control.MouseLeave += OnLeave;
            control.PreviewMouseLeftButtonDown += OnDown;
            control.PreviewMouseLeftButtonUp += OnUp;
        }
    }

    private static void OnEnter(object sender, MouseEventArgs e)
    {
        if (!Enabled || Part<Border>(sender, "Glow") is not { } glow || glow.TryFindResource("Color.Icon") is not Color color)
        {
            return;
        }

        var center = e.GetPosition(glow);
        glow.BorderBrush = new RadialGradientBrush(color, Color.FromArgb(0, color.R, color.G, color.B))
        {
            MappingMode = BrushMappingMode.Absolute,
            RadiusX = GlowRadius,
            RadiusY = GlowRadius,
            Center = center,
            GradientOrigin = center,
        };
        glow.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.8, Fast));
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        if (!Enabled)
        {
            return;
        }

        if (Part<Border>(sender, "Glow") is { BorderBrush: RadialGradientBrush { IsFrozen: false } brush } glow)
        {
            brush.Center = brush.GradientOrigin = e.GetPosition(glow);
        }

        var control = (Control)sender;
        if (Part<FrameworkElement>(sender, "Body") is { } body && control is { ActualWidth: > 0, ActualHeight: > 0 })
        {
            var at = e.GetPosition(control);
            Shift(body, ((at.X / control.ActualWidth) - 0.5) * 2 * ShiftX, ((at.Y / control.ActualHeight) - 0.5) * 2 * ShiftY);
        }
    }

    private static void OnLeave(object sender, MouseEventArgs e)
    {
        Part<Border>(sender, "Glow")?.BeginAnimation(UIElement.OpacityProperty, Enabled ? new DoubleAnimation(0, Fast) : null);
        if (Part<FrameworkElement>(sender, "Body") is { RenderTransform: TranslateTransform } body)
        {
            Shift(body, 0, 0);
        }

        Release((Control)sender);
    }

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        if (Enabled)
        {
            Scale((Control)sender, GetPressScale((Control)sender), Out);
        }
    }

    private static void OnUp(object sender, MouseButtonEventArgs e) => Release((Control)sender);

    private static void Release(Control control)
    {
        if (control.RenderTransform is ScaleTransform)
        {
            Scale(control, 1, Spring);
        }
    }

    private static void Scale(Control control, double to, IEasingFunction ease)
    {
        if (control.RenderTransform is not ScaleTransform { IsFrozen: false } scale)
        {
            control.RenderTransformOrigin = new Point(0.5, 0.5);
            control.RenderTransform = scale = new ScaleTransform(1, 1);
        }

        var animation = new DoubleAnimation(to, Fast) { EasingFunction = ease };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
    }

    private static void Shift(FrameworkElement body, double x, double y)
    {
        if (body.RenderTransform is not TranslateTransform { IsFrozen: false } shift)
        {
            body.RenderTransform = shift = new TranslateTransform();
        }

        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, Fast) { EasingFunction = Out });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, Fast) { EasingFunction = Out });
    }

    private static void OnAppearKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement { IsLoaded: true } element || e.NewValue is null || !Enabled)
        {
            return;
        }

        var rise = new TranslateTransform();
        element.RenderTransform = rise;

        // FillBehavior.Stop: the element ends on its own values, whatever happens to the clock.
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, Appear) { FillBehavior = FillBehavior.Stop });
        rise.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, Appear) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
    }

    private static T? Part<T>(object sender, string name)
        where T : class => sender is Control { Template: { } template } control ? template.FindName(name, control) as T : null;
}
