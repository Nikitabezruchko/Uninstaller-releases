using System.Diagnostics;
using Uninstaller.Core.Findings;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 NFR-3: 100 000 candidates with one evidence; the 200 ms target is checked on review (not asserted).</summary>
[Collection(PerformanceCollection.Name)]
public sealed class FindingsPerformanceTests
{
    [Fact]
    [Trait("Category", "Performance")]
    public void Create_HundredThousandCandidates()
    {
        var target = Folder();
        var evidence = Enumerable.Range(0, 100_000).Select(i => Anchor(A, source: $@"C:\Apps\Discord\{i}")).ToArray();

        var stopwatch = Stopwatch.StartNew();
        var candidates = new Candidate[evidence.Length];
        for (var i = 0; i < evidence.Length; i++)
        {
            candidates[i] = new Candidate(target, FindingGroup.Files, [evidence[i]]);
        }

        stopwatch.Stop();

        Assert.All(candidates, c => Assert.Equal(Confidence.High, c.Confidence));
        TestContext.Current.SendDiagnosticMessage($"Candidate x {candidates.Length}: {stopwatch.ElapsedMilliseconds} ms");
    }
}
