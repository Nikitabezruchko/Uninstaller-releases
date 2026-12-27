using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning.Contents;
using Uninstaller.Core.Tests.Findings;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>S-10: which evidence lets a folder be taken with its contents.</summary>
public sealed class PlanBuilderTests
{
    private static readonly WalkSummary CleanWalk = new(IsClean: true, IsComplete: true, [], []);

    private static Evidence Proof(EvidenceKind kind, Confidence confidence, bool covers) =>
        new(kind, confidence, FindingFixtures.A, @"C:\Apps\Acme", [new(EvidenceDataKeys.Name, "Acme")], coversContents: covers);

    private static ContentMode ModeOf(params Evidence[] evidence)
    {
        var targets = FindingFixtures.Targets();
        var finding = Finding.Create(FindingFixtures.Candidate(FindingGroup.Files, evidence), targets.Primary, targets);
        return PlanBuilder.Build(finding, CleanWalk, isContainer: false).Mode;
    }

    [Fact]
    public void WeakCoveringEvidence_DoesNotLendItsCoverage_ToTheStrongerOneThatTicksTheRow() =>
        Assert.Equal(ContentMode.IfEmpty, ModeOf(
            Proof(EvidenceKind.PathInsideUnconfirmedRoot, Confidence.Low, covers: true),
            Proof(EvidenceKind.ExactPublisherName, Confidence.Medium, covers: false)));

    [Theory]
    [InlineData(EvidenceKind.NameToken, Confidence.Low)]
    [InlineData(EvidenceKind.ExactProgramName, Confidence.Medium)]
    [InlineData(EvidenceKind.PathInsideInstallRoot, Confidence.High)]
    public void FolderOfManyPrograms_IsNeverCovered_WhateverElseIsMerged(EvidenceKind kind, Confidence confidence)
    {
        var shared = new Evidence(EvidenceKind.PathInsideUnconfirmedRoot, Confidence.Low, FindingFixtures.A, @"C:\Apps\Acme",
            [new(EvidenceDataKeys.Root, @"C:\Apps\Acme"), new(EvidenceDataKeys.SharedFolder, "1")]);

        Assert.Equal(ContentMode.IfEmpty, ModeOf(shared, Proof(kind, confidence, covers: true)));
    }

    [Fact]
    public void WeakCoveringEvidenceAlone_IsElementWise() =>
        Assert.Equal(ContentMode.ElementWise, ModeOf(Proof(EvidenceKind.PathInsideUnconfirmedRoot, Confidence.Low, covers: true)));

    [Fact]
    public void StrongCoveringEvidence_IsWhole_WhateverElseIsMerged() =>
        Assert.Equal(ContentMode.Whole, ModeOf(
            Proof(EvidenceKind.PathInsideInstallRoot, Confidence.High, covers: true),
            Proof(EvidenceKind.ExactPublisherName, Confidence.Medium, covers: false)));
}
