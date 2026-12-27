using Uninstaller.Core.Findings;
using Uninstaller.Core.Tests.Findings;

namespace Uninstaller.Core.Tests.Qa;

/// <summary>M-1 QA: P-04 safety-1 T-2 — a skipped finding is never selectable after any With* chain.</summary>
public sealed class QaM1FindingInvariantTests
{
    private static readonly Func<Finding, RemovalTargets, Finding>[] Operations =
    [
        (f, t) => f.WithMergedEvidence([FindingFixtures.Anchor(FindingFixtures.A, Confidence.High, @"C:\Apps\X")]),
        (f, t) => f.WithMergedEvidence([FindingFixtures.Anchor(FindingFixtures.G, Confidence.High, @"C:\Apps\Y")]),
        (f, t) => f.WithSize(1234),
        (f, t) => f.WithSize(null),
        (f, t) => f.WithChildren([]),
        (f, t) => f.WithChildren([FindingFixtures.Create(t, f.Owner, FindingGroup.Files, Confidence.High)]),
        (f, t) => f.WithSkipReason(FindingFixtures.OwnedBy(FindingFixtures.B, "Other")),
    ];

    public static TheoryData<int, int, int> Seeds()
    {
        var data = new TheoryData<int, int, int>();
        foreach (var group in new[] { 1, 2, 3, 9 })
        {
            foreach (var confidence in new[] { 1, 2, 3 })
            {
                foreach (var owner in new[] { 0, 1 })
                {
                    data.Add(group, confidence, owner);
                }
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void SkippedFinding_StaysSkippedAndUnselectable_AfterAnyWithChain(int groupValue, int confidenceValue, int ownerIndex)
    {
        var targets = FindingFixtures.Targets();
        var owner = ownerIndex == 0 ? targets.Primary : targets.Additional[0];
        var group = (FindingGroup)groupValue;
        var confidence = (Confidence)confidenceValue;
        var random = new Random(groupValue * 100 + confidenceValue * 10 + ownerIndex);

        for (var round = 0; round < 40; round++)
        {
            var finding = FindingFixtures.Create(targets, owner, group, confidence, FindingFixtures.OwnedBy(FindingFixtures.B, "Other"));
            AssertSkipped(finding);
            var chain = Enumerable.Range(0, random.Next(1, 8)).Select(_ => random.Next(Operations.Length)).ToArray();
            foreach (var index in chain)
            {
                finding = Operations[index](finding, targets);
                AssertSkipped(finding);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void WithSkipReason_AfterAnyChain_MakesFindingUnselectable(int groupValue, int confidenceValue, int ownerIndex)
    {
        var targets = FindingFixtures.Targets();
        var owner = ownerIndex == 0 ? targets.Primary : targets.Additional[0];
        var finding = FindingFixtures.Create(targets, owner, (FindingGroup)groupValue, (Confidence)confidenceValue);

        finding = finding.WithMergedEvidence([FindingFixtures.Anchor(owner.Program, Confidence.High, @"C:\Apps\Z")]).WithSize(5)
            .WithSkipReason(FindingFixtures.OwnedBy(FindingFixtures.B, "Other"));

        AssertSkipped(finding);
    }

    private static void AssertSkipped(Finding finding)
    {
        Assert.NotNull(finding.SkipReason);
        Assert.False(finding.IsSelectable);
        Assert.False(finding.IsSelectedByDefault);
        Assert.Equal(FindingGroup.Skipped, finding.Group);
    }
}
