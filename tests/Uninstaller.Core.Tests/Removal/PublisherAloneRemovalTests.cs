using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-93 item 1: a publisher folder / key ticked by the user goes with its contents (Low, covering, element by element),
/// and only while the publisher is still alone (S-14).</summary>
public sealed class PublisherAloneRemovalTests
{
    private const string Folder = @"C:\Users\u\AppData\Roaming\Leppsoft";
    private const string Publisher = @"Software\Leppsoft";

    private readonly RemovalFixture _f = new();

    public PublisherAloneRemovalTests() => _f.Targets = new RemovalTargets(new ProgramAnchors(new ProgramId("Soundpad"), "Soundpad",
        ProgramTraits.None, [], [], [], [], [], [], NameProfile.Create("Soundpad", "Leppsoft", []), [], []), []);

    private Finding Alone(FindingTarget target) => Finding.Create(new Candidate(target, FindingGroup.Files,
        [new Evidence(EvidenceKind.ExactPublisherName, Confidence.Low, _f.Targets.Primary.Program, "x",
            [new(EvidenceDataKeys.Name, "Leppsoft")], coversContents: true)]), _f.Targets.Primary, _f.Targets);

    private ForeignInstallIndex Index(params IndexedProgram[] foreign) =>
        new(_f.Targets, 1, foreign, PathTrie.Build(foreign), new() { [_f.Targets.Primary] = [] });

    private Task<RemovalSummary> Execute(params Finding[] items) =>
        _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), Index(), cancellationToken: Ct);

    private Task<Finding> FolderAlone()
    {
        _f.Fs.AddFile(Folder + @"\soundlist.spl", [1]).AddFile(Folder + @"\sub\stats.spl", [2]);
        return _f.Scan(Alone(_f.File(Folder, folder: true).Target));
    }

    private Task<Finding> KeyAlone()
    {
        _f.Registry.AddValue(Cu, View, Publisher + @"\UniteFx", "Mode", RegistryValue.DWord(1));
        return _f.Scan(Alone(new RegistryKeyTarget(_f.World.Key(@"HKCU\" + Publisher))));
    }

    [Fact]
    public async Task TickedFolder_IsMovedToQuarantineWithItsContents()
    {
        var summary = await Execute(await FolderAlone());

        Assert.Equal((RemovalStatus.Quarantined, (string?)null), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.Null(_f.Fs.GetEntry(Folder));
    }

    [Fact]
    public async Task TickedKey_IsMovedToQuarantineWithItsContents()
    {
        var summary = await Execute(await KeyAlone());

        Assert.Equal((RemovalStatus.Quarantined, (string?)null), (summary.Items[0].Status, summary.Items[0].ReasonCode));
        Assert.False(_f.Registry.KeyExists(Cu, View, Publisher));
    }

    // S-14: a program of the publisher appeared after the search - with its publisher recorded, or only its folder telling.
    [Theory]
    [InlineData("Leppsoft", @"D:\Apps\Resanance", "S-06")] // the name of the publisher itself is a conflict
    [InlineData(null, @"C:\Program Files\Leppsoft\Resanance", "S-10")]
    public async Task ProgramOfThePublisherInstalledAfterTheSearch_FolderAndKeyStay(string? publisher, string location, string reason)
    {
        var folder = await FolderAlone();
        var key = await KeyAlone();
        var root = _f.Normalizer.Normalize(location, PathInputKind.Literal).Value!;
        var neighbour = new IndexedProgram(new ProgramId("r"), "Resanance", null, [root], [], [], [], NameProfile.Create("Resanance", publisher, []));
        var index = Index(neighbour);
        var before = _f.World.Mutations.All.Count;

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [folder, key]), index, cancellationToken: Ct);

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Skipped, (string?)reason), (i.Status, i.ReasonCode)));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    // S-14: the neighbour is seen only in another place of the publisher than the one being removed.
    [Fact]
    public async Task NeighbourSeenElsewhereAtTheRecheck_FolderAndKeyStay()
    {
        var folder = await FolderAlone();
        var key = await KeyAlone();
        _f.Registry.AddKey(RegistryHive.LocalMachine, View, @"SOFTWARE\Leppsoft\Resanance");
        var root = _f.Normalizer.Normalize(@"D:\Apps\Resanance", PathInputKind.Literal).Value!;
        var neighbour = new IndexedProgram(new ProgramId("r"), "Resanance", null, [root], [], [], [], NameProfile.Create("Resanance", null, []));
        var before = _f.World.Mutations.All.Count;

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [folder, key]), Index(neighbour), cancellationToken: Ct);

        Assert.All(summary.Items, i => Assert.Equal((RemovalStatus.Skipped, (string?)"S-10"), (i.Status, i.ReasonCode)));
        Assert.Equal(before, _f.World.Mutations.All.Count);
    }

    // S1-1 / S-10: a shared folder nested in a covering one is not swept along; what is not the program's stays.
    [Fact]
    public async Task SharedFolderInsideACoveringOne_DoesNotInheritItsCoverage()
    {
        _f.Fs.AddFile(Folder + @"\soundlist.spl", [1]).AddFile(Folder + @"\Stuff\PortableTool\tool.dat", [1]);
        var stuff = _f.File(Folder + @"\Stuff", folder: true).Target;
        var shared = Finding.Create(new Candidate(stuff, FindingGroup.Files,
            [new Evidence(EvidenceKind.PathInsideUnconfirmedRoot, Confidence.Low, _f.Targets.Primary.Program, "x",
                [new(EvidenceDataKeys.Root, Folder + @"\Stuff"), new(EvidenceDataKeys.SharedFolder, "1")])]), _f.Targets.Primary, _f.Targets);
        var holder = await _f.Scan(Alone(_f.File(Folder, folder: true).Target).WithChildren([shared]));

        await Execute(holder);

        Assert.NotNull(_f.Fs.GetEntry(Folder + @"\Stuff\PortableTool\tool.dat"));
        Assert.Null(_f.Fs.GetEntry(Folder + @"\soundlist.spl"));
    }
}
