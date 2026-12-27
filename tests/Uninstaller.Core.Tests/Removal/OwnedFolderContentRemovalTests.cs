using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-036-06: the removal re-checks every child (S-06) with the same rule as the search, and the folders above it
/// (safety E-1).</summary>
public sealed class OwnedFolderContentRemovalTests
{
    private const string Folder = App; // %AppData%\Discord, named exactly after the program

    private readonly RemovalFixture _f = new();

    private ForeignInstallIndex Index(int version, params string[] names) => new(_f.Targets, version,
        [.. names.Select((name, i) => new IndexedProgram(new ProgramId("f" + i), name, null, [], [], [], [], NameProfile.Create(name, null, [])))],
        PathTrie.Build([]), []);

    private Finding Found(string folder, EvidenceKind kind, Confidence confidence)
    {
        var path = _f.Normalizer.Normalize(folder, PathInputKind.Literal).Value!;
        var evidence = new Evidence(kind, confidence, _f.Targets.Primary.Program, folder,
            [new(kind == EvidenceKind.NameToken ? EvidenceDataKeys.Tokens : EvidenceDataKeys.Name, "Discord")], coversContents: true);
        return Finding.Create(new Candidate(new FileSystemTarget(path, true), FindingGroup.Files, [evidence]), _f.Targets.Primary, _f.Targets);
    }

    private async Task RunAsync(ForeignInstallIndex searched, ForeignInstallIndex atRemoval, params Finding[] found)
    {
        await _f.Executor().ExecuteAsync(new(_f.Targets, [await ScanAsync(searched, found)]), atRemoval, cancellationToken: Ct);
    }

    private async Task<Finding> ScanAsync(ForeignInstallIndex searched, params Finding[] found)
    {
        var walker = new FolderConsolidator(_f.Fs, _f.Registry, _f.World.System.Environment, _f.Normalizer,
            new RegistryValuePathReader(_f.Normalizer), new Uninstaller.Testing.ListLogger<FolderConsolidator>());
        var input = new ConsolidationInput(_f.Guard, new SafetyContext { Index = searched }, searched, new OwnershipResolver(searched, []),
            new HashSet<FindingTarget>(), 1);
        var scanned = await walker.ConsolidateAsync([.. found], input, Ct);
        return scanned[0];
    }

    private bool Exists(string path) => _f.Fs.GetEntry(path) is not null;

    [Fact]
    public async Task S06_S14_OneWordIsRemoved_TheForeignFolderStays()
    {
        _f.Fs.AddFile(Folder + @"\node.exe").AddFile(Folder + @"\Code Cache\js\index").AddFile(Folder + @"\Pixelvane\a.md");
        var index = Index(1, "Node.js", "Quillon Visual Code", "Pixelvane");

        await RunAsync(index, index, Found(Folder, EvidenceKind.ExactProgramName, Confidence.Medium));

        Assert.False(Exists(Folder + @"\node.exe"));
        Assert.False(Exists(Folder + @"\Code Cache"));
        Assert.True(Exists(Folder + @"\Pixelvane\a.md"));
    }

    [Fact]
    public async Task S06_S14_AProgramInstalledAfterTheSearch_KeepsItsWholeFolder()
    {
        _f.Fs.AddFile(Folder + @"\Zorbix\layout.json").AddFile(Folder + @"\Zorbix\deep\a.bin").AddFile(Folder + @"\own.log")
            .AddFile(Folder + @"\Pixelvane\a.md"); // keeps the plan element-wise

        await RunAsync(Index(1, "Pixelvane"), Index(2, "Pixelvane", "Zorbix"), Found(Folder, EvidenceKind.ExactProgramName, Confidence.Medium));

        Assert.True(Exists(Folder + @"\Zorbix\layout.json"));
        Assert.True(Exists(Folder + @"\Zorbix\deep\a.bin"));
        Assert.False(Exists(Folder + @"\own.log"));
    }

    [Fact] // nothing excluded
    public async Task S06_S14_AFolderWithOneSharedWordsOnly_IsRemoved()
    {
        _f.Fs.AddFile(Folder + @"\node.exe").AddFile(Folder + @"\sub\Local Storage\a");
        var index = Index(1, "Node.js", "Quillon Storage Library");

        await RunAsync(index, index, Found(Folder, EvidenceKind.ExactProgramName, Confidence.Medium));

        Assert.False(Exists(Folder));
    }

    [Theory] // element by element (Medium) and as a whole (High)
    [InlineData(EvidenceKind.ExactProgramName, Confidence.Medium)]
    [InlineData(EvidenceKind.PathInsideInstallRoot, Confidence.High)]
    public async Task S06_S14_AProgramInstalledAfterTheSearch_AFolderWithNothingExcludedKeepsIt(EvidenceKind kind, Confidence confidence)
    {
        _f.Fs.AddFile(Folder + @"\Zorbix\layout.json").AddFile(Folder + @"\own.log");

        await RunAsync(Index(1), Index(2, "Zorbix"), Found(Folder, kind, confidence));

        Assert.True(Exists(Folder + @"\Zorbix\layout.json"));
    }

    [Fact] // a finding is judged by its own evidence, as in the search: the rule is for the contents
    public async Task S06_S14_ANestedFindingItself_IsNotRelaxed()
    {
        const string nested = Folder + @"\Quillon Storage";
        _f.Fs.AddFile(nested + @"\a.bin");
        var index = Index(1, "Quillon Storage Library");
        var top = Found(Folder, EvidenceKind.ExactProgramName, Confidence.Medium)
            .WithChildren([Found(nested, EvidenceKind.UserConfigFolder, Confidence.Low)]);

        await _f.Executor().ExecuteAsync(new(_f.Targets, [Whole(top.Children[0])]), index, cancellationToken: Ct);

        Assert.True(Exists(nested + @"\a.bin"));
    }

    [Fact] // R14-1: the folder above is a finding which was skipped
    public async Task S06_S14_ASkippedFolderAbove_KeepsItsFiles()
    {
        const string nested = Folder + @"\inner";
        _f.Fs.AddFile(nested + @"\a.bin").AddFile(Folder + @"\own.log").AddFile(Folder + @"\Pixelvane\a.md");
        var index = Index(1, "Pixelvane");
        var scanned = await ScanAsync(index, Found(Folder, EvidenceKind.ExactProgramName, Confidence.Medium));
        var other = new ProgramId("f0");
        var reason = SkipReason.PossiblyOwnedBy([new ConflictingProgram(other, "Pixelvane",
            [new Evidence(EvidenceKind.NameToken, Confidence.Low, other, "s", [new(EvidenceDataKeys.Tokens, "inner")])])]);
        var skipped = Found(nested, EvidenceKind.ExactProgramName, Confidence.Medium).WithSkipReason(reason);

        await _f.Executor().ExecuteAsync(new(_f.Targets, [scanned.WithChildren([skipped])]), index, cancellationToken: Ct);

        Assert.True(Exists(nested + @"\a.bin"));
        Assert.False(Exists(Folder + @"\own.log"));
    }

    [Fact] // R14-1: inside a High folder, the elements of a nested Low finding are judged at Low, as in the search
    public async Task S06_S14_ANestedWeakFinding_LowersTheConfidenceOfItsElements()
    {
        const string nested = Folder + @"\inner";
        _f.Fs.AddFile(nested + @"\storage.log").AddFile(nested + @"\Pixelvane\a.md").AddFile(Folder + @"\storage.log")
            .AddFile(Folder + @"\Pixelvane\a.md");
        var scanned = await ScanAsync(Index(1, "Pixelvane"), Found(Folder, EvidenceKind.PathInsideInstallRoot, Confidence.High));
        var weak = Found(nested, EvidenceKind.NameToken, Confidence.Low);

        await _f.Executor().ExecuteAsync(new(_f.Targets, [scanned.WithChildren([weak])]), Index(2, "Pixelvane", "Quillon Storage Library"),
            cancellationToken: Ct);

        Assert.True(Exists(nested + @"\storage.log"));
        Assert.False(Exists(Folder + @"\storage.log")); // High: one word is no conflict there
    }

    [Fact]
    public async Task S06_S14_ANestedOwnFolder_IsJudgedByItsOwnEvidence()
    {
        const string nested = Folder + @"\inner";
        _f.Fs.AddFile(Folder + @"\storage.log").AddFile(nested + @"\storage.log").AddFile(nested + @"\Zorbix\layout.json");
        var top = Found(Folder, EvidenceKind.NameToken, Confidence.Low)
            .WithChildren([Found(nested, EvidenceKind.UserConfigFolder, Confidence.Low)]);

        await RunAsync(Index(1, "Quillon Storage Library"), Index(2, "Quillon Storage Library", "Zorbix"), top);

        Assert.True(Exists(Folder + @"\storage.log")); // the outer folder is not confidently own
        Assert.False(Exists(nested + @"\storage.log"));
        Assert.True(Exists(nested + @"\Zorbix\layout.json"));
    }
}
