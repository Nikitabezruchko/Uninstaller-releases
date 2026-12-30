using System.Windows;
using System.Windows.Controls;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Settings;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Uninstall;

/// <summary>P-21: the XAML of the flow loads and shows what the view models say. Laid out off screen, nothing is shown.</summary>
public sealed class UninstallViewTests
{
    private readonly Findings _f = new();

    [Fact]
    public void NarrowResults_KeepTheFullSpaceEstimateAboveTheActions()
    {
        var vm = Findings.Screen([_f.File(@"C:\x\file.exe", size: 189_365_248)]);
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var view = new LeftoverResultsView { DataContext = vm };
            WpfHost.Layout(view, 480, 420);
            var estimate = Assert.Single(WpfHost.Descendants<TextBlock>(view), text => text.Text == vm.FreedLaterText);
            var remove = Assert.Single(WpfHost.Descendants<Button>(view), button => ReferenceEquals(button.Command, vm.RemoveCommand));
            Assert.Equal(TextWrapping.Wrap, estimate.TextWrapping);
            Assert.True(estimate.ActualHeight > 0);
            Assert.True(estimate.TranslatePoint(new Point(0, estimate.ActualHeight), view).Y < remove.TranslatePoint(default, view).Y);
        });
    }

    [Fact]
    public void PathButtonAndPopup_BindToTheCurrentFileRow()
    {
        const string path = @"C:\x\file.exe";
        var copied = new List<string>();
        var localizer = ProgramTestData.Localizer(AppLanguage.Ru);
        var actions = new ResultPathActions(new FakeShellLauncher(), new UiNotices(), localizer, copied.Add);
        var vm = new LeftoverResultsViewModel(Findings.Scan([_f.File(path), _f.Key(@"Software\Foo")]),
            "Discord", id => id.Value, true, localizer, pathActions: actions);
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var view = new LeftoverResultsView { DataContext = vm };
            WpfHost.Layout(view, 620, 700);
            var row = Assert.Single(vm.Rows, r => r.IsFile);
            var button = Assert.Single(WpfHost.Descendants<Button>(view), b => ReferenceEquals(b.Command, actions.OpenLocationCommand));
            Assert.Equal(Visibility.Visible, button.Visibility);
            Assert.True(button.Focusable);
            Assert.Equal(32, button.ActualWidth);
            Assert.Same(row.PathTarget, button.CommandParameter);

            var card = Assert.Single(WpfHost.Descendants<Border>(view), b => b.ContextMenu is not null && ReferenceEquals(b.DataContext, row));
            var menu = card.ContextMenu;
            menu.PlacementTarget = card;
            var copyItem = Assert.IsType<MenuItem>(Assert.Single(menu.Items.Cast<object>()));
            Assert.Same(actions.CopyPathCommand, copyItem.Command);
            Assert.Same(row.PathTarget, copyItem.CommandParameter);
            copyItem.Command.Execute(copyItem.CommandParameter);
            Assert.Equal([path], copied);
        });
    }

    [Fact]
    public void ResultRows_ShowExactlyTheModelChecks_AlsoAfterAToggle()
    {
        var vm = Findings.Screen(
        [
            _f.Folder(@"C:\x\app", children: [_f.File(@"C:\x\app\keep.dat"), _f.File(@"C:\x\app\other.dat")]),
            _f.File(@"C:\x\dll", skip: _f.OwnedBy("Steam")),
        ]);
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var view = new LeftoverResultsView { DataContext = vm };
            var root = WpfHost.Layout(view, 620, 700);
            AssertBoxes(view);

            vm.ToggleCommand.Execute(vm.Rows.Single(r => r.Name.EndsWith("keep.dat", StringComparison.Ordinal)));
            WpfHost.Arrange(root, 620, 700);
            AssertBoxes(view);
        });
    }

    [Fact]
    public async Task FlowViews_AndConfirmationBody_Load()
    {
        using var rig = new UninstallRig().DiscordAndSteam();
        var (dialog, command) = await rig.PressRemoveAsync("Discord");
        Render(() => new ContentControl { Content = dialog.Content }, "Будет запущено");

        UninstallRig.Click(dialog, 1);
        await command;
        var flow = rig.Flow;
        await rig.UntilAsync(() => flow.IsSelection);
        Render(() => new UninstallFlowView { DataContext = flow }, "Найдено остатков");
        Render(() => new UninstallFlowPanelView { DataContext = new UninstallFlowPanel(flow) }, "Поиск остатков");

        // On the UI thread, as a click: the buttons bound above listen to the command.
        WpfHost.Run(() => flow.Results!.RemoveCommand.Execute(null));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!WpfHost.Run(() =>
        {
            rig.Ui.RunAll(); // the events of the removal reach the bound buttons on the same thread
            return flow.IsSummary;
        }))
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), "Timed out waiting for the summary.");
            await Task.Delay(5, UninstallRig.Ct);
        }

        Render(() => new UninstallFlowView { DataContext = flow }, "Discord удалена");
    }

    private static void AssertBoxes(LeftoverResultsView view)
    {
        var boxes = WpfHost.Descendants<CheckBox>(view).Where(b => b.DataContext is ResultRow { IsSkipped: false }).ToList();
        Assert.Equal(3, boxes.Count);
        Assert.All(boxes, b => Assert.Equal(((ResultRow)b.DataContext).IsChecked, b.IsChecked));
        Assert.All(
            WpfHost.Descendants<CheckBox>(view).Where(b => b.DataContext is ResultRow { IsSkipped: true }),
            b => Assert.NotEqual(Visibility.Visible, b.Visibility));
    }

    private static void Render(Func<FrameworkElement> create, string expectedText)
    {
        WpfApplication.Ensure();
        WpfHost.Run(() =>
        {
            var element = create();
            var root = WpfHost.CreateRoot();
            root.Resources.MergedDictionaries.Add(WpfHost.Load("Screens/Uninstall/UninstallTemplates.xaml"));
            root.Children.Add(element);
            WpfHost.Arrange(root, 800, 700);

            Assert.Contains(
                WpfHost.Descendants<TextBlock>(root), t => t.Text.Contains(expectedText, StringComparison.Ordinal));
        });
    }
}
