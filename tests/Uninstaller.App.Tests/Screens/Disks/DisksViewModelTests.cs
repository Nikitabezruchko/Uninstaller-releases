using NSubstitute;
using Uninstaller.App.Screens.Disks;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Localization;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Screens.Disks;

public sealed class DisksViewModelTests
{
    [Fact]
    public async Task Rows_ShowFreeTotalAndUsedShare()
    {
        var disks = Substitute.For<IDiskSpace>();
        disks.Read().Returns([new DiskSpace("C:", 100L << 30, 25L << 30)]);
        var posted = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = Substitute.For<IUiDispatcher>();
        ui.When(u => u.Post(Arg.Any<Action>())).Do(c => posted.TrySetResult(c.Arg<Action>()));
        using var culture = new CultureScope();
        using var vm = new DisksViewModel(disks, TimeProvider.System, ui, ProgramTestData.Localizer(AppLanguage.En));

        (await posted.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken))();

        var row = Assert.Single(vm.Rows);
        Assert.Equal(("C:", 0.75), (row.Name, row.Used));
        Assert.Contains("25", row.Free);
        Assert.Contains("100", row.OfTotal);
        Assert.Equal("75%", row.Percent);
    }
}
