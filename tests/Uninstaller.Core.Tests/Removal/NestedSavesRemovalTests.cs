using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>S-11 (F-071): the executor must really leave a nested Saves folder the user unticked — the quarantine is the only way out (S-12).</summary>
public sealed class NestedSavesRemovalTests
{
    private const string Root = @"D:\Games\GameA";
    private readonly RemovalFixture _f = new();

    public NestedSavesRemovalTests()
    {
        var path = _f.Normalizer.Normalize(Root, PathInputKind.Literal).Value!;
        var anchors = new ProgramAnchors(
            new ProgramId("GameA"), "GameA", ProgramTraits.Game, [new AnchorRoot(path, AnchorRootSource.InstallLocation)], [], [], [], [], [],
            NameProfile.Create(null, null, []), [], []);
        _f.Targets = new RemovalTargets(anchors, []);
        _f.Fs.AddFile(Root + @"\game.exe", "exe").AddFile(Root + @"\data\a.pak", "pak").AddFile(Root + @"\Saves\slot1.sav", "sav");
    }

    private Finding FolderFinding(string path, FindingGroup group, EvidenceKind kind)
    {
        var target = new FileSystemTarget(_f.Normalizer.Normalize(path, PathInputKind.Literal).Value!, IsDirectory: true);
        var evidence = new Evidence(kind, Confidence.High, _f.Targets.Primary.Program, path, [new(EvidenceDataKeys.Root, Root)], coversContents: true);
        return Finding.Create(new Candidate(target, group, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private async Task<(Finding Root, Finding Saves)> ConsolidateAsync()
    {
        var saves = FolderFinding(Root + @"\Saves", FindingGroup.Saves, EvidenceKind.PathInsideInstallRoot);
        var root = FolderFinding(Root, FindingGroup.Files, EvidenceKind.PathInsideInstallRoot).WithChildren([saves]);
        var index = _f.Index;
        var walker = new FolderConsolidator(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer, new RegistryValuePathReader(_f.Normalizer),
            new ListLogger<FolderConsolidator>());
        var input = new ConsolidationInput(_f.Guard, new Core.Safety.SafetyContext { Index = index }, index, new OwnershipResolver(index, []), new HashSet<FindingTarget>(), 1);
        var rebuilt = Assert.Single(await walker.ConsolidateAsync([root], input, TestContext.Current.CancellationToken));
        return (rebuilt, Assert.Single(rebuilt.Children));
    }

    [Fact]
    public async Task R1_RootSelectedSavesNot_SavesStayWhereTheyAre_TheRestIsQuarantined()
    {
        var (root, saves) = await ConsolidateAsync();
        Assert.Equal(ContentMode.ElementWise, root.Contents!.Mode);
        Assert.True(root.IsSelectedByDefault);
        Assert.True(saves.IsSelectedByDefault); // P-100: the user unticks them to keep them (only the root is sent below)

        var summary = await _f.Execute(root);

        Assert.True(_f.Fs.Exists(Root + @"\Saves\slot1.sav"), "the saves were moved with the folder");
        Assert.False(_f.Fs.Exists(Root + @"\game.exe"));
        Assert.False(_f.Fs.Exists(Root + @"\data\a.pak"));
        Assert.True(_f.Fs.Exists(Root)); // it is not empty: the saves stay in it
        Assert.DoesNotContain(summary.Items, i => i.Status == RemovalStatus.Failed);
    }

    [Fact]
    public async Task R1_BothSelected_EverythingIsQuarantinedInTheNormalWay()
    {
        var (root, saves) = await ConsolidateAsync();

        var summary = await _f.Execute(root, saves);

        Assert.False(_f.Fs.Exists(Root + @"\Saves\slot1.sav"));
        Assert.False(_f.Fs.Exists(Root + @"\game.exe"));
        Assert.DoesNotContain(summary.Items, i => i.Status is RemovalStatus.Failed or RemovalStatus.Skipped);
    }
}
