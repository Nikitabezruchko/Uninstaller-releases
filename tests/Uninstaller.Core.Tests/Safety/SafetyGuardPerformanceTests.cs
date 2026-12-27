using System.Diagnostics;
using Uninstaller.Core.Findings;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>F-008 NFR-1: 10 000 file targets of depth ≤ 10 in one scan. The 1 s target is checked on review (not asserted).</summary>
[Collection(PerformanceCollection.Name)]
public sealed class SafetyGuardPerformanceTests
{
    [Fact]
    [Trait("Category", "Performance")]
    public void Evaluate_TenThousandTargets_OneScan()
    {
        using var world = new GuardWorld();
        for (var app = 0; app < 50; app++)
        {
            world.Files.AddDirectory($@"C:\Users\u\AppData\Roaming\Vendor{app}\App\Data\Cache\Level\Deep");
        }

        FindingTarget[] targets =
        [
            .. Enumerable.Range(0, 10_000).Select(i =>
                (FindingTarget)world.File($@"C:\Users\u\AppData\Roaming\Vendor{i % 50}\App\Data\Cache\Level\Deep\file{i}.dat")),
        ];

        var stopwatch = Stopwatch.StartNew();
        var allowed = targets.Count(t => world.Evaluate(t).IsAllowed);
        stopwatch.Stop();

        Assert.Equal(targets.Length, allowed);
        TestContext.Current.SendDiagnosticMessage($"Evaluate x {targets.Length}: {stopwatch.ElapsedMilliseconds} ms");
    }
}
