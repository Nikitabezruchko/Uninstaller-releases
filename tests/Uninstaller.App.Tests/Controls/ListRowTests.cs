using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-7, AC-8: list rows and virtualization.</summary>
public sealed class ListRowTests
{
    [Fact]
    public void OnlyTheSelectedRow_HasFillAndBorder() => WpfHost.Run(() =>
    {
        var list = CreateList(3);
        list.SelectedIndex = 1;
        WpfHost.Arrange((FrameworkElement)list.Parent);
        var rows = Enumerable.Range(0, 3).Select(i => Container(list, i)).ToList();

        Assert.Equal([false, true, false], rows.Select(r => LooksSelected(r)));
        Assert.All([rows[0], rows[2]], r =>
        {
            var root = WpfHost.Part<Border>(r, "Root");
            Assert.Equal(WpfHost.Argb(Brushes.Transparent), WpfHost.Argb(root.Background));
            Assert.Equal(WpfHost.Argb(Brushes.Transparent), WpfHost.Argb(root.BorderBrush));
        });
        Assert.Equal(new Thickness(12, 10, 12, 10), rows[0].Padding);
        Assert.Equal(new CornerRadius(14), WpfHost.Part<Border>(rows[0], "Root").CornerRadius);
        var gap = rows[1].TranslatePoint(default, list).Y - rows[0].TranslatePoint(new Point(0, rows[0].ActualHeight), list).Y;
        Assert.Equal(4, gap, 3);
    });

    [Fact]
    public void RecycledContainers_DoNotCarrySelectionToOtherItems() => WpfHost.Run(() =>
    {
        var list = CreateList(500);
        var root = (FrameworkElement)list.Parent;
        list.SelectedIndex = 3;
        WpfHost.Arrange(root);

        Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(list));
        Assert.Null(list.ItemContainerGenerator.ContainerFromIndex(400)); // virtualization is really on

        list.ScrollIntoView(list.Items[400]);
        WpfHost.Arrange(root);
        Assert.NotNull(list.ItemContainerGenerator.ContainerFromIndex(400));
        Assert.DoesNotContain(Realized(list), r => LooksSelected(r));

        list.ScrollIntoView(list.Items[0]);
        WpfHost.Arrange(root);
        var selected = Assert.Single(Realized(list), r => LooksSelected(r));
        Assert.Equal(list.Items[3], selected.DataContext);
    });

    private static ListBox CreateList(int count)
    {
        var root = WpfHost.CreateRoot();
        var list = new ListBox
        {
            Style = WpfHost.Style(root, "ListBox.Rows"),
            ItemsSource = Enumerable.Range(0, count).Select(i => $"Item {i}").ToList(),
        };
        root.Children.Add(list);
        WpfHost.Arrange(root);
        return list;
    }

    private static ListBoxItem Container(ListBox list, int index) =>
        Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromIndex(index));

    // Recycled-away containers stay in the panel collapsed; only the visible ones matter.
    private static List<ListBoxItem> Realized(ListBox list) =>
        WpfHost.Descendants<ListBoxItem>(list).Where(i => i.Visibility == Visibility.Visible && i.IsArrangeValid).ToList();

    private static bool LooksSelected(ListBoxItem row)
    {
        var root = WpfHost.Part<Border>(row, "Root");
        return WpfHost.Argb(root.Background) == WpfHost.Argb((Brush)row.FindResource("Brush.Sel"))
            && WpfHost.Argb(root.BorderBrush) == WpfHost.Argb((Brush)row.FindResource("Brush.Edge"));
    }
}
