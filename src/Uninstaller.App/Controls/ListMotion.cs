using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Uninstaller.App.Controls;

/// <summary>
/// Motion of list rows (docs/ui/DESIGN.md): the highlight slides to the new selection, rows enter one after another and a removed row folds
/// away. Visual only and virtualization-safe: nothing is added to the items, the panel or the collection.
/// </summary>
/// <remarks>Template parts, all optional: of the list — "MarkerLayer" (a canvas under the rows) with "Marker" in it; of the row — "Slot",
/// the root of the template (the row itself is transformed by <see cref="Motion"/>).</remarks>
public static class ListMotion
{
    private const int MaxStaggered = 16;
    private const double StaggerStep = 14;
    private static readonly Duration SlideTime = new(TimeSpan.FromMilliseconds(160));
    private static readonly Duration EnterTime = new(TimeSpan.FromMilliseconds(140));
    private static readonly Duration FoldTime = new(TimeSpan.FromMilliseconds(220));
    private static readonly IEasingFunction Out = Motion.Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    /// <summary>The highlight of the list slides to the newly selected row.</summary>
    public static readonly DependencyProperty SlideSelectionProperty = DependencyProperty.RegisterAttached(
        "SlideSelection", typeof(bool), typeof(ListMotion), new PropertyMetadata(false, OnSlideSelectionChanged));

    /// <summary>True on the newly selected row while the marker is on its way: the row draws no fill of its own.</summary>
    public static readonly DependencyProperty IsSlidingProperty = DependencyProperty.RegisterAttached(
        "IsSliding", typeof(bool), typeof(ListMotion), new PropertyMetadata(false));

    /// <summary>The rows enter one after another when the list comes on screen.</summary>
    public static readonly DependencyProperty StaggerOnLoadProperty = DependencyProperty.RegisterAttached(
        "StaggerOnLoad", typeof(bool), typeof(ListMotion), new PropertyMetadata(false, OnStaggerOnLoadChanged));

    private static readonly DependencyProperty SlidingRowProperty = DependencyProperty.RegisterAttached(
        "SlidingRow", typeof(ListBoxItem), typeof(ListMotion), new PropertyMetadata(null));

    public static bool GetSlideSelection(DependencyObject element) => (bool)Get(element, SlideSelectionProperty);

    public static void SetSlideSelection(DependencyObject element, bool value) => Set(element, SlideSelectionProperty, value);

    public static bool GetIsSliding(DependencyObject element) => (bool)Get(element, IsSlidingProperty);

    public static void SetIsSliding(DependencyObject element, bool value) => Set(element, IsSlidingProperty, value);

    public static bool GetStaggerOnLoad(DependencyObject element) => (bool)Get(element, StaggerOnLoadProperty);

    public static void SetStaggerOnLoad(DependencyObject element, bool value) => Set(element, StaggerOnLoadProperty, value);

    /// <summary>Fades the visible rows in, top to bottom. Call after layout.</summary>
    public static void Stagger(ListBox list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (!Motion.Enabled)
        {
            return;
        }

        var order = 0;
        foreach (var (row, _) in Realized(list).OrderBy(r => r.Index).Take(MaxStaggered))
        {
            if (Slot(row) is not { } slot)
            {
                continue;
            }

            var delay = TimeSpan.FromMilliseconds(order++ * StaggerStep);
            var rise = new TranslateTransform();
            slot.RenderTransform = rise;
            slot.BeginAnimation(UIElement.OpacityProperty, Delayed(0, 1, delay));
            rise.BeginAnimation(TranslateTransform.YProperty, Delayed(8, 0, delay));
        }
    }

    /// <summary>
    /// Shows that the item which stood at <paramref name="index"/> is gone: its picture fades on <paramref name="layer"/> and the rows below
    /// move up into its place. The item is already out of the list. Call after layout.
    /// </summary>
    public static void Collapse(ListBox list, int index, object item, DataTemplate template, Canvas layer)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(layer);
        if (!Motion.Enabled)
        {
            return;
        }

        var rows = Realized(list).ToList();
        var next = rows.FirstOrDefault(r => r.Index == index).Row;
        var previous = rows.FirstOrDefault(r => r.Index == index - 1).Row;
        var anchor = next ?? previous;
        if (anchor is null || anchor.ActualHeight <= 0)
        {
            return; // the place of the row is not on screen
        }

        var stride = anchor.ActualHeight + anchor.Margin.Top + anchor.Margin.Bottom;
        var origin = anchor.TranslatePoint(default, layer);
        var ghost = new ContentControl
        {
            Content = item,
            ContentTemplate = template,
            Width = anchor.ActualWidth,
            Height = anchor.ActualHeight,
            Padding = anchor.Padding,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Focusable = false,
            IsTabStop = false,
            IsHitTestVisible = false,
        };
        ghost.Template = GhostTemplate();
        Canvas.SetLeft(ghost, origin.X);
        Canvas.SetTop(ghost, next is null ? origin.Y + stride : origin.Y);
        layer.Children.Add(ghost);
        var fade = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(120)));
        fade.Completed += (_, _) => layer.Children.Remove(ghost);
        ghost.BeginAnimation(UIElement.OpacityProperty, fade);

        foreach (var (row, at) in rows)
        {
            if (at >= index && Slot(row) is { } slot)
            {
                var move = new TranslateTransform();
                slot.RenderTransform = move;
                move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(stride, 0, FoldTime) { EasingFunction = Out, FillBehavior = FillBehavior.Stop });
            }
        }
    }

    private static ControlTemplate GhostTemplate()
    {
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.MarginProperty, new TemplateBindingExtension(Control.PaddingProperty));
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        return new ControlTemplate(typeof(ContentControl)) { VisualTree = presenter };
    }

    private static DoubleAnimationUsingKeyFrames Delayed(double from, double to, TimeSpan delay)
    {
        // Key frames hold the start value during the delay; Stop leaves the element on its own value whatever happens to the clock.
        var animation = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        animation.KeyFrames.Add(new DiscreteDoubleKeyFrame(from, KeyTime.FromTimeSpan(delay)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(to, KeyTime.FromTimeSpan(delay + EnterTime.TimeSpan), Out));
        return animation;
    }

    private static IEnumerable<(ListBoxItem Row, int Index)> Realized(ListBox list)
    {
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem { Visibility: Visibility.Visible } row)
            {
                yield return (row, i);
            }
        }
    }

    private static FrameworkElement? Slot(ListBoxItem row) => row.Template?.FindName("Slot", row) as FrameworkElement;

    private static void OnStaggerOnLoadChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ListBox list)
        {
            list.Loaded -= OnListLoaded;
            if ((bool)e.NewValue)
            {
                list.Loaded += OnListLoaded;
            }
        }
    }

    private static void OnListLoaded(object sender, RoutedEventArgs e)
    {
        var list = (ListBox)sender;
        list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Stagger(list));
    }

    private static void OnSlideSelectionChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.SelectionChanged -= OnSelectionChanged;
        list.RemoveHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScrolled);
        if ((bool)e.NewValue)
        {
            list.SelectionChanged += OnSelectionChanged;
            list.AddHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScrolled);
        }
    }

    // A scroll or a new set of rows moves them from under the marker: the slide is dropped and the row shows its own fill.
    private static void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange != 0 || e.ExtentHeightChange != 0)
        {
            Finish((ListBox)sender);
        }
    }

    private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var list = (ListBox)sender;
        if (!ReferenceEquals(e.OriginalSource, list))
        {
            return;
        }

        Finish(list);
        if (!Motion.Enabled || e.RemovedItems.Count != 1 || e.AddedItems.Count != 1
            || list.ItemContainerGenerator.ContainerFromItem(e.RemovedItems[0]) is not ListBoxItem { Visibility: Visibility.Visible, ActualHeight: > 0 } from
            || list.ItemContainerGenerator.ContainerFromItem(e.AddedItems[0]) is not ListBoxItem { Visibility: Visibility.Visible, ActualHeight: > 0 } to
            || list.Template?.FindName("MarkerLayer", list) is not Canvas layer
            || list.Template.FindName("Marker", list) is not Border marker)
        {
            return;
        }

        var start = from.TranslatePoint(default, layer);
        var end = to.TranslatePoint(default, layer);
        var move = new TranslateTransform(end.X, end.Y);
        marker.Width = to.ActualWidth;
        marker.Height = to.ActualHeight;
        marker.RenderTransform = move;
        marker.Visibility = Visibility.Visible;
        SetIsSliding(to, true);
        list.SetValue(SlidingRowProperty, to);

        var slide = new DoubleAnimation(start.Y, end.Y, SlideTime) { EasingFunction = Out, FillBehavior = FillBehavior.Stop };
        slide.Completed += (_, _) =>
        {
            if (ReferenceEquals(marker.RenderTransform, move))
            {
                Finish(list);
            }
        };
        move.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private static void Finish(ListBox list)
    {
        if (list.GetValue(SlidingRowProperty) is not ListBoxItem row)
        {
            return;
        }

        list.ClearValue(SlidingRowProperty);
        row.ClearValue(IsSlidingProperty);
        if (list.Template?.FindName("Marker", list) is Border marker)
        {
            marker.RenderTransform = null;
            marker.Visibility = Visibility.Collapsed;
        }
    }

    private static object Get(DependencyObject element, DependencyProperty property)
    {
        ArgumentNullException.ThrowIfNull(element);
        return element.GetValue(property);
    }

    private static void Set(DependencyObject element, DependencyProperty property, object value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(property, value);
    }
}
