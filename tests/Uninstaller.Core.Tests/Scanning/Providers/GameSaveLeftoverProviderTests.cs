using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>F-071 through the scanner (real guard, S-06, F-028 merge) on fakes (S-17).</summary>
public sealed class GameSaveLeftoverProviderTests
{
    private const string Docs = @"C:\Users\alice\Documents";
    private const string Saved = @"C:\Users\alice\Saved Games";
    private const string Local = @"C:\Users\alice\AppData\Local";
    private const string LocalLow = @"C:\Users\alice\AppData\LocalLow";
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";

    private static GameSaveLeftoverProvider Saves(ScanWorld w) =>
        new(w.Anchors.System.Environment, w.Anchors.System.FileSystem, w.Anchors.Normalizer, new Uninstaller.Testing.ListLogger<GameSaveLeftoverProvider>());

    private static void Game(ScanWorld w, string id = "g", string name = "Zorbix Quest", string? publisher = "Bethesda Inc.", ProgramTraits traits = ProgramTraits.Game) =>
        w.Anchors.Add(id, name, publisher: publisher, traits: traits);

    private static Task<ScanResult> Scan(ScanWorld w, RemovalTargets targets, bool files = false) =>
        files ? w.ScanAsync(targets, w.FileProvider, Saves(w)) : w.ScanAsync(targets, Saves(w));

    [Fact]
    public async Task AC01_AC03_ThreeLocations_InSavesGroupSelectedByConfidence_RootsAndOtherGamesAreNotFindings()
    {
        using var w = new ScanWorld();
        Game(w);
        w.Anchors.Files.AddDirectory($@"{Docs}\My Games\ZorbixQuest").AddFile($@"{Docs}\My Games\ZorbixQuest\Saves\a.sav")
            .AddDirectory($@"{Saved}\Zorbix Quest").AddDirectory($@"{LocalLow}\Bethesda\Zorbix Quest")
            .AddDirectory($@"{Docs}\My Games\OtherGame").AddDirectory($@"{Saved}\Another").AddDirectory($@"{LocalLow}\Bethesda\OtherGame");

        var result = await Scan(w, await w.CaptureAsync("g"));

        var texts = result.Findings.Select(f => ScanWorld.Text(f.Target)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        Assert.Equal([$@"{LocalLow}\Bethesda\Zorbix Quest", $@"{Docs}\My Games\ZorbixQuest", $@"{Saved}\Zorbix Quest"], texts);
        Assert.All(result.Findings, f =>
        {
            Assert.Equal(FindingGroup.Saves, f.Group);
            Assert.Equal(f.Confidence != Confidence.Low, f.IsSelectedByDefault);
            Assert.True(f.IsSelectable);
            Assert.Contains(f.Evidence, e => e.Kind == EvidenceKind.SaveGameLocation);
        });
        Assert.Contains(result.Findings, f => f.Confidence == Confidence.Medium); // P-100: ticked, as any other leftover
    }

    [Fact]
    public async Task AC02_NotAGame_NothingProposed()
    {
        using var w = new ScanWorld();
        Game(w, "n", "Notepad Plus", traits: ProgramTraits.None);
        w.Anchors.Files.AddDirectory($@"{Docs}\My Games\Notepad Plus").AddDirectory($@"{LocalLow}\Notepad Plus");

        var result = await Scan(w, await w.CaptureAsync("n"));

        Assert.Empty(result.Findings);
    }

    [Fact]
    public async Task AC04_StudioWithoutGame_NotAFinding_CommonPublisherAtMostLow()
    {
        using var w = new ScanWorld();
        Game(w, "a", "Zorbix Quest", "Bethesda Inc.");
        Game(w, "b", "Frobnitz Saga", "Google LLC");
        w.Anchors.Files.AddDirectory($@"{LocalLow}\Bethesda\OtherGame").AddDirectory($@"{LocalLow}\Google\Frobnitz Saga");

        var first = await Scan(w, await w.CaptureAsync("a"));
        var second = await Scan(w, await w.CaptureAsync("b"));

        Assert.Empty(first.Findings);
        var low = Assert.Single(second.Findings);
        Assert.Equal(Confidence.Low, low.Confidence);
        Assert.False(low.IsSelectedByDefault);
        Assert.DoesNotContain(second.Findings, f => ScanWorld.Text(f.Target).EndsWith(@"\Google", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC05_SaveMarkerInSharedDataFolder_MovesWholeFindingToSaves_WithoutMarkerStaysInFiles()
    {
        using var w = new ScanWorld();
        Game(w);
        w.Anchors.Files.AddFile($@"{Local}\Zorbix Quest\Saved\SaveGames\slot1.sav").AddFile($@"{Roaming}\Zorbix Quest\config.ini");

        var result = await Scan(w, await w.CaptureAsync("g"), files: true);

        var withSaves = ScanWorld.At(result, $@"{Local}\Zorbix Quest");
        Assert.Equal(FindingGroup.Saves, withSaves!.Group);
        Assert.True(withSaves.IsSelectedByDefault); // P-100
        Assert.Equal(Confidence.Medium, withSaves.Confidence);
        Assert.Contains(withSaves.Evidence, e => e.Kind == EvidenceKind.SavesContainer);
        Assert.Single(ScanWorld.All(result), f => ScanWorld.Text(f.Target).Equals($@"{Local}\Zorbix Quest", StringComparison.OrdinalIgnoreCase));
        var plain = ScanWorld.At(result, $@"{Roaming}\Zorbix Quest");
        Assert.Equal(FindingGroup.Files, plain!.Group);
        Assert.True(plain.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC05_SavFileOnSecondLevel_IsAMarker_DeeperIsNot()
    {
        using var w = new ScanWorld();
        Game(w);
        w.Anchors.Files.AddFile($@"{Local}\Zorbix Quest\profile\x.SAV").AddFile($@"{Roaming}\Zorbix Quest\a\b\deep.sav");

        var result = await Scan(w, await w.CaptureAsync("g"));

        Assert.Equal([$@"{Local}\Zorbix Quest"], result.Findings.Select(f => ScanWorld.Text(f.Target)));
    }

    [Fact]
    public async Task AC06_S06_FolderThatFitsAnotherInstalledGame_SkippedNotSelectable()
    {
        using var w = new ScanWorld();
        Game(w, "g", "Zorbix Quest", null);
        Game(w, "r", "Zorbix Quest Remastered", null);
        w.Anchors.Files.AddDirectory($@"{Docs}\My Games\Zorbix Quest Remastered");

        var result = await Scan(w, await w.CaptureAsync("g"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FindingGroup.Skipped, finding.Group);
        Assert.False(finding.IsSelectable);
        Assert.Equal("r", Assert.Single(finding.SkipReason!.Programs).Id.Value);
    }

    [Fact]
    public async Task AC07_S13_JunctionToWindows_TheLinkItselfNothingEntered()
    {
        using var w = new ScanWorld();
        Game(w);
        w.Anchors.Files.AddFile(@"C:\Windows\System32\kernel32.dll").AddJunction($@"{Saved}\Zorbix Quest", @"C:\Windows");
        var listed = new List<string>();
        w.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };

        var result = await Scan(w, await w.CaptureAsync("g"));

        var link = Assert.Single(result.Findings);
        Assert.Equal(0, link.SizeBytes);
        Assert.DoesNotContain(listed, p => p.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC08_RedirectedDocumentsInOneDrive_MarkedOtherPathsNot()
    {
        using var w = new ScanWorld();
        Game(w);
        const string moved = @"C:\Users\alice\OneDrive\Documents";
        w.Anchors.System.Environment.SetKnownFolder(KnownFolder.Documents, moved);
        w.Anchors.Files.AddDirectory($@"{moved}\My Games\Zorbix Quest").AddDirectory($@"{LocalLow}\Zorbix Quest");

        var result = await Scan(w, await w.CaptureAsync("g"));

        var cloud = ScanWorld.At(result, $@"{moved}\My Games\Zorbix Quest");
        Assert.Contains(cloud!.Evidence, e => e.Data.ContainsKey(EvidenceDataKeys.OneDrive));
        var local = ScanWorld.At(result, $@"{LocalLow}\Zorbix Quest");
        Assert.DoesNotContain(local!.Evidence, e => e.Data.ContainsKey(EvidenceDataKeys.OneDrive));
    }

    [Fact]
    public async Task AC09_AdditionalGame_OwnerIsThatGame_NotSelected()
    {
        using var w = new ScanWorld();
        w.Anchors.Add("l", "Launchy Hub", traits: ProgramTraits.Launcher);
        Game(w, "g", "Zorbix Quest");
        w.Anchors.Files.AddDirectory($@"{Docs}\My Games\Zorbix Quest");

        var result = await Scan(w, await w.CaptureAsync("l", "g"));

        var finding = Assert.Single(result.Findings);
        Assert.Equal("g", finding.Owner.Program.Value);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC10_HundredFolders_ReadOnlyAndFast_CancelledTokenStops()
    {
        using var w = new ScanWorld();
        Game(w);
        for (var i = 0; i < 100; i++)
        {
            w.Anchors.Files.AddDirectory($@"{Docs}\My Games\Other{i}").AddDirectory($@"{LocalLow}\Studio{i}");
        }

        var request = await w.RequestAsync(await w.CaptureAsync("g"));
        var context = new ScanContext(request.Targets, request.Targets.All, request.Index, request.Catalog, w.Anchors.Settings.Current);
        var listed = new List<string>();
        w.Anchors.Files.OnOperation = (op, path) =>
        {
            if (op == FakeFileSystemOperation.EnumerateDirectory)
            {
                lock (listed)
                {
                    listed.Add(path);
                }
            }
        };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var found = await Saves(w).ScanAsync(context, TestContext.Current.CancellationToken);
        clock.Stop();

        Assert.Empty(found);
        Assert.All(listed, p => Assert.True(p.StartsWith(Docs + @"\My Games", StringComparison.OrdinalIgnoreCase) || p.StartsWith(Saved, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(LocalLow, StringComparison.OrdinalIgnoreCase) || p.StartsWith(Local, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(Roaming, StringComparison.OrdinalIgnoreCase) || p.StartsWith(@"C:\ProgramData", StringComparison.OrdinalIgnoreCase), p)); // S-02: only the places of FR-2 / FR-5
        Assert.True(clock.ElapsedMilliseconds <= 300, $"took {clock.ElapsedMilliseconds} ms");
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Saves(w).ScanAsync(context, cts.Token));
    }
}
