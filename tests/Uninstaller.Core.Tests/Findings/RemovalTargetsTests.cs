using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-12 (S-05, ADR-003 p.10).</summary>
public sealed class RemovalTargetsTests
{
    // F-076: the programs of a batch are peers, the games of a launcher stay additional, nobody is taken twice
    [Fact]
    public void ForBatch_ProgramsArePeers_GamesStayAdditional()
    {
        ProgramId Id(string id) => new(id);
        var joined = RemovalTargets.ForBatch(
            [new RemovalTargets(Id("a"), []), new RemovalTargets(Id("launcher"), [Id("g1"), Id("g2")]), new RemovalTargets(Id("g2"), [])]);
        Assert.Equal(["a", "launcher", "g2", "g1"], joined.All.Select(t => t.Program.Value));
        Assert.Equal(["g1"], joined.Additional.Select(t => t.Program.Value));
        Assert.Same(joined.All[0], joined.Primary);
        Assert.Throws<ArgumentException>(() => RemovalTargets.ForBatch([]));
    }

    /// <summary>AC-13.</summary>
    [Fact]
    public void Duplicates_Throw_SinglePrimaryHasNoAdditionals()
    {
        Assert.Throws<ArgumentException>(() => new RemovalTargets(A, [new ProgramId("A")]));
        Assert.Throws<ArgumentException>(() => new RemovalTargets(A, [B, new ProgramId("B")]));

        var single = new RemovalTargets(A, []);
        Assert.Empty(single.Additional);
        Assert.Same(single.Primary, Assert.Single(single.All));
        Assert.False(single.Primary.IsAdditional);
    }

    [Fact]
    public void Membership_IsByReference_FindIsById()
    {
        var targets = Targets();
        var other = Targets();

        Assert.True(targets.Additional[0].IsAdditional);
        Assert.Equal([targets.Primary, targets.Additional[0]], targets.All);
        Assert.True(targets.Contains(targets.Primary));
        Assert.False(targets.Contains(other.Primary));
        Assert.Same(targets.Additional[0], targets.Find(G));
        Assert.Null(targets.Find(B));
    }

    /// <summary>F-027: targets carry their anchors; the id-based constructor gives minimal anchors; duplicates still throw.</summary>
    [Fact]
    public void AnchorConstructor_KeepsAnchorsAndRejectsDuplicates()
    {
        var a = ProgramAnchors.Minimal(A);
        var targets = new RemovalTargets(a, [ProgramAnchors.Minimal(G)]);

        Assert.Same(a, targets.Primary.Anchors);
        Assert.Equal(G, targets.Additional[0].Program);
        Assert.Equal(A, Targets().Primary.Anchors.Program);
        Assert.Throws<ArgumentException>(() => new RemovalTargets(a, [ProgramAnchors.Minimal(new ProgramId("A"))]));
    }

    /// <summary>P-04 review R1-4: large merges switch to a set and still collapse exact duplicates, keeping order.</summary>
    [Fact]
    public void LargeEvidenceMerge_DuplicatesCollapsedOrderKept()
    {
        var evidence = Enumerable.Range(0, 40).Select(i => Anchor(A, source: $@"C:\Apps\Foo\{i}")).ToList();

        var candidate = new Candidate(Folder(), FindingGroup.Files, [.. evidence, .. evidence, evidence[3]]);

        Assert.Equal(evidence, candidate.Evidence);
    }
}
