using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Uninstaller.App.Screens.Quarantine;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Quarantine;
using static Uninstaller.App.Tests.Screens.Quarantine.QuarantineRig;

namespace Uninstaller.App.Tests.Screens.Quarantine;

/// <summary>F-043 FR-11: the three views load on a real STA thread (every resource and converter resolves) and the list is virtualized.</summary>
[Collection(CultureCollection.Name)]
public sealed class QuarantineViewTests : IDisposable
{
    private readonly CultureScope _culture = new();
    private readonly QuarantineRig _rig = new();

    public void Dispose() => _culture.Dispose();

    [Fact]
    public async Task Views_Load_ListIsVirtualized_ItemsAndActionsShown()
    {
        var started = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 400; i++)
        {
            var op = Guid.NewGuid();
            _rig.Records.Add(Record(op, "P" + i, started.AddMinutes(-i), QuarantineRecordFlags.None,
                Item(op, 1, QuarantineItemKind.File, @"C:\A\a.txt"), Item(op, 2, QuarantineItemKind.RegistryKey, @"HKCU\Software\A")));
        }

        var restored = Guid.NewGuid();
        _rig.Records.Add(Record(restored, "Back", started.AddDays(1), QuarantineRecordFlags.None,
            Item(restored, 1, QuarantineItemKind.File, @"C:\B\a.txt", QuarantineItemState.Restored)));

        await _rig.Vm.LoadAsync();
        _rig.Vm.SelectedRow = _rig.Vm.Rows[0];
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var screen = new QuarantineView { DataContext = _rig.Vm };
            WpfHost.Layout(screen, 900, 600);
            var list = WpfHost.Descendants<ListBox>(screen).First();
            var realized = WpfHost.Descendants<ListBoxItem>(list).Count();

            var inspector = new QuarantineInspectorView { DataContext = new QuarantineInspectorViewModel(_rig.Vm) };
            WpfHost.Layout(inspector, 316, 700);
            var items = WpfHost.Descendants<CheckBox>(inspector).Count();
            var metrics = Assert.Single(WpfHost.Descendants<UniformGrid>(inspector),
                grid => grid.Children.Count > 1 && grid.Children[0] is ContentPresenter);
            Assert.Equal(_rig.Vm.Metrics.Count, metrics.Children.Count);
            Assert.Equal(2, metrics.Columns);
            Assert.Equal(metrics.Children[0].RenderSize.Width, metrics.Children[1].RenderSize.Width, 1);

            var nav = new QuarantineNavView { DataContext = new { Title = "Quarantine", CounterText = "400", IsOpen = false } };
            WpfHost.Layout(nav, 180, 40);

            Assert.Equal(403, list.Items.Count); // the records of both blocks and their headings
            Assert.Single(WpfHost.Descendants<ListBoxItem>(list), i => !i.IsEnabled); // P-94: the heading cannot be selected
            Assert.InRange(realized, 3, 60); // the visible rows plus a margin, never the 400
            Assert.Equal(2, items);

            // P-94: the lower block - its heading at the end of the list, its own buttons in the inspector.
            _rig.Vm.SelectedRow = _rig.Vm.Rows.Single(r => r.IsRestored);
            list.ScrollIntoView(_rig.Vm.SelectedRow);
            screen.UpdateLayout();
            Assert.Single(WpfHost.Descendants<ListBoxItem>(list), i => i.DataContext is QuarantineRestoredHeading);
            inspector.UpdateLayout();
            var shown = WpfHost.Descendants<Button>(inspector).Where(b => b.IsVisible || b.Visibility == System.Windows.Visibility.Visible)
                .Select(System.Windows.Automation.AutomationProperties.GetAutomationId).ToList();
            Assert.Contains("QuarantineRequarantine", shown);
            Assert.DoesNotContain("QuarantineRestore", shown);
        });
    }
}
