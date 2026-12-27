using System.Windows.Controls;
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

            var nav = new QuarantineNavView { DataContext = new { Title = "Quarantine", CounterText = "400", IsOpen = false } };
            WpfHost.Layout(nav, 180, 40);

            Assert.Equal(400, list.Items.Count);
            Assert.InRange(realized, 3, 60); // the visible rows plus a margin, never the 400
            Assert.Equal(2, items);
        });
    }
}
