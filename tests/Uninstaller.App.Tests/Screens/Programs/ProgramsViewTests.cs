using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Uninstaller.App.Controls;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using static Uninstaller.App.Tests.Screens.Programs.ProgramTestData;

namespace Uninstaller.App.Tests.Screens.Programs;

/// <summary>F-022 AC-20, AC-22 (XAML), FR-3/FR-4 (row look), FR-13; F-024 FR-9/FR-10 (headers). The view on a real STA thread, data from fakes (S-17).</summary>
[Collection(CultureCollection.Name)]
public sealed class ProgramsViewTests : IDisposable
{
    private readonly CultureScope _culture = new();

    public void Dispose() => _culture.Dispose();

    private static ProgramRecord[] Records(int count) =>
        [.. Enumerable.Range(0, count).Select(i => Record($"id{i:0000}", $"Program {i:0000}", i % 3 == 0 ? null : $"Publisher {i % 7}", size: i * 1024L))];

    private async Task<ProgramsRig> LoadedRig(int count)
    {
        var rig = new ProgramsRig(Localizer(AppLanguage.En));
        await rig.LoadAsync(Records(count));
        return rig;
    }

    [Fact]
    public async Task List_IsVirtualizedWithRecycling_AC20()
    {
        using var rig = await LoadedRig(2000);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 600);

            var realized = WpfHost.Descendants<ListBoxItem>(view.List).Count();
            Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(view.List));
            Assert.True(ScrollViewer.GetCanContentScroll(view.List));
            Assert.Equal(2000, view.List.Items.Count);
            Assert.InRange(realized, 5, 60); // the visible rows plus a margin, never the 2000
        });
    }

    [Fact]
    public async Task Row_ShowsTheNamePublisherSizeAndThePlaceholderColor()
    {
        using var rig = await LoadedRig(4);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 600);
            var items = WpfHost.Descendants<ListBoxItem>(view.List).ToList();
            var second = items.Single(i => ((ProgramRowViewModel)i.DataContext).Name == "Program 0001");
            var texts = WpfHost.Descendants<TextBlock>(second).Select(t => t.Text).ToList();
            var tile = WpfHost.Descendants<IconTile>(second).Single();
            var row = (ProgramRowViewModel)second.DataContext;

            Assert.Contains("Program 0001", texts);
            Assert.Contains("Publisher 1", texts);
            Assert.Contains("1 KB", texts);
            Assert.Equal((Color)second.FindResource("Color.Tile" + (row.TileIndex + 1)), tile.BaseColor);
            Assert.Equal(row.Letter, tile.Letter);
            Assert.Null(tile.Image); // the placeholder until F-021 delivers the icon

            // No publisher: the second line is collapsed and the row keeps its height.
            var noPublisher = items.Single(i => ((ProgramRowViewModel)i.DataContext).Name == "Program 0000");
            Assert.Equal(second.ActualHeight, noPublisher.ActualHeight);
        });
    }

    [Fact]
    public async Task EveryPlaceholderSlot_GetsItsColor_IncludingSlotZero()
    {
        using var rig = await LoadedRig(40);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 2400);
            var tiles = WpfHost.Descendants<IconTile>(view.List).ToList();

            Assert.Contains(tiles, t => ((ProgramRowViewModel)((FrameworkElement)t).DataContext).TileIndex == 0);
            Assert.All(tiles, t =>
            {
                var row = (ProgramRowViewModel)((FrameworkElement)t).DataContext;
                Assert.Equal((Color)t.FindResource("Color.Tile" + (row.TileIndex + 1)), t.BaseColor);
            });
        });
    }

    [Fact]
    public async Task Rows_KeepClearOfTheScrollBar_AndStayUnderTheirColumnLabels()
    {
        using var rig = await LoadedRig(200);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 600);
            var row = WpfHost.Descendants<ListBoxItem>(view.List).First();
            var date = WpfHost.Descendants<TextBlock>(row).Last();
            var header = WpfHost.Descendants<Button>(view).Single(b => b.CommandParameter is SortField.InstallDate);
            double Right(FrameworkElement e) => e.TranslatePoint(new Point(e.ActualWidth, 0), view).X;

            Assert.True(view.ActualWidth - Right(row) >= 12, "the rows end before the scroll bar");
            Assert.Equal(Right(date), Right(header), 1);
        });
    }

    [Fact]
    public async Task TheRefreshButton_RunsTheRefreshCommand_AndHasATip()
    {
        using var rig = await LoadedRig(3);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 600);
            var button = WpfHost.Descendants<Button>(view).Single(b => ReferenceEquals(b.Command, rig.Screen.RefreshCommand));

            Assert.Equal("Refresh the list (F5)", button.ToolTip);
        });
    }

    [Fact]
    public async Task HeaderClick_SortsAndMarksTheActiveColumn()
    {
        using var rig = await LoadedRig(5);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 900, 600);
            var sizeHeader = WpfHost.Descendants<Button>(view).Single(b => b.CommandParameter is SortField.Size);

            sizeHeader.Command.Execute(sizeHeader.CommandParameter);
            WpfHost.Arrange(view, 900, 600);

            Assert.Equal("Program 0004", rig.Screen.Rows[0].Name);
            Assert.True(rig.Screen.IsSortedBySize);
            Assert.Equal(Wpf.Ui.Controls.SymbolRegular.ArrowDown12, rig.Screen.SortSymbol);
        });
    }
}
