using Uninstaller.Core.Findings;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 FR-7, FR-10 (S-01).</summary>
public sealed class CandidateTests
{
    /// <summary>AC-1, AC-2.</summary>
    [Fact]
    public void NoEvidence_OrNullElement_Throws()
    {
        Assert.Throws<ArgumentException>(() => new Candidate(Folder(), FindingGroup.Files, []));
        Assert.Throws<ArgumentException>(() => new Candidate(Folder(), FindingGroup.Files, [Anchor(A), null!]));
        Assert.Throws<ArgumentNullException>(() => new Candidate(Folder(), FindingGroup.Files, null!));
        Assert.Throws<ArgumentNullException>(() => new Candidate(null!, FindingGroup.Files, [Anchor(A)]));
    }

    /// <summary>AC-12: only the pipeline puts a finding into Skipped.</summary>
    [Fact]
    public void SkippedOrUndefinedGroup_Throws()
    {
        Assert.Throws<ArgumentException>(() => new Candidate(Folder(), FindingGroup.Skipped, [Anchor(A)]));
        Assert.Throws<ArgumentException>(() => new Candidate(Folder(), (FindingGroup)0, [Anchor(A)]));
    }

    /// <summary>Design §8 p.2: exact duplicates collapse, order kept, confidence is the max.</summary>
    [Fact]
    public void Evidence_DuplicatesCollapsed_ConfidenceIsMax()
    {
        var low = new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "x");
        var medium = new Evidence(EvidenceKind.ExactProgramName, Confidence.Medium, A, "y");

        var candidate = new Candidate(Folder(), FindingGroup.Files, [low, medium, new Evidence(EvidenceKind.NameToken, Confidence.Low, A, "X")]);

        Assert.Equal([low, medium], candidate.Evidence);
        Assert.Equal(Confidence.Medium, candidate.Confidence);
    }
}
