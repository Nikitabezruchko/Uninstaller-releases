using System.Windows.Controls;
using Uninstaller.App.Screens.Disks;
using Uninstaller.App.Tests.Ui;

namespace Uninstaller.App.Tests.Screens.Disks;

public sealed class DisksViewTests
{
    [Fact]
    public void View_LoadsWithTheAppResources_OneBarPerDrive()
    {
        WpfApplication.Ensure();

        WpfHost.Run(() =>
        {
            var view = new DisksView { DataContext = new { Rows = new[] { new DiskRow("C:", "75%", "25 GB", "free of 100", 0.75), new DiskRow("D:", "50%", "1", "2", 0.5) } } };
            WpfHost.Layout(view, 180, 120);

            Assert.Equal([0.75, 0.5], WpfHost.Descendants<ProgressBar>(view).Select(b => b.Value));
        });
    }
}
