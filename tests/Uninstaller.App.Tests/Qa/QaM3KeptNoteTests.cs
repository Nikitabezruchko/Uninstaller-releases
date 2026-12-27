using Uninstaller.App.Tests.Screens.Uninstall;

namespace Uninstaller.App.Tests.Qa;

/// <summary>M-3 QA: P-12 safety-1 O-5 through the real pipeline — an element that cannot be named is reported as "something inside",
/// never as "the whole folder is excluded" (F-082 + F-059).</summary>
public sealed class QaM3KeptNoteTests
{
    [Fact]
    public async Task F059_O5_UnnameableFileInTheDataFolder_NoteSaysSomethingInsideIsKept()
    {
        using var rig = new UninstallRig().DiscordAndSteam();
        rig.Files.AddFile(UninstallRig.DiscordData + @"\tail.", "x");

        var flow = await rig.StartFlowAsync("Discord");
        await rig.UntilAsync(() => flow.IsSelection);

        var row = Assert.Single(flow.Results!.Rows, r => r.NoteTip is not null && r.NoteTip.Contains(UninstallRig.DiscordData, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Часть содержимого будет сохранена", row.Note);
        Assert.Equal($"Внутри {UninstallRig.DiscordData} есть элементы, которые будут сохранены", row.NoteTip, ignoreCase: true);
    }
}
