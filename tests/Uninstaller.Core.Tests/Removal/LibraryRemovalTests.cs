using Uninstaller.Core.Journal;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>F-069 AC-11: a finding of a game chosen with its launcher is never checked by itself; once the user checks it, it goes to quarantine and the journal names the game.</summary>
public sealed class LibraryRemovalTests
{
    private readonly RemovalFixture _f = new();

    [Fact]
    public async Task AC11_FindingOfTheAdditionalGame_IsNotCheckedByDefault_ThenQuarantinedAndJournaledWithTheGame()
    {
        const string file = App + @"\game.dat";
        _f.Fs.AddFile(file, "data");
        var game = _f.Targets.Additional[0];
        var finding = _f.File(file, owner: game);
        Assert.False(finding.IsSelectedByDefault); // S-11, independent of the confidence
        Assert.Equal(game, finding.Owner);

        var result = await _f.Execute(finding); // the user's explicit choice

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(result.Items).Status);
        Assert.False(_f.Fs.Exists(file));
        var entries = _f.World.Journal.Entries.Where(e => e.Program is not null).ToList();
        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.Equal(game.Anchors.DisplayName, e.Program!.Name)); // every record names the game, none the primary
        Assert.Contains(entries, e => e.Kind == JournalActionKind.RemovalStarted);
        Assert.DoesNotContain(entries, e => e.Program!.Name == _f.Targets.Primary.Anchors.DisplayName);
    }
}
