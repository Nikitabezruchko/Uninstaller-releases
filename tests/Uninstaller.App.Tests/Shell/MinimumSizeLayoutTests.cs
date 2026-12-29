using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NSubstitute;
using Uninstaller.App.Controls;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Screens.Disks;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Inspector;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Screens.Uninstall;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using ListBox = System.Windows.Controls.ListBox;
using ListBoxItem = System.Windows.Controls.ListBoxItem;
using TextBlock = System.Windows.Controls.TextBlock;

namespace Uninstaller.App.Tests.Shell;

/// <summary>Nothing overlaps or is cut off in the smallest window; paths are shown in full; the refresh button turns while busy.</summary>
public sealed class MinimumSizeLayoutTests
{
    private const double MinWidth = 1100;

    public static TheoryData<int, int, bool> SidePanelCases()
    {
        var data = new TheoryData<int, int, bool>();
        foreach (var height in new[] { 640, 720, 800, 1000 })
        {
            foreach (var disks in new[] { 1, 2, 3, 8 })
            {
                data.Add(height, disks, false);
                data.Add(height, disks, true);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SidePanelCases))]
    public async Task SidePanel_DrivesTakeTheFreeRoom_AndScrollOnlyWithoutIt(int height, int diskCount, bool withNew)
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.Ru), likeTheApp: true);
        await rig.LoadAsync(Program("a", withNew));
        Assert.Equal(withNew ? 8 : 7, rig.Categories.Items.Count(i => !i.IsAbsent));
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            using var panel = new SidePanel(rig, Drives(diskCount));
            var state = panel.Arrange(height);

            AssertInPlace(state, height);
            // Scrolls exactly when the cards are taller than the room between the menu and the footer.
            Assert.Equal(state.CardsHeight > state.Room + 0.5, state.DisksScroll > 0);
            Assert.True(state.DisksViewport >= state.FirstCard - 0.5, $"not one whole card: {state.DisksViewport}");
            if (height == 1000 && diskCount <= 3)
            {
                Assert.Equal(0d, state.DisksScroll); // three drives in a taller window: no scroll bar
            }

            if (height == 640 && diskCount == 8)
            {
                Assert.True(state.DisksScroll > 0);
            }
        });
    }

    // The complaint itself: three drives in the window of the default size, with the usual one-line text.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SidePanel_ThreeDrivesInTheDefaultWindow_DoNotScroll(bool withNew)
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.Ru), likeTheApp: true);
        await rig.LoadAsync(Program("a", withNew));
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var drives = Enumerable.Range(0, 3).Select(i => new DiskRow($"{(char)('C' + i)}:", "77%", "54,2 ГБ", "свободно из 232", 0.77)).ToList();
            using var panel = new SidePanel(rig, drives);
            var state = panel.Arrange(720);

            AssertInPlace(state, 720);
            Assert.Equal(0d, state.DisksScroll);
        });
    }

    [Fact]
    public async Task SidePanel_FollowsTheMenuTheDrivesAndTheHeight()
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.Ru), likeTheApp: true);
        await rig.LoadAsync(Program("a", isNew: false));
        WpfApplication.Ensure();
        var drives = new ObservableCollection<DiskRow>(Drives(8));
        var panel = WpfHost.Run(() => new SidePanel(rig, drives));
        try
        {
            var without = WpfHost.Run(() => panel.Arrange(640));

            await RefreshAsync(rig, Program("a", isNew: false), Program("b", isNew: true));
            Assert.Equal(8, rig.Categories.Items.Count(i => !i.IsAbsent));
            var with = WpfHost.Run(() => panel.Arrange(640));
            AssertInPlace(with, 640);
            Assert.True(with.DisksViewport < without.DisksViewport - 20, $"the drives did not give room to the new item: {without.DisksViewport} -> {with.DisksViewport}");

            var taller = WpfHost.Run(() => panel.Arrange(1000));
            Assert.True(taller.DisksViewport > with.DisksViewport + 300);

            await RefreshAsync(rig, Program("a", isNew: false));
            Assert.Equal(7, rig.Categories.Items.Count(i => !i.IsAbsent));
            var back = WpfHost.Run(() => panel.Arrange(640));
            Assert.Equal(without.DisksViewport, back.DisksViewport, 1.0);

            var one = WpfHost.Run(() =>
            {
                while (drives.Count > 1)
                {
                    drives.RemoveAt(1);
                }

                return panel.Arrange(640);
            });
            AssertInPlace(one, 640);
            Assert.Equal(0d, one.DisksScroll);

            var many = WpfHost.Run(() =>
            {
                foreach (var drive in Drives(8).Skip(1))
                {
                    drives.Add(drive);
                }

                return panel.Arrange(640);
            });
            AssertInPlace(many, 640);
            Assert.True(many.DisksScroll > 0);
        }
        finally
        {
            WpfHost.Run(panel.Dispose);
        }
    }

    // The quarantine has no "back" button: the menu must answer a click on the item that is already selected.
    [Fact]
    public async Task CategoryMenu_ReportsAClickOnTheSelectedItemOnly()
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.Ru), likeTheApp: true);
        await rig.LoadAsync(Program("a", isNew: false));
        WpfApplication.Ensure();
        var clicks = 0;
        rig.Categories.Reselected += (_, _) => clicks++;

        WpfHost.Run(() =>
        {
            var view = new CategoriesView { DataContext = rig.Categories };
            WpfHost.Layout(view, 220, 500);
            var items = WpfHost.Descendants<ListBoxItem>(view).ToList();
            void Click(CategoryItem target) => items.Single(i => ReferenceEquals(i.DataContext, target)).RaiseEvent(
                new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent,
                });

            Click(rig.Categories.Items[1]);
            Assert.Equal(0, clicks);
            Click(rig.Categories.Selected);
            Assert.Equal(1, clicks);
        });
    }

    // "New" is what the previous run did not see; a game a launcher only remembers is never new.
    private static ProgramRecord Program(string id, bool isNew)
    {
        var record = ProgramTestData.Record(id, id);
        return isNew ? record : record with { Data = record.Data with { LauncherRole = LauncherRole.Game } };
    }

    private static async Task RefreshAsync(ProgramsRig rig, params ProgramRecord[] records)
    {
        var version = rig.Catalog.Current.Version;
        rig.Registry.Records = records;
        rig.Screen.RefreshCommand.Execute(null);
        await rig.WaitForAsync(() => rig.Catalog.Current.Version > version && rig.Catalog.Current.Sources.Values.All(s => s.State != SourceState.Loading));
        rig.Ui.RunAll();
    }

    // A last line long enough to wrap: the cards at their tallest.
    private static List<DiskRow> Drives(int count) =>
        Enumerable.Range(0, count).Select(i => new DiskRow($"{(char)('C' + i)}:", "100%", "1500,0 ГБ", "свободно из 18630,0", 0.6)).ToList();

    private static void AssertInPlace(SidePanelState state, double height)
    {
        Assert.Equal(0d, state.MenuScroll); // the drives never push a menu item out of sight
        Assert.True(state.MenuBottom <= state.DisksTop + 0.5, $"menu ends at {state.MenuBottom}, drives start at {state.DisksTop}");
        Assert.True(state.DisksBottom <= state.HeldTop - 4, $"the last card touches the held size: {state.DisksBottom} / {state.HeldTop}");
        Assert.True(state.HeldTop < state.ItemBottom && state.ItemBottom <= height, $"held {state.HeldTop}, item ends at {state.ItemBottom}");
    }

    private sealed record SidePanelState(
        double MenuScroll, double MenuBottom, double DisksTop, double DisksBottom, double Room, double CardsHeight,
        double DisksViewport, double DisksScroll, double FirstCard, double HeldTop, double ItemBottom);

    /// <summary>The side panel of the real window with the menu, the drives and the footer. Create, use and dispose on the WPF thread.</summary>
    private sealed class SidePanel : IDisposable
    {
        private readonly MainWindow _window;
        private readonly FrameworkElement _root;
        private readonly CategoriesView _categories;
        private readonly QuarantineNavView _footer;

        public SidePanel(ProgramsRig rig, IReadOnlyList<DiskRow> drives)
        {
            var shell = new ShellViewModel(new NavigationService(), new ImmediateDispatcher(), new DialogHostViewModel())
            {
                // The drives of the window are bound to the footer's view model.
                SidebarFooter = new { Disks = new { Rows = drives } },
            };
            _window = new MainWindow(shell, Substitute.For<IDialogService>());
            _root = (FrameworkElement)_window.Content;
            _root.DataContext = shell;
            _categories = new CategoriesView { DataContext = rig.Categories };
            _footer = new QuarantineNavView { DataContext = new { HeldText = "Held 1.2 GB", Title = "Quarantine", CounterText = "12", IsOpen = false, ExtrasTitle = "Extras", IsExtrasOpen = false, IsAvailable = true } };
            ((ContentControl)_window.FindName("Sidebar")).Content = _categories;
            ((ContentControl)_window.FindName("SidebarFooter")).Content = _footer;
            ((FrameworkElement)_window.FindName("ReportSlot")).Visibility = Visibility.Visible; // F-094: with the place of the report button
        }

        public SidePanelState Arrange(double height)
        {
            for (var pass = 0; pass < 2; pass++)
            {
                WpfHost.Arrange(_root, MinWidth, height);
            }

            double Top(FrameworkElement e) => e.TransformToAncestor(_root).Transform(new Point(0, 0)).Y;
            var menu = WpfHost.Descendants<ScrollViewer>(_categories).First();
            var view = (FrameworkElement)_window.FindName("SidebarDisks");
            var disks = WpfHost.Descendants<ScrollViewer>(view).First();
            var cards = (ItemsControl)disks.Content;
            var bottom = (FrameworkElement)_window.FindName("SidebarBottom");
            var held = WpfHost.Descendants<TextBlock>(_footer).Single(b => b.Text == "Held 1.2 GB");
            var item = WpfHost.Descendants<System.Windows.Controls.RadioButton>(_footer).Last();
            var card = WpfHost.Descendants<Border>(cards.ItemContainerGenerator.ContainerFromIndex(0)).First();

            return new SidePanelState(
                menu.ScrollableHeight,
                Top(menu) + menu.ActualHeight,
                Top(disks),
                Top(disks) + disks.ActualHeight,
                Top(bottom) - (Top(menu) + menu.ActualHeight) - disks.Margin.Bottom,
                disks.ExtentHeight,
                disks.ViewportHeight,
                disks.ScrollableHeight,
                card.ActualHeight,
                Top(held),
                Top(item) + item.ActualHeight);
        }

        public void Dispose() => _window.Close();
    }

    [Theory]
    [InlineData(AppLanguage.Ru, 558)] // the middle column of the smallest window
    [InlineData(AppLanguage.En, 558)]
    [InlineData(AppLanguage.De, 558)]
    [InlineData(AppLanguage.Es, 558)]
    [InlineData(AppLanguage.Fr, 558)]
    [InlineData(AppLanguage.Uk, 558)]
    [InlineData(AppLanguage.Ru, 476)] // narrower still: a screen smaller than the minimum
    public async Task SizeAndDate_StayOnTheRow_HoweverManyBadges(AppLanguage language, double width)
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(language));
        var today = DateOnly.FromDateTime(rig.Time.GetLocalNow().DateTime);
        var record = ProgramTestData.Record("a", "A very long program name Professional Edition", "A publisher with a long name", 1_234_567_890L, today);
        await rig.LoadAsync(record with
        {
            Data = record.Data with { Architecture = ProgramArchitecture.X86, InstallLocation = new RegText(@"C:\nothing", false) },
        });
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, width, 500);

            var row = Assert.Single(WpfHost.Descendants<ListBoxItem>(view));
            var cells = WpfHost.Descendants<TextBlock>(row).Where(t => t.Text == rig.Screen.Rows[0].InstallDateText || t.Text == rig.Screen.Rows[0].SizeText).ToList();
            Assert.Equal(2, cells.Count);
            Assert.All(cells, cell =>
            {
                var right = cell.TransformToAncestor(row).Transform(new Point(cell.ActualWidth, 0)).X;
                Assert.True(right <= row.ActualWidth + 0.5, $"'{cell.Text}' ends at {right} of {row.ActualWidth}");
                Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(cell));
            });
        });
    }

    [Theory]
    [InlineData(false, AppLanguage.Ru)]
    [InlineData(true, AppLanguage.Ru)]
    [InlineData(true, AppLanguage.De)]
    [InlineData(true, AppLanguage.Es)]
    [InlineData(true, AppLanguage.Fr)]
    [InlineData(true, AppLanguage.Uk)]
    public async Task Header_ShowsTheTitleAndTheTotalInFull(bool refreshing, AppLanguage language)
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(language), likeTheApp: true);
        await rig.LoadAsync(ProgramTestData.Record("a", "Alpha", size: 24_000_000_000L));
        rig.Screen.ToggleMultiSelectCommand.Execute(null);
        rig.Screen.IsRefreshing = refreshing;
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            WpfHost.Layout(view, 558, 500);

            var texts = WpfHost.Descendants<TextBlock>(view).Where(t => t.Text == rig.Screen.Title || t.Text == rig.Screen.Summary).ToList();
            Assert.Equal(2, texts.Count);
            Assert.All(texts, t =>
            {
                t.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Assert.True(t.ActualWidth + 0.5 >= t.DesiredSize.Width - t.Margin.Left - t.Margin.Right, $"'{t.Text}' is cut: {t.ActualWidth} of {t.DesiredSize.Width}");
            });
            var search = (FrameworkElement)view.FindName("SearchBox");
            Assert.True(search.ActualWidth >= 60, $"search is {search.ActualWidth}");
            Assert.True(search.TransformToAncestor(view).Transform(new Point(search.ActualWidth, 0)).X <= 558);
        });
    }

    [Fact]
    public async Task ProgramCard_ShowsTheWholeFolder_AndKeepsTheButtons()
    {
        var path = @"C:\" + string.Join('\\', Enumerable.Repeat("a-rather-long-folder-name", 9));
        using var rig = new InspectorRig(ProgramTestData.Localizer(AppLanguage.Ru));
        rig.System.FileSystem.AddDirectory(path);
        await rig.SelectAsync(InspectorRig.Program("Program with a long name that takes three whole lines of the panel", d => d with { InstallLocation = new RegText(path, false) }));
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new InspectorView { DataContext = rig.Vm };
            WpfHost.Layout(view, 316, 588); // the panel of the smallest window

            var folder = WpfHost.Descendants<TextBlock>(view).Single(t => t.Text == rig.Vm.Facts!.FolderText);
            Assert.Equal(path, folder.Text, ignoreCase: true);
            Assert.Equal(TextTrimming.None, folder.TextTrimming);
            Assert.True(folder.ActualHeight > 60, "the path is not wrapped");
            var remove = WpfHost.Descendants<Button>(view).Single(b => Equals(b.Command, rig.Vm.RemoveCommand));
            Assert.True(remove.TransformToAncestor(view).Transform(new Point(0, remove.ActualHeight)).Y <= 588);
        });
    }

    [Fact]
    public void LeftoverPaths_AreShownInFull_OnSeveralLines()
    {
        var path = @"C:\Users\someone\AppData\Local\Programs\Obsidian\resources\app.asar.unpacked\node_modules\obsidian-updater\cache\Obsidian-updater";
        var vm = Findings.Screen([new Findings().Folder(path), new Findings().Folder(@"C:\x\app")]);
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new LeftoverResultsView { DataContext = vm };
            WpfHost.Layout(view, 560, 600);

            var names = WpfHost.Descendants<TextBlock>(view).Where(t => t.DataContext is ResultRow row && t.Text == row.Name).ToList();
            var full = names.Single(t => t.Text.EndsWith("Obsidian-updater", StringComparison.Ordinal));
            var plain = names.Single(t => t.Text.EndsWith(@"x\app", StringComparison.Ordinal));
            Assert.Contains(path, full.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(TextTrimming.None, full.TextTrimming);
            Assert.True(full.ActualHeight > plain.ActualHeight * 1.5, $"not wrapped: {full.ActualHeight} vs {plain.ActualHeight}");
            Assert.True(full.TransformToAncestor(view).Transform(new Point(full.ActualWidth, 0)).X <= 560);

            var list = WpfHost.Descendants<ListBox>(view).First();
            Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
            Assert.Equal(0, WpfHost.Descendants<ScrollViewer>(list).First().ScrollableWidth);
        });
    }

    [Fact]
    public async Task RefreshButton_TurnsWhileTheListIsBeingRead()
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.Ru));
        await rig.LoadAsync(ProgramTestData.Record("a", "Alpha"));
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new ProgramsView { DataContext = rig.Screen };
            var root = WpfHost.Layout(view, 620, 500);
            var button = WpfHost.Descendants<Button>(view).Single(b => Equals(b.Command, rig.Screen.RefreshCommand));
            var icon = WpfHost.Descendants<SymbolIcon>(button).Single();
            Assert.False(Motion.GetSpinning(icon));

            rig.Screen.IsRefreshing = true;
            WpfHost.Arrange(root, 620, 500);
            Assert.True(Motion.GetSpinning(icon));
            Assert.Equal(SystemParameters.ClientAreaAnimation, icon.RenderTransform is RotateTransform);
            Assert.False(button.IsEnabled);
            Assert.Equal(1, button.Opacity); // busy, not faded out

            rig.Screen.IsRefreshing = false;
            WpfHost.Arrange(root, 620, 500);
            Assert.False(Motion.GetSpinning(icon));
            Assert.IsNotType<RotateTransform>(icon.RenderTransform);
        });
    }
}
