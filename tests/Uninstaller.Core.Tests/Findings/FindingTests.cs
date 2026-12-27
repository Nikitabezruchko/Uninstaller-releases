using Uninstaller.Core.Findings;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-8, FR-9, FR-12: finding invariants and confidence.</summary>
public sealed class FindingTests
{
    /// <summary>AC-10: max of evidence; merge recomputes; an exact duplicate changes nothing.</summary>
    [Fact]
    public void Confidence_IsMaxOfEvidence_AndRecomputedOnMerge()
    {
        var targets = Targets();
        var low = new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "discord-rpc");
        var medium = new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, A, "Discord");
        var finding = Finding.Create(new Candidate(Folder(), FindingGroup.Files, [low, medium]), targets.Primary, targets);

        Assert.Equal(Confidence.Medium, finding.Confidence);

        var merged = finding.WithMergedEvidence([Anchor(A)]);
        Assert.Equal(Confidence.High, merged.Confidence);
        Assert.Equal(3, merged.Evidence.Count);
        Assert.Equal(Confidence.Medium, finding.Confidence);

        var again = merged.WithMergedEvidence([Anchor(A), medium]);
        Assert.Equal(3, again.Evidence.Count);
        Assert.Equal(Confidence.High, again.Confidence);
    }

    /// <summary>AC-14 + S-05: the owner and every evidence program must be in the set.</summary>
    [Fact]
    public void OwnerOrEvidenceProgramOutsideTargets_Throws()
    {
        var targets = Targets();
        var foreign = new RemovalTargets(B, []);

        Assert.Throws<ArgumentException>(() => Finding.Create(Candidate(FindingGroup.Files, Anchor(B)), foreign.Primary, targets));
        Assert.Throws<ArgumentException>(() => Finding.Create(Candidate(FindingGroup.Files, Anchor(B)), targets.Primary, targets));

        var finding = Finding.Create(Candidate(FindingGroup.Files, Anchor(A)), targets.Primary, targets);
        Assert.Throws<ArgumentException>(() => finding.WithMergedEvidence([Anchor(B)]));
        Assert.Throws<ArgumentException>(() => finding.WithMergedEvidence([null!]));
    }

    /// <summary>Edge case: owner is the primary, evidence from the additional's anchor — allowed; selection follows the owner.</summary>
    [Fact]
    public void EvidenceOfAdditionalTarget_OnPrimaryOwner_IsAllowed()
    {
        var targets = Targets();

        var finding = Finding.Create(Candidate(FindingGroup.Files, Anchor(G)), targets.Primary, targets);

        Assert.Same(targets.Primary, finding.Owner);
        Assert.True(finding.IsSelectedByDefault);
    }

    /// <summary>AC-21.</summary>
    [Fact]
    public void Size_NegativeThrows_UnknownDiffersFromZero()
    {
        var targets = Targets();
        var candidate = Candidate(FindingGroup.Files, Anchor(A));

        Assert.Throws<ArgumentOutOfRangeException>(() => Finding.Create(candidate, targets.Primary, targets, sizeBytes: -1));
        var unknown = Finding.Create(candidate, targets.Primary, targets);
        Assert.Null(unknown.SizeBytes);
        Assert.Equal(0, unknown.WithSize(0).SizeBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => unknown.WithSize(-1));
    }

    [Fact]
    public void Children_MustShareOwner()
    {
        var targets = Targets();
        var parent = Create(targets, targets.Primary, FindingGroup.Files, Confidence.High);
        var foreignChild = Create(targets, targets.Additional[0], FindingGroup.Files, Confidence.High, target: File(@"C:\x\a.txt"));

        Assert.Throws<ArgumentException>(() => parent.WithChildren([foreignChild]));
        Assert.Throws<ArgumentException>(() => parent.WithChildren([null!]));
    }

    /// <summary>FR-11: skipping moves the finding to Skipped; the candidate group is kept for nothing else.</summary>
    [Fact]
    public void WithSkipReason_MovesToSkipped_NotSelectable()
    {
        var targets = Targets();
        var finding = Create(targets, targets.Primary, FindingGroup.Registry, Confidence.High);

        var skipped = finding.WithSkipReason(SkipReason.Create(SkipReasonKind.VolumeNotSupported, [new("volume", @"\\srv\share")]));

        Assert.Equal(FindingGroup.Registry, finding.Group);
        Assert.Equal(FindingGroup.Skipped, skipped.Group);
        Assert.False(skipped.IsSelectable);
        Assert.False(skipped.IsSelectedByDefault);
        Assert.Equal(@"\\srv\share", skipped.SkipReason!.Data["volume"]);
    }

    /// <summary>S-06/S-11: no With* chain turns a skipped finding back into a selectable one.</summary>
    [Fact]
    public void Skipped_StaysSkipped_ThroughEveryWith()
    {
        var targets = Targets();
        var skipped = Create(targets, targets.Primary, FindingGroup.Files, Confidence.Low, OwnedBy(B, "Steam"));
        var child = Create(targets, targets.Primary, FindingGroup.Files, Confidence.High, target: File(@"C:\x\a.txt"));

        Finding[] derived =
        [
            skipped.WithMergedEvidence([Anchor(A)]),
            skipped.WithChildren([child]),
            skipped.WithSize(42),
            skipped.WithMergedEvidence([Anchor(A)]).WithSize(1).WithChildren([]),
        ];

        Assert.All(derived, f =>
        {
            Assert.Equal(FindingGroup.Skipped, f.Group);
            Assert.NotNull(f.SkipReason);
            Assert.False(f.IsSelectable);
            Assert.False(f.IsSelectedByDefault);
        });
    }

    [Fact]
    public void SkipReason_Validation()
    {
        Assert.Throws<ArgumentException>(() => SkipReason.PossiblyOwnedBy([]));
        Assert.Throws<ArgumentException>(() => SkipReason.Create(SkipReasonKind.PossiblyOwnedByOtherProgram));
        Assert.Throws<ArgumentException>(() => new ConflictingProgram(B, "Steam", [Anchor(A)]));
        Assert.Throws<ArgumentException>(() => new ConflictingProgram(B, "Steam", []));
        var steam = new ConflictingProgram(B, "Steam", [Anchor(B)]);
        Assert.Throws<ArgumentException>(() => SkipReason.PossiblyOwnedBy([steam, steam]));
    }
}
