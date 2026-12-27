using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RestoreFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-034 FR-4 on the restore side (F-040) with fakes (S-17): the mark returns BEFORE its source; without it the source stays.</summary>
public sealed class StartupRestoreTests
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRun = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedFolder = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string StartupLnk = @"C:\Users\u\AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup\Discord.lnk";

    [Fact]
    public async Task MarkIsRestoredBeforeItsSource_EvenThoughTheSourceWasRemovedFirst()
    {
        var f = new RestoreFixture();
        var source = f.Reg(RunKey, "Discord");
        var mark = f.Reg(ApprovedRun, "Discord");

        var summary = await f.Restore();

        Assert.Equal([mark.Number, source.Number], summary.Items.Select(i => i.Id.Number));
        Assert.All(summary.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));
    }

    [Fact]
    public async Task ShortcutOfTheStartupFolder_MarkFirst_AndTheShortcutAloneIsRefused()
    {
        var f = new RestoreFixture();
        var lnk = f.File(StartupLnk);
        var mark = f.Reg(ApprovedFolder, "Discord.lnk");

        var both = await f.Restore();

        Assert.Equal([mark.Number, lnk.Number], both.Items.Select(i => i.Id.Number));
        Assert.All(both.Items, i => Assert.Equal(RestoreStatus.Restored, i.Outcome.Status));

        var g = new RestoreFixture();
        var lnkOnly = g.File(StartupLnk);
        g.Reg(ApprovedFolder, "Discord.lnk");

        var alone = await g.Restore(selection: [new RestoreId(lnkOnly.ManifestPath, lnkOnly.Number)]);

        Assert.Equal(new RestoreOutcome(RestoreStatus.Rejected, "MarkNotRestored"), Assert.Single(alone.Items).Outcome);
        Assert.False(g.Fs.Exists(StartupLnk));
    }

    [Fact]
    public async Task RunValueAloneWithItsMarkStillInQuarantine_IsRefused_ButAnUnrelatedValueIsNot()
    {
        var f = new RestoreFixture();
        var source = f.Reg(RunKey, "Discord");
        var other = f.Reg(RunKey, "Other");
        f.Reg(ApprovedRun, "Discord");

        var summary = await f.Restore(selection: [new RestoreId(source.ManifestPath, source.Number), new RestoreId(other.ManifestPath, other.Number)]);

        Assert.Equal("MarkNotRestored", summary.Items.Single(i => i.Id.Number == source.Number).Outcome.Reason);
        Assert.Equal(RestoreStatus.Restored, summary.Items.Single(i => i.Id.Number == other.Number).Outcome.Status);
        Assert.Null(f.Registry.GetValue(Cu, View, RunKey, "Discord"));
    }

    [Fact]
    public async Task MarkCannotBeRestored_TheSourceIsNotActivated()
    {
        var f = new RestoreFixture();
        var source = f.Reg(RunKey, "Discord");
        var mark = f.Reg(ApprovedRun, "Discord");
        var other = f.Reg(RunKey, "Other");
        f.Registry.AddValue(Cu, View, ApprovedRun, "Discord", RegistryValue.String("taken"));

        var summary = await f.Restore();

        Assert.NotEqual(RestoreStatus.Restored, summary.Items.Single(i => i.Id.Number == mark.Number).Outcome.Status);
        Assert.Equal(new RestoreOutcome(RestoreStatus.Rejected, "MarkNotRestored"), summary.Items.Single(i => i.Id.Number == source.Number).Outcome);
        Assert.Equal(RestoreStatus.Restored, summary.Items.Single(i => i.Id.Number == other.Number).Outcome.Status);
        Assert.Null(f.Registry.GetValue(Cu, View, RunKey, "Discord"));
    }

    [Fact]
    public async Task SourceWithItsMarkInADoubtfulState_IsRefused_AndKeepBothNeverRenamesIt()
    {
        var f = new RestoreFixture();
        var source = f.Reg(RunKey, "Discord");
        f.Reg(ApprovedRun, "Discord", partial: true);

        var summary = await f.Restore(selection: [new RestoreId(source.ManifestPath, source.Number)]);

        Assert.Equal("MarkNotRestored", Assert.Single(summary.Items).Outcome.Reason);

        var g = new RestoreFixture();
        g.File(StartupLnk);
        var mark = g.Reg(ApprovedFolder, "Discord.lnk");
        g.Fs.AddFile(StartupLnk, "new");

        var kept = await g.Restore(FileConflictPolicy.KeepBoth);

        Assert.NotEqual(RestoreStatus.Renamed, kept.Items.Single(i => i.Id.Number != mark.Number).Outcome.Status);
        Assert.Equal("new"u8.ToArray(), g.Fs.ReadAllBytes(StartupLnk));
    }
}
