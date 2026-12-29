using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>P-100 S1-2 (S-14): a program installed after the search declares the saves folder - it stays.</summary>
public sealed class UnityClaimRemovalTests
{
    private const string Studio = @"C:\Users\u\AppData\LocalLow\Kelvor Works";
    private const string Saves = Studio + @"\Zorbix Quest";
    private readonly RemovalFixture _f = new();

    private ForeignInstallIndex IndexWithDemo()
    {
        var root = _f.Normalizer.Normalize(@"D:\Red Demo", Core.Paths.PathInputKind.Literal).Value!;
        IndexedProgram demo = new(new Core.Programs.ProgramId("demo"), "Red Demo", null, [root], [], [], [],
            NameProfile.Create("Red Demo", null, []));
        _f.Fs.AddFile(@"D:\Red Demo\Demo_Data\app.info", "Kelvor Works\nZorbix Quest");
        return new(_f.Targets, 2, [demo], PathTrie.Build([demo]), []);
    }

    [Theory]
    [InlineData(Saves, true)]
    [InlineData(Saves + @"\slot.sav", false)]
    [InlineData(Studio, true)]
    public async Task DeclaredSinceTheSearch_Skipped(string path, bool folder)
    {
        _f.Fs.AddFile(Saves + @"\slot.sav", "s");
        var finding = _f.File(path, folder);
        if (folder)
        {
            finding = RemovalFixture.Whole(finding);
        }

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [finding]), IndexWithDemo(), cancellationToken: RemovalFixture.Ct);

        var item = Assert.Single(summary.Items);
        Assert.Equal((RemovalStatus.Skipped, "S-06"), (item.Status, item.ReasonCode));
        Assert.True(_f.Fs.Exists(Saves + @"\slot.sav"));
    }

    [Fact]
    public async Task NotDeclared_Quarantined()
    {
        _f.Fs.AddFile(Saves + @"\slot.sav", "s");

        var summary = await _f.Execute(RemovalFixture.Whole(_f.File(Saves, folder: true)));

        Assert.Equal(RemovalStatus.Quarantined, Assert.Single(summary.Items).Status);
    }

    // S-14: whose folder a new program writes to cannot be read - what was ticked by itself stays, a Low row chosen by hand goes
    [Theory]
    [InlineData(Confidence.High, RemovalStatus.Skipped)]
    [InlineData(Confidence.Medium, RemovalStatus.Skipped)]
    [InlineData(Confidence.Low, RemovalStatus.Quarantined)]
    public async Task DeclarationUnreadableSinceTheSearch(Confidence confidence, RemovalStatus expected)
    {
        _f.Fs.AddFile(Saves + @"\slot.sav", "s");
        var index = IndexWithDemo();
        _f.Fs.DenyAccess(@"D:\Red Demo\Demo_Data\app.info");
        var target = new FileSystemTarget(_f.Normalizer.Normalize(Saves + @"\slot.sav", Core.Paths.PathInputKind.Literal).Value!, IsDirectory: false);
        var evidence = new Evidence(EvidenceKind.PathInsideInstallRoot, confidence,
            _f.Targets.Primary.Program, Saves, [new(EvidenceDataKeys.Root, Saves)], coversContents: true);
        var finding = Finding.Create(new Candidate(target, FindingGroup.Saves, [evidence]), _f.Targets.Primary, _f.Targets);

        var summary = await _f.Executor().ExecuteAsync(new(_f.Targets, [finding]), index, cancellationToken: RemovalFixture.Ct);

        var item = Assert.Single(summary.Items);
        Assert.Equal((expected, expected == RemovalStatus.Skipped ? "S-06" : null), (item.Status, item.ReasonCode));
    }
}
