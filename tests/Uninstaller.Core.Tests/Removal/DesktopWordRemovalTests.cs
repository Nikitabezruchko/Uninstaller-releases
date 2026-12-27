using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-036-03: the re-check before the removal applies the same "desktop" rule of S-06 as the search.</summary>
public sealed class DesktopWordRemovalTests
{
    [Theory]
    [InlineData(EvidenceKind.UserConfigFolder, "Telegram Desktop", true)]
    [InlineData(EvidenceKind.UserConfigFolder, "Discord Desktop", false)]
    [InlineData(EvidenceKind.NameToken, "Telegram Desktop", false)]
    public async Task S06_S14_TheWordDesktop(EvidenceKind kind, string other, bool removed)
    {
        var f = new RemovalFixture();
        var folder = f.World.System.Environment.GetKnownFolder(Core.Abstractions.KnownFolder.UserProfile) + @"\.config\discord-desktop";
        f.Fs.AddFile(folder + @"\settings.json");
        var foreign = new IndexedProgram(new ProgramId("t"), other, null, [], [], [], [], NameProfile.Create(other, null, []));
        var index = new ForeignInstallIndex(f.Targets, 1, [foreign], PathTrie.Build([]), []);
        var path = f.Normalizer.Normalize(folder, PathInputKind.Literal).Value!;
        var evidence = new Evidence(kind, Confidence.Low, f.Targets.Primary.Program, folder,
            [new(kind == EvidenceKind.NameToken ? EvidenceDataKeys.Tokens : EvidenceDataKeys.Name, "discord")], coversContents: true);
        var found = Finding.Create(new Candidate(new FileSystemTarget(path, true), FindingGroup.Files, [evidence]), f.Targets.Primary, f.Targets);

        var walker = new FolderConsolidator(f.Fs, f.Registry, f.World.System.Environment, f.Normalizer,
            new RegistryValuePathReader(f.Normalizer), new Uninstaller.Testing.ListLogger<FolderConsolidator>());
        var input = new ConsolidationInput(f.Guard, new SafetyContext { Index = index }, index, new OwnershipResolver(index, []),
            new HashSet<FindingTarget>(), 1);
        var scanned = Assert.Single(await walker.ConsolidateAsync([found], input, Ct));

        await f.Executor().ExecuteAsync(new(f.Targets, [scanned]), index, cancellationToken: Ct);

        Assert.Equal(removed, f.Fs.GetEntry(folder) is null);
    }

    [Fact] // BUG-036-06, E-1: one word "desktop" gives nothing away inside the own folder; the full name of a neighbour does
    public async Task S06_S14_AFolderOfTheNeighbourInside_StaysWithItsFiles()
    {
        var f = new RemovalFixture();
        var folder = f.World.System.Environment.GetKnownFolder(Core.Abstractions.KnownFolder.UserProfile) + @"\.config\discord-desktop";
        f.Fs.AddFile(folder + @"\settings.json").AddFile(folder + @"\Telegram Desktop\layout.json").AddFile(folder + @"\discord-desktop\a.dat").AddFile(folder + @"\Pixelvane\a.dat");
        var foreign = new IndexedProgram(new ProgramId("t"), "Telegram Desktop", null, [], [], [], [], NameProfile.Create("Telegram Desktop", null, []));
        // "Pixelvane" makes the plan element-wise: only then the removal re-checks each element.
        var library = new IndexedProgram(new ProgramId("q"), "Pixelvane", null, [], [], [], [], NameProfile.Create("Pixelvane", null, []));
        var before = new ForeignInstallIndex(f.Targets, 1, [library], PathTrie.Build([]), []);
        var path = f.Normalizer.Normalize(folder, PathInputKind.Literal).Value!;
        var evidence = new Evidence(EvidenceKind.UserConfigFolder, Confidence.Low, f.Targets.Primary.Program, folder,
            [new(EvidenceDataKeys.Name, "discord-desktop")], coversContents: true);
        var found = Finding.Create(new Candidate(new FileSystemTarget(path, true), FindingGroup.Files, [evidence]), f.Targets.Primary, f.Targets);
        var walker = new FolderConsolidator(f.Fs, f.Registry, f.World.System.Environment, f.Normalizer,
            new RegistryValuePathReader(f.Normalizer), new Uninstaller.Testing.ListLogger<FolderConsolidator>());
        var input = new ConsolidationInput(f.Guard, new SafetyContext { Index = before }, before, new OwnershipResolver(before, []),
            new HashSet<FindingTarget>(), 1);
        var scanned = Assert.Single(await walker.ConsolidateAsync([found], input, Ct));

        // The neighbour appears after the search: only the re-check of the removal can keep its folder.
        var index = new ForeignInstallIndex(f.Targets, 2, [library, foreign], PathTrie.Build([]), []);
        await f.Executor().ExecuteAsync(new(f.Targets, [scanned]), index, cancellationToken: Ct);

        Assert.Null(f.Fs.GetEntry(folder + @"\settings.json"));
        Assert.Null(f.Fs.GetEntry(folder + @"\discord-desktop"));
        Assert.NotNull(f.Fs.GetEntry(folder + @"\Telegram Desktop\layout.json"));
    }
}
