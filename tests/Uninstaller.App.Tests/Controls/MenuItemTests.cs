using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Uninstaller.App.Controls;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-5, AC-6: the menu item.</summary>
public sealed class MenuItemTests
{
    [Fact]
    public void Item_HasHeightRadiusAndCounterOnlyWhenSet() => WpfHost.Run(() =>
    {
        var item = new RadioButton { Content = "Все" };
        Frost.SetCounter(item, "7");
        WpfHost.Styled("Menu.Item", item);
        var counter = WpfHost.Part<TextBlock>(item, "Counter");

        Assert.Equal(32, item.ActualHeight);
        Assert.Equal(new CornerRadius(10), WpfHost.Part<Border>(item, "Root").CornerRadius);
        Assert.Equal(("7", Visibility.Visible, 12d), (counter.Text, counter.Visibility, counter.FontSize));

        foreach (var empty in new[] { null, string.Empty })
        {
            Frost.SetCounter(item, empty);
            WpfHost.Arrange((FrameworkElement)item.Parent);
            Assert.Equal(Visibility.Collapsed, counter.Visibility);
        }
    });

    [Fact]
    public void Group_ShowsExactlyOneActiveItem() => WpfHost.Run(() =>
    {
        var root = WpfHost.CreateRoot();
        var panel = new StackPanel();
        var items = Enumerable.Range(0, 3)
            .Select(i => new RadioButton { Content = $"Item {i}", GroupName = "menu-test", Style = WpfHost.Style(root, "Menu.Item") })
            .ToList();
        items.ForEach(i => panel.Children.Add(i));
        root.Children.Add(panel);
        items[0].IsChecked = true;
        WpfHost.Arrange(root);

        items[1].IsChecked = true;
        WpfHost.Arrange(root);

        var sel = WpfHost.Argb((Brush)root.FindResource("Brush.Sel"));
        var edge = WpfHost.Argb((Brush)root.FindResource("Brush.Edge"));
        var transparent = WpfHost.Argb(Brushes.Transparent);
        var looks = items.Select(i => WpfHost.Part<Border>(i, "Root"))
            .Select(b => (WpfHost.Argb(b.Background), WpfHost.Argb(b.BorderBrush)));
        Assert.Equal([(transparent, transparent), (sel, edge), (transparent, transparent)], looks);
    });

    [Fact]
    public void LongCaption_IsTrimmedAndCounterIsNot() => WpfHost.Run(() =>
    {
        var item = new RadioButton { Content = new string('W', 100), Width = 196 };
        Frost.SetCounter(item, "123456");
        WpfHost.Styled("Menu.Item", item);
        var counter = WpfHost.Part<TextBlock>(item, "Counter");
        var caption = Assert.Single(WpfHost.Descendants<TextBlock>(item), t => t.Text.StartsWith('W'));

        Assert.Equal(TextTrimming.CharacterEllipsis, caption.TextTrimming);
        var counterRight = counter.TranslatePoint(new Point(counter.ActualWidth, 0), item).X;
        Assert.True(counterRight <= 196 && counter.ActualWidth > 0, $"counter right edge {counterRight}");
        Assert.True(caption.TranslatePoint(new Point(caption.ActualWidth, 0), item).X <= counter.TranslatePoint(default, item).X);
    });
}
