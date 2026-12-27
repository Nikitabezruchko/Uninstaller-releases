using System.Collections.Immutable;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Contents;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>BUG-036-06 (S-06): inside a folder named exactly after the program ONE shared word does not give a file or a folder away;
/// everything which names another program clearly stays protected.</summary>
public sealed class OwnedFolderContentTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";
    private const string Profile = Roaming + @"\Zorbix";

    private static ScanWorld World()
    {
        var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix");
        world.Anchors.Add("node", "Node.js", publisher: "Node.js Foundation");
        world.Anchors.Add("chrome", "Google Chrome", publisher: "Google LLC");
        world.Anchors.Add("drive", "Google Drive", publisher: "Google LLC");
        world.Anchors.Add("disk", "Quillon Storage Library");
        world.Anchors.Add("code", "Quillon Visual Code");
        world.Anchors.Add("pix", "Pixelvane", publisher: "Acme Works");
        return world;
    }

    private static async Task<List<string>> ExcludedAsync(ScanWorld world, string profile = Profile)
    {
        var finding = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("z")), profile)!;
        return [.. finding.Contents!.Excluded.Select(e => ScanWorld.Text(e.Target)[(profile.Length + 1)..]).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task S06_OneSharedWord_GivesNothingAway()
    {
        using var world = World();
        world.Anchors.Files.AddFile($@"{Profile}\node.exe")
            .AddFile($@"{Profile}\node_modules\a.js")
            .AddFile($@"{Profile}\CachedData\1\chrome\js\index")
            .AddFile($@"{Profile}\Code Cache\js\index")
            .AddFile($@"{Profile}\Local Storage\leveldb\CURRENT")
            .AddFile($@"{Profile}\sub\Notes Storage\a.md")
            .AddFile($@"{Profile}\storage.db");

        Assert.Empty(await ExcludedAsync(world));
    }

    [Fact]
    public async Task S06_AFullNameAnExactNameOrAPublisher_Stays()
    {
        using var world = World();
        world.Anchors.Files.AddFile($@"{Profile}\Node.js\a")
            .AddFile($@"{Profile}\google-chrome.json")
            .AddFile($@"{Profile}\visual code\a") // three words: the first may be missing
            .AddFile($@"{Profile}\Pixelvane\a")
            .AddFile($@"{Profile}\Acme Works\a")
            .AddFile($@"{Profile}\Google\a") // a common publisher: doubtful, stays
            .AddFile($@"{Profile}\own.log");

        Assert.Equal(["Acme Works", "Google", "Node.js", "Pixelvane", "google-chrome.json", "visual code"], await ExcludedAsync(world));
    }

    [Fact]
    public async Task S06_AForeignRootInside_Stays()
    {
        using var world = World();
        world.Anchors.Add("kit", "Kitely", $@"{Profile}\Local Storage\Kitely");
        world.Anchors.Files.AddFile($@"{Profile}\Local Storage\Kitely\k.exe").AddFile($@"{Profile}\Local Storage\own.log");

        Assert.Equal([@"Local Storage\Kitely"], await ExcludedAsync(world));
    }

    [Fact]
    public async Task S06_FolderNotNamedAfterTheProgram_NoRelaxation()
    {
        using var world = World();
        const string other = Roaming + @"\Zorbix Data"; // a token match only: Low
        world.Anchors.Files.AddFile($@"{other}\Local Storage\a.bin");

        Assert.Equal(["Local Storage"], await ExcludedAsync(world, other));
    }

    [Theory]
    [InlineData(EvidenceKind.ExactProgramName, Confidence.Medium, FindingGroup.Files, true)]
    [InlineData(EvidenceKind.UserConfigFolder, Confidence.Low, FindingGroup.Files, true)]
    [InlineData(EvidenceKind.ExactProgramName, Confidence.Low, FindingGroup.Files, false)]
    [InlineData(EvidenceKind.ExactPublisherName, Confidence.Medium, FindingGroup.Files, false)]
    [InlineData(EvidenceKind.ElectronUpdaterCache, Confidence.Medium, FindingGroup.Files, false)]
    [InlineData(EvidenceKind.ExactProgramName, Confidence.Medium, FindingGroup.Saves, false)]
    public void S06_OnlyTheOwnFolder_IsRelaxed(EvidenceKind kind, Confidence confidence, FindingGroup group, bool exempt)
    {
        using var world = World();
        const string folder = @"C:\Users\alice\AppData\Local\Zorbix";
        var disk = new Core.Programs.ProgramId("disk");
        var conflicts = ImmutableArray.Create(new ConflictingProgram(disk, "Quillon Storage Library",
            [new Evidence(EvidenceKind.NameToken, Confidence.Low, disk, "s", [new(EvidenceDataKeys.Tokens, "Storage")])]));
        var target = new RemovalTargets(Core.Anchors.ProgramAnchors.Minimal(new Core.Programs.ProgramId("z")), []);
        var evidence = new Evidence(kind, confidence, target.Primary.Program, folder, [new(EvidenceDataKeys.Name, "Zorbix")], coversContents: true);
        var holder = Finding.Create(new Candidate(world.Anchors.Folder(folder), group, [evidence]), target.Primary, target);

        Assert.Equal(exempt, OwnedFolderContent.Exempts(new FindingLookup([holder]), holder.Owner,
            world.Anchors.Folder(folder + @"\sub\Local Storage"), conflicts));
    }

    [Theory] // R14-1: what takes the relaxation away from an otherwise own folder
    [InlineData("none", true)]
    [InlineData("other-owner", false)]
    [InlineData("skipped", false)]
    [InlineData("shared-folder", false)]
    [InlineData("element-is-a-finding", false)]
    public void S06_AnOwnFolderWhichIsNot_HasNoRelaxation(string variant, bool exempt)
    {
        using var world = World();
        const string folder = @"C:\Users\alice\AppData\Local\Zorbix";
        var disk = new Core.Programs.ProgramId("disk");
        var conflicts = ImmutableArray.Create(new ConflictingProgram(disk, "Quillon Storage Library",
            [new Evidence(EvidenceKind.NameToken, Confidence.Low, disk, "s", [new(EvidenceDataKeys.Tokens, "Storage")])]));
        var target = new RemovalTargets(Core.Anchors.ProgramAnchors.Minimal(new Core.Programs.ProgramId("z")), []);
        var other = new RemovalTargets(Core.Anchors.ProgramAnchors.Minimal(new Core.Programs.ProgramId("z")), []);
        Finding Make(string path)
        {
            List<KeyValuePair<string, string>> data = [new(EvidenceDataKeys.Name, "Zorbix")];
            if (variant == "shared-folder")
            {
                data.Add(new(EvidenceDataKeys.SharedFolder, "true"));
            }

            var evidence = new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, target.Primary.Program, path, data, coversContents: true);
            return Finding.Create(new Candidate(world.Anchors.Folder(path), FindingGroup.Files, [evidence]), target.Primary, target);
        }

        var holder = Make(folder);
        if (variant == "skipped")
        {
            holder = holder.WithSkipReason(SkipReason.PossiblyOwnedBy(conflicts));
        }

        var element = world.Anchors.Folder(folder + @"\Local Storage");
        var lookup = new FindingLookup(variant == "element-is-a-finding" ? [holder, Make(folder + @"\Local Storage")] : [holder]);

        Assert.Equal(exempt, OwnedFolderContent.Exempts(lookup, variant == "other-owner" ? other.Primary : holder.Owner, element, conflicts));
    }

    [Fact]
    public async Task S06_AnotherProgramSharesTheWordOfTheFolder_TheWholeFolderIsSkipped()
    {
        using var world = World();
        world.Anchors.Add("ide", "Zorbix IDE");
        world.Anchors.Files.AddFile($@"{Profile}\Local Storage\a.bin");

        var finding = ScanWorld.At(await world.LeftoversAsync(await world.CaptureAsync("z")), Profile)!;

        Assert.NotNull(finding.SkipReason);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task S13_ALinkInside_IsNeverEntered()
    {
        using var world = World();
        world.Anchors.Files.AddFile(@"C:\Users\alice\Documents\Storage notes.md")
            .AddJunction($@"{Profile}\Local Storage", @"C:\Users\alice\Documents");

        var result = await world.LeftoversAsync(await world.CaptureAsync("z"));

        Assert.DoesNotContain(ScanWorld.All(result), f => ScanWorld.Text(f.Target).Contains("Documents", StringComparison.OrdinalIgnoreCase));
        var finding = ScanWorld.At(result, Profile)!;
        Assert.DoesNotContain(finding.Contents!.Excluded, e => ScanWorld.Text(e.Target).Contains("notes", StringComparison.OrdinalIgnoreCase));
    }
}
