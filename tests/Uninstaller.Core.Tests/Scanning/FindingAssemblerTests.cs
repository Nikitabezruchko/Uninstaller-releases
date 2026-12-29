using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-028 FR-7..FR-10, FR-15 end to end through the scanner: merge, nesting, attribution (+ P-04 safety O-1), selection, order.</summary>
public sealed class FindingAssemblerTests
{
    private const string Launcher = @"C:\Program Files (x86)\Steam";
    private const string Game = @"C:\Program Files (x86)\Steam\steamapps\common\Game X";

    [Fact]
    public async Task AC09_SameFolderInAnotherCaseWithTrailingSlash_OneFindingTwoEvidenceHigh()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        var a = new TestProvider("a", world.File(@"C:\Users\alice\AppData\Roaming\Foo", "foo", Confidence.Medium, isDirectory: true));
        var b = new TestProvider("b", world.File(@"C:\USERS\alice\appdata\roaming\FOO\", "foo", Confidence.High, isDirectory: true));

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), a, b);

        var finding = Assert.Single(result.Findings);
        Assert.Equal(2, finding.Evidence.Count);
        Assert.Equal(Confidence.High, finding.Confidence);
    }

    [Fact]
    public async Task AC10_FileInsideAFoundFolder_ChildOfTheFolder()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo", @"C:\Program Files\Foo");
        var provider = new TestProvider(
            "a",
            world.File(@"C:\Program Files\Foo\bin\foo.dll", "foo"),
            world.File(@"C:\Program Files\Foo", "foo", isDirectory: true));

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), provider);

        var folder = Assert.Single(result.Findings);
        Assert.True(((FileSystemTarget)folder.Target).IsDirectory);
        var child = Assert.Single(folder.Children);
        Assert.Equal(@"C:\Program Files\Foo\bin\foo.dll", ((FileSystemTarget)child.Target).Path.Value);
        Assert.Single(child.Evidence);
        Assert.Equal(new ScanSummary(2, 0, 0), result.Summary);
    }

    [Fact]
    public async Task AC11_LauncherAndAdditionalGame_GameFileOwnedByTheGameUnselectedNotNested()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Launcher);
        world.Anchors.Add("gamex", "Game X", Game);
        var targets = await world.CaptureAsync("steam", "gamex");
        var provider = new TestProvider("a", world.File($@"{Launcher}\steam.exe", "steam"), world.File($@"{Game}\game.exe", "steam"));

        var result = await world.ScanAsync(targets, provider);

        Assert.Equal(2, result.Findings.Length);
        var steam = result.Findings[0];
        var game = result.Findings[1];
        Assert.Same(targets.Primary, steam.Owner);
        Assert.True(steam.IsSelectedByDefault);
        Assert.Same(targets.Additional[0], game.Owner); // O-1: the game folder inside the launcher belongs to the game
        Assert.False(game.IsSelectedByDefault);
        Assert.Empty(steam.Children);
    }

    [Fact]
    public async Task O1_FileInThePrimaryRootWithEvidenceOnlyOfTheAdditional_OwnedByTheAdditional()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Launcher);
        world.Anchors.Add("gamex", "Game X", Game);
        var targets = await world.CaptureAsync("steam", "gamex");

        var result = await world.ScanAsync(targets, new TestProvider("a", world.File($@"{Launcher}\config\gamex.cfg", "gamex", Confidence.Medium)));

        var finding = Assert.Single(result.Findings);
        Assert.Same(targets.Additional[0], finding.Owner);
        Assert.False(finding.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC12_KeyWithEvidenceOfBothTargets_TieGoesToTheAdditionalStrongerToThePrimary()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("a", "Alpha");
        world.Anchors.Add("b", "Bravo");
        var targets = await world.CaptureAsync("a", "b");
        var key = new RegistryKeyTarget(TestPaths.Key(@"HKCU\Software\Shared"));
        Candidate Key(Confidence fromB) =>
            new(key, FindingGroup.Registry, [ScanWorld.Evidence("a", Confidence.Medium), ScanWorld.Evidence("b", fromB)]);

        var tie = Assert.Single((await world.ScanAsync(targets, new TestProvider("r", Key(Confidence.Medium)))).Findings);
        var weaker = Assert.Single((await world.ScanAsync(targets, new TestProvider("r", Key(Confidence.Low)))).Findings);

        Assert.Same(targets.Additional[0], tie.Owner);
        Assert.False(tie.IsSelectedByDefault);
        Assert.Same(targets.Primary, weaker.Owner);
        Assert.True(weaker.IsSelectedByDefault);
    }

    [Fact]
    public async Task AC13_DefaultSelection_HighMediumSelected_SavesToo_LowNotLowReturned()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        const string Root = @"C:\Users\alice\AppData\Roaming\Foo";
        var provider = new TestProvider(
            "a",
            world.File($@"{Root}\high.dat", "foo", Confidence.High),
            world.File($@"{Root}\medium.dat", "foo", Confidence.Medium),
            world.File($@"{Root}\low.dat", "foo", Confidence.Low),
            world.File($@"{Root}\save.dat", "foo", Confidence.Medium, FindingGroup.Saves));

        var result = await world.ScanAsync(await world.CaptureAsync("foo"), provider);

        var selected = result.Findings.ToDictionary(f => ((FileSystemTarget)f.Target).Path.Name, f => f.IsSelectedByDefault);
        Assert.Equal(
            new Dictionary<string, bool> { ["high.dat"] = true, ["medium.dat"] = true, ["low.dat"] = false, ["save.dat"] = true },
            selected);
        Assert.Equal(new ScanSummary(1, 2, 1), result.Summary);
    }

    [Fact]
    public async Task SavesAndFilesForOneTarget_MergedAsSaves()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("foo", "Foo");
        const string Path = @"C:\Users\alice\Saved Games\Foo\slot1.sav";

        var result = await world.ScanAsync(
            await world.CaptureAsync("foo"),
            new TestProvider("files", world.File(Path, "foo")),
            new TestProvider("saves", world.File(Path, "foo", Confidence.Medium, FindingGroup.Saves)));

        var finding = Assert.Single(result.Findings);
        Assert.Equal(FindingGroup.Saves, finding.Group);
        Assert.True(finding.IsSelectedByDefault); // P-100
    }

    [Fact]
    public async Task AC20_ProvidersFinishInAnotherOrder_SameFindingsInTheSameOrder()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("steam", "Steam", Launcher);
        world.Anchors.Add("gamex", "Game X", Game);
        var targets = await world.CaptureAsync("steam", "gamex");
        TestProvider Provider(string id, int delay, params Candidate[] candidates) =>
            new(id, async (_, ct) =>
            {
                await Task.Delay(delay, ct);
                return candidates;
            }, FindingGroup.Files);
        var first = new[] { world.File($@"{Launcher}\b.dll", "steam"), world.File($@"{Game}\save", "gamex", group: FindingGroup.Saves), world.File($@"{Launcher}\A.dll", "steam") };
        var second = new[]
        {
            world.File($@"{Launcher}\a.dll", "steam", Confidence.Medium),
            new Candidate(new RegistryKeyTarget(TestPaths.Key(@"HKCU\Software\Valve")), FindingGroup.Registry, [ScanWorld.Evidence("steam", Confidence.High)]),
        };

        var one = await world.ScanAsync(targets, Provider("x", 0, first), Provider("y", 150, second));
        var two = await world.ScanAsync(targets, Provider("x", 150, first), Provider("y", 0, second));

        string[] Order(ScanResult r) => [.. r.Findings.Select(f => f.Target.ToString())];
        Assert.Equal(Order(one), Order(two));
        Assert.Equal(4, one.Findings.Length);
        Assert.Same(targets.Additional[0], one.Findings[^1].Owner);
        Assert.Equal(FindingGroup.Registry, one.Findings[2].Group);
    }

    [Fact]
    public async Task S06_F082_AC01_FindingInsideASkippedSharedRoot_SkippedForTheSameProgram()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("a", "Alpha Editor", @"C:\Program Files\Shared");
        world.Anchors.Add("b", "Bravo Viewer", @"C:\Program Files\Shared");
        world.Anchors.Files.AddFile(@"C:\Program Files\Shared\cfg\a.ini");
        var inner = world.File(@"C:\Program Files\Shared\cfg\a.ini", "a", Confidence.Medium);

        var result = await world.ScanAsync(await world.CaptureAsync("a"), world.FileProvider, new TestProvider("inner", inner));

        var all = ScanWorld.All(result);
        Assert.NotEmpty(all);
        Assert.All(all, f => Assert.False(f.IsSelectable));
        var file = ScanWorld.At(result, @"C:\Program Files\Shared\cfg\a.ini");
        Assert.Equal("b", Assert.Single(file!.SkipReason!.Programs).Id.Value);
    }

    [Fact]
    public async Task S06_F082_FR05_ConflictingChild_MovedOutOfTheParentParentNotWhole()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("z", "Zorbix", @"C:\Program Files\Zorbix");
        world.Anchors.Add("bar", "Barlow");
        world.Anchors.Files.AddFile(@"C:\Program Files\Zorbix\z.exe").AddFile(@"C:\Program Files\Zorbix\Barlow\b.ini");
        var child = world.File(@"C:\Program Files\Zorbix\Barlow", "z", Confidence.High, isDirectory: true);

        var result = await world.ScanAsync(await world.CaptureAsync("z"), world.FileProvider, new TestProvider("child", child));

        var parent = ScanWorld.At(result, @"C:\Program Files\Zorbix");
        var skipped = ScanWorld.At(result, @"C:\Program Files\Zorbix\Barlow");
        Assert.Equal(FindingGroup.Skipped, skipped!.Group);
        Assert.Contains(skipped, result.Findings); // top level, not a child of the parent
        Assert.Empty(parent!.Children);
        Assert.Equal(ContentMode.ElementWise, parent.Contents!.Mode);
        var excluded = Assert.Single(parent.Contents.Excluded);
        Assert.Equal((ExclusionReason.PossiblyOwnedByOtherProgram, "bar"), (excluded.Reason, Assert.Single(excluded.Programs).Value));
    }

    [Fact]
    public async Task SharedPublisherContainerWithoutAConflict_DroppedOwnFolderKept()
    {
        using var world = new ScanWorld();
        world.Anchors.Add("v", "Acme Viewer", publisher: "Acme Inc.");
        const string publisher = @"C:\Users\alice\AppData\Roaming\Acme";
        var container = new Candidate(
            world.Anchors.Folder(publisher),
            FindingGroup.Files,
            [new Evidence(EvidenceKind.CommonPublisherName, Confidence.Low, new ProgramId("v"), publisher, [], coversContents: false)]);
        var own = world.File($@"{publisher}\Viewer", "v", Confidence.Medium, isDirectory: true);
        world.Anchors.Files.AddFile($@"{publisher}\Viewer\v.ini");

        var result = await world.ScanAsync(await world.CaptureAsync("v"), new TestProvider("a", container, own));

        Assert.Equal($@"{publisher}\Viewer", ScanWorld.Text(Assert.Single(ScanWorld.All(result)).Target));
        Assert.Contains(world.Log.Entries, e => e.Message.Contains("conflicts with no program", StringComparison.Ordinal));
    }
}
