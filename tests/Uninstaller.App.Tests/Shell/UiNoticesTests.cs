using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Shell;
using Uninstaller.App.Tests.Screens.Programs;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;

namespace Uninstaller.App.Tests.Shell;

public sealed class UiNoticesTests
{
    [Fact]
    public void RemovedProgram_IsTakenOnce()
    {
        var notices = new UiNotices();
        notices.AnnounceRemoved(new ProgramId("a"));

        Assert.True(notices.TakeRemoved(new ProgramId("a")));
        Assert.False(notices.TakeRemoved(new ProgramId("a")));
    }

    [Fact]
    public void SameMessageAgain_IsANewOne()
    {
        var notices = new UiNotices();
        var changes = 0;
        notices.Show("done");
        notices.PropertyChanged += (_, _) => changes++;

        notices.Show("done");

        Assert.Equal(2, changes);
        notices.DismissCommand.Execute(null);
        Assert.Null(notices.Toast);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Departures_OnlyForRowsAnnouncedAsRemoved(bool announced)
    {
        using var rig = new ProgramsRig(ProgramTestData.Localizer(AppLanguage.En));
        var alpha = ProgramTestData.Record("a", "Alpha");
        var beta = ProgramTestData.Record("b", "Beta");
        await rig.LoadAsync(alpha, beta);
        rig.Screen.Start();
        rig.Ui.RunAll();
        var gone = rig.Screen.Rows[1];
        if (announced)
        {
            rig.Notices.AnnounceRemoved(gone.Id);
        }

        rig.Registry.Records = [alpha];
        await rig.Catalog.LoadAsync(TestContext.Current.CancellationToken);
        rig.Ui.RunAll();

        var departures = rig.Screen.TakeDepartures();

        Assert.Equal(announced ? [(gone, 1)] : new (ProgramRowViewModel, int)[0], departures);
        Assert.Empty(rig.Screen.TakeDepartures());
    }
}
