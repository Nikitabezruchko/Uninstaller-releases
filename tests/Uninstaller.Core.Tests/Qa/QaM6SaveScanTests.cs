using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Tests.Scanning;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-6 QA: P-57 T-3 (stop-word names) and a few F-071 / F-072 / F-070 boundaries through the real scanner and guard. Fakes only (S-17).</summary>
public sealed class QaM6SaveScanTests
{
    private const string Docs = @"C:\Users\alice\Documents";
    private const string Saved = @"C:\Users\alice\Saved Games";
    private const string LocalLow = @"C:\Users\alice\AppData\LocalLow";

    private static GameSaveLeftoverProvider Saves(ScanWorld w) =>
        new(w.Anchors.System.Environment, w.Anchors.System.FileSystem, w.Anchors.Normalizer, new Uninstaller.Testing.ListLogger<GameSaveLeftoverProvider>());

    [Theory]
    [InlineData("Saved")]
    [InlineData("Games")]
    [InlineData("My Games")]
    [InlineData("Save")]
    [InlineData("Saved Games")]
    [InlineData("Documents")]
    public async Task P57_T3_GameNamedLikeALocationOrAStopWord_NoFindings_RootsNeverOffered(string name)
    {
        using var w = new ScanWorld();
        w.Anchors.Add("g", name, publisher: null, traits: ProgramTraits.Game);
        w.Anchors.Files.AddDirectory($@"{Docs}\My Games\Other").AddDirectory($@"{Saved}\Other").AddDirectory($@"{LocalLow}\Other")
            .AddDirectory($@"{Docs}\My Games\{name}").AddDirectory($@"{Saved}\{name}");

        var result = await w.ScanAsync(await w.CaptureAsync("g"), Saves(w));

        var texts = result.Findings.Select(f => ScanWorld.Text(f.Target)).ToList();
        Assert.DoesNotContain(texts, t => t.Equals($@"{Docs}\My Games", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Equals(Saved, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Equals(Docs, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(texts, t => t.Contains("Other", StringComparison.OrdinalIgnoreCase));
        Assert.All(result.Findings, f => Assert.Equal((FindingGroup.Saves, f.Confidence != Confidence.Low), (f.Group, f.IsSelectedByDefault))); // P-100
    }
}
