using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Tests.Anchors;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-082 FR-1, FR-2 (S-06): evidence in favour of programs outside the targets and the conflict rule.</summary>
public sealed class OwnershipResolverTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming";

    private static async Task<(OwnershipResolver Resolver, AnchorWorld World)> ResolverAsync(AnchorWorld world, string primary, params string[] additional)
    {
        var targets = await world.CaptureAsync(primary, additional);
        return (new OwnershipResolver(await world.IndexAsync(targets), []), world);
    }

    private static IReadOnlyList<string> Ids(IEnumerable<ConflictingProgram> conflicts) => [.. conflicts.Select(c => c.Id.Value)];

    [Fact]
    public async Task AC03_MediumFindingAndATokenOfAForeignProgram_Conflict()
    {
        using var world = new AnchorWorld();
        world.Add("z", "Zorbix");
        world.Add("helper", "Zorbix Helper");
        var (resolver, _) = await ResolverAsync(world, "z");

        var conflicts = resolver.FindConflicts(world.Folder($@"{Roaming}\Zorbix"), Confidence.Medium, []);

        var conflict = Assert.Single(conflicts);
        Assert.Equal("helper", conflict.Id.Value);
        Assert.Equal(Confidence.Low, Assert.Single(conflict.Evidence).Confidence);
    }

    [Fact]
    public async Task AC04_HighFindingAndOnlyATokenOfAForeignProgram_NoConflict()
    {
        using var world = new AnchorWorld();
        world.Add("discord", "Discord", $@"{AnchorWorld.Local}\Discord");
        world.Add("ptb", "Discord PTB");
        var (resolver, _) = await ResolverAsync(world, "discord");

        Assert.Empty(resolver.FindConflicts(world.Folder($@"{AnchorWorld.Local}\Discord"), Confidence.High, []));
    }

    [Fact]
    public async Task AC06_StopWordAndTokenOfACommonPublisherProduct_NoConflictForHigh()
    {
        using var world = new AnchorWorld();
        world.Add("etp", "Edge Tools Pro");
        world.Add("edge", "Microsoft Edge", publisher: "Microsoft Corporation");
        var (resolver, _) = await ResolverAsync(world, "etp");

        Assert.Empty(resolver.FindConflicts(world.Folder($@"{Roaming}\Edge Tools"), Confidence.High, []));
    }

    [Fact]
    public async Task AC07_OtherTargetIsNoConflict_ForeignProgramInsideTheGameIs()
    {
        using var world = new AnchorWorld();
        const string game = @"C:\Program Files (x86)\Steam\steamapps\common\Game X";
        world.Add("steam", "Steam", @"C:\Program Files (x86)\Steam");
        world.Add("gamex", "Game X", game);
        world.Add("mod", "Mod Tool", $@"{game}\ModTool");
        var (resolver, _) = await ResolverAsync(world, "steam", "gamex");

        Assert.Empty(resolver.FindConflicts(world.Folder($@"{Roaming}\Game X"), Confidence.Medium, []));
        Assert.Equal(["mod"], Ids(resolver.FindConflicts(world.File($@"{game}\ModTool.cfg"), Confidence.High, [])));
    }

    [Fact]
    public async Task AC01_SameRoot_HighConflict_AC05_ValueIntoAForeignRoot_High()
    {
        using var world = new AnchorWorld();
        world.Add("a", "Alpha Editor", @"C:\Program Files\Shared");
        world.Add("b", "Bravo Viewer", @"C:\Program Files\Shared");
        world.Add("bar", "Barlow", @"C:\Program Files\Bar");
        var (resolver, _) = await ResolverAsync(world, "a");

        var shared = Assert.Single(resolver.FindConflicts(world.Folder(@"C:\Program Files\Shared"), Confidence.High, []));
        Assert.Equal(("b", Confidence.High), (shared.Id.Value, shared.Evidence[0].Confidence));

        var key = world.Folder($@"{Roaming}\Zorbix"); // any target; the value decides
        var value = Assert.Single(resolver.FindConflicts(key, Confidence.High, [world.Path(@"C:\Program Files\Bar\bar.exe")]));
        Assert.Equal(("bar", EvidenceKind.PathInsideInstallRoot), (value.Id.Value, value.Evidence[0].Kind));
    }

    [Fact]
    public async Task SeveralPrograms_AllListed_EmptyRecordGivesNothing()
    {
        using var world = new AnchorWorld();
        world.Add("z", "Zorbix");
        world.Add("one", "Quartz Engine");
        world.Add("two", "Quartz Studio");
        world.Add("empty", null);
        var (resolver, _) = await ResolverAsync(world, "z");

        Assert.Equal(["one", "two"], Ids(resolver.FindConflicts(world.Folder($@"{Roaming}\Quartz"), Confidence.Medium, [])).Order());
        Assert.Empty(resolver.FindConflicts(world.Folder($@"{Roaming}\Zorbix"), Confidence.Low, []));
    }

    [Fact]
    public async Task NameIsTheProductCodeOfAForeignProgram_High()
    {
        using var world = new AnchorWorld();
        const string code = "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}";
        world.Add("z", "Zorbix");
        world.Add("msi", "Some Product", configure: d => d with { ProductCode = code });
        var (resolver, _) = await ResolverAsync(world, "z");

        var conflict = Assert.Single(resolver.FindConflicts(world.Folder($@"{Roaming}\{code}"), Confidence.High, []));
        Assert.Equal(EvidenceKind.MsiProductCode, conflict.Evidence[0].Kind);
    }

    [Fact]
    public async Task P04_O3_ExactNameOfAnyProgram_MediumConflict()
    {
        using var world = new AnchorWorld();
        world.Add("z", "Zorbix");
        world.Add("pcm", "PC Manager", publisher: "Microsoft Corporation");
        var (resolver, _) = await ResolverAsync(world, "z");

        var conflict = Assert.Single(resolver.FindConflicts(world.Folder($@"{Roaming}\PC Manager"), Confidence.High, []));
        Assert.Equal(Confidence.Medium, conflict.Evidence[0].Confidence);
    }

    [Fact]
    public async Task P11_O4_AdditionalTargetExcludedByS15_IsForeignForS06()
    {
        using var world = new AnchorWorld();
        world.Add("steam", "Steam", @"C:\Program Files (x86)\Steam");
        world.Add("rt", "Quartz Runtime", @"C:\Program Files (x86)\Steam\Quartz Runtime", traits: ProgramTraits.System | ProgramTraits.NoLeftoverSearch);
        var targets = await world.CaptureAsync("steam", "rt");
        var resolver = new OwnershipResolver(await world.IndexAsync(targets), [targets.Additional[0]]);

        Assert.Equal(["rt"], Ids(resolver.FindConflicts(world.Folder(@"C:\Program Files (x86)\Steam\Quartz Runtime"), Confidence.High, [])));
        Assert.Empty(new OwnershipResolver(await world.IndexAsync(targets), []).FindConflicts(world.Folder(@"C:\Program Files (x86)\Steam\Quartz Runtime"), Confidence.High, []));
    }
}
