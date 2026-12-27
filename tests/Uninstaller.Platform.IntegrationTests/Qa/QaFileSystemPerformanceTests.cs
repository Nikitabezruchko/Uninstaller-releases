using System.Diagnostics;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>Timing check moved out of the parallel QA class (BUG-M2-02): runs alone, with the other registry/CPU-load sensitive tests.</summary>
[Collection(RegistryLoadCollection.Name)]
public sealed class QaFileSystemPerformanceTests : SandboxTestBase
{
    private string P(string relative) => Path.Combine(Sandbox.Directory, relative);

    /// <summary>NFR-2 (marked manual in the spec, measured here as a non-blocking check): EnumerateRecursive of 10 000 files ≤ 1 s.</summary>
    [Fact]
    [Trait("Category", "Performance")]
    public void Nfr2_EnumerateRecursive_10000Files_Under1s()
    {
        for (var d = 0; d < 100; d++)
        {
            var dir = P($"d{d:D3}");
            Directory.CreateDirectory(dir);
            for (var f = 0; f < 100; f++)
            {
                using (File.Create(Path.Combine(dir, $"f{f:D3}.txt")))
                {
                }
            }
        }

        _ = Sandbox.FileSystem.EnumerateRecursive(Sandbox.Directory).Count();
        var watch = Stopwatch.StartNew();
        var count = Sandbox.FileSystem.EnumerateRecursive(Sandbox.Directory).Count();
        watch.Stop();

        Assert.Equal(10_100, count);
        Assert.True(watch.ElapsedMilliseconds <= 1000, $"EnumerateRecursive of 10 100 entries took {watch.ElapsedMilliseconds} ms.");
    }
}
