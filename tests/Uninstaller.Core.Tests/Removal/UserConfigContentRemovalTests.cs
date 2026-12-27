using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-036-04, BUG-036-06 (S-06): inside the program's own .config profile one shared word gives nothing away; the search and
/// the re-check before the removal agree.</summary>
public sealed class UserConfigContentRemovalTests
{
    private static readonly (string Name, string? Publisher)[] Others =
    [
        ("GitHub CLI", "GitHub, Inc."), ("Microsoft Visual Studio Code (User)", "Microsoft Corporation"),
        ("GIGABYTE Storage Library", "GIGABYTE"), ("Microsoft Windows Application Compatibility Fix Database", null),
        ("Microsoft.NET.Workload.Mono.Toolchain.Current.Manifest-10.0.100 (x64)", "Microsoft Corporation"), ("Pixelvane", null),
    ];

    private static readonly string[] Own =
    [
        @"cache\io.github.jackgruber.backup\manifest.json", @"cache\io.github.jackgruber.backup\locales\de_DE.json",
        @"tmp\plugin_io.github.jackgruber.backup.js", "database.sqlite", @"internal\Code Cache\js\index",
        @"internal\Local Storage\leveldb\CURRENT", @"internal\IndexedDB\file__0.indexeddb.leveldb\CURRENT",
        @"internal\IndexedDB\file__0.indexeddb.leveldb\MANIFEST-000001", @"internal\blob_storage\d6e7\data",
        @"cache\io.github.x.clipper\a.js", // "cli" of "GitHub CLI" is a whole word, not a part of another one
        // BUG-036-06: one shared word is not enough anywhere in the profile.
        @"cache\io.github.x.storage\a.dat", @"library\a.dat", @"sub\database.sqlite", @"a\b\Code Cache\a.dat",
        "storage.json", "fix database.txt", "database", "database.storage",
    ];

    // Full names of other programs, and the exact name of a publisher ("GitHub").
    private static readonly string[] Kept =
    [
        @"cache\io.github.x.github-cli\a.dat", @"GitHub\a.dat", @"tools\GitHub CLI\a.dat", "github.json", @"cache\io.github.cli\a.dat",
        @"cache\io.github.x.backup\GitHub\hosts.yml", @"cache\io.github.x.backup\github-cli\hosts.yml",
        @"cache\io.github.x.backup\visual studio code.json", @"cache\io.github.x.backup\github-cli.json", @"Pixelvane\a.dat",
    ];

    private static async Task<(RemovalFixture Fixture, string Folder)> RemoveAsync(EvidenceKind kind, bool othersAtSearch)
    {
        var f = new RemovalFixture();
        var folder = f.World.System.Environment.GetKnownFolder(Core.Abstractions.KnownFolder.UserProfile) + @"\.config\joplin-desktop";
        foreach (var file in Own.Concat(Kept))
        {
            f.Fs.AddFile(folder + @"\" + file);
        }

        IndexedProgram[] others =
        [
            .. Others.Select((o, i) => new IndexedProgram(new ProgramId("o" + i), o.Name, null, [], [], [], [],
                NameProfile.Create(o.Name, o.Publisher, []))),
        ];
        var index = new ForeignInstallIndex(f.Targets, 2, others, PathTrie.Build([]), []);
        // "Pixelvane" alone makes the plan element-wise, so that the removal re-checks every element.
        var searched = othersAtSearch ? index : new ForeignInstallIndex(f.Targets, 1, [others[^1]], PathTrie.Build([]), []);
        var path = f.Normalizer.Normalize(folder, PathInputKind.Literal).Value!;
        var evidence = new Evidence(kind, Confidence.Low, f.Targets.Primary.Program, folder,
            [new(kind == EvidenceKind.NameToken ? EvidenceDataKeys.Tokens : EvidenceDataKeys.Name, "joplin")], coversContents: true);
        var found = Finding.Create(new Candidate(new FileSystemTarget(path, true), FindingGroup.Files, [evidence]), f.Targets.Primary, f.Targets);
        var walker = new FolderConsolidator(f.Fs, f.Registry, f.World.System.Environment, f.Normalizer,
            new RegistryValuePathReader(f.Normalizer), new Uninstaller.Testing.ListLogger<FolderConsolidator>());
        var input = new ConsolidationInput(f.Guard, new SafetyContext { Index = searched }, searched, new OwnershipResolver(searched, []),
            new HashSet<FindingTarget>(), 1);
        var scanned = Assert.Single(await walker.ConsolidateAsync([found], input, Ct));

        await f.Executor().ExecuteAsync(new(f.Targets, [scanned]), index, cancellationToken: Ct);
        return (f, folder);
    }

    [Theory] // the second case: the neighbours appear after the search, only the re-check of the removal sees them (E-1)
    [InlineData(true)]
    [InlineData(false)]
    public async Task S06_S14_TheProfileContents_GoAway_ForeignNamesStay(bool othersAtSearch)
    {
        var (f, folder) = await RemoveAsync(EvidenceKind.UserConfigFolder, othersAtSearch);

        Assert.All(Own, file => Assert.Null(f.Fs.GetEntry(folder + @"\" + file)));
        Assert.All(Kept, item => Assert.NotNull(f.Fs.GetEntry(folder + @"\" + item)));
    }

    [Fact]
    public async Task S06_AFolderNotProvenAsAProfile_HasNoException()
    {
        var (f, folder) = await RemoveAsync(EvidenceKind.NameToken, othersAtSearch: true);

        Assert.All(Own, file => Assert.NotNull(f.Fs.GetEntry(folder + @"\" + file)));
    }
}
