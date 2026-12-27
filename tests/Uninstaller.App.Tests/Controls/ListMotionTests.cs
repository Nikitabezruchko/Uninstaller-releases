using System.Windows;
using System.Windows.Controls;
using Uninstaller.App.Controls;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Controls;

/// <summary>The motion of list rows must leave no trace once it is over: the rows show themselves, nothing stays on top of them.</summary>
public sealed class ListMotionTests
{
    [Fact]
    public void SlidingHighlight_EndsOnTheSelectedRow() => WpfHost.Run(() =>
    {
        var list = WpfHost.Styled("ListBox.Rows", new ListBox { ItemsSource = new[] { "a", "b", "c" } });
        list.SelectedIndex = 0;

        list.SelectedIndex = 2;

        var row = (ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(2);
        var marker = WpfHost.Part<Border>(list, "Marker");
        Assert.Equal(SystemParameters.ClientAreaAnimation, ListMotion.GetIsSliding(row));
        PumpUntil(() => !ListMotion.GetIsSliding(row));
        Assert.False(ListMotion.GetIsSliding(row));
        Assert.Equal(Visibility.Collapsed, marker.Visibility);
    });

    [Fact]
    public void Collapse_LeavesNothingBehind() => WpfHost.Run(() =>
    {
        var list = WpfHost.Styled("ListBox.Rows", new ListBox { ItemsSource = new[] { "a", "b", "c" } });
        var layer = new Canvas();
        ((Grid)list.Parent).Children.Add(layer);
        list.UpdateLayout();

        ListMotion.Collapse(list, 1, "gone", new DataTemplate(), layer);

        Assert.Equal(SystemParameters.ClientAreaAnimation ? 1 : 0, layer.Children.Count);
        PumpUntil(() => layer.Children.Count == 0);
        Assert.Empty(layer.Children);
    });

    private static void PumpUntil(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < until)
        {
            WpfHost.Pump();
        }
    }
}
