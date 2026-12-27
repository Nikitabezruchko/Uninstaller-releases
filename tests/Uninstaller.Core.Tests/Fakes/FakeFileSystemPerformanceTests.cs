using System.Diagnostics;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Fakes;

/// <summary>NFR-2: the fake must not slow the unit-test suite down.</summary>
[Collection(PerformanceCollection.Name)]
[Trait("Category", "Performance")]
public sealed class FakeFileSystemPerformanceTests
{
    [Fact]
    public void EnumerateRecursive_10k_Under100ms()
    {
        var fs = new FakeFileSystem();
        for (var d = 0; d < 100; d++)
        {
            for (var f = 0; f < 99; f++)
            {
                fs.AddSizedFile($@"C:\root\dir{d:D3}\file{f:D3}.bin", 1);
            }
        }

        // Warm-up (JIT), then measure.
        Assert.Equal(10_000, fs.EnumerateRecursive(@"C:\root").Count());

        var stopwatch = Stopwatch.StartNew();
        var count = fs.EnumerateRecursive(@"C:\root").Count();
        stopwatch.Stop();

        Assert.Equal(10_000, count);
        Assert.True(stopwatch.ElapsedMilliseconds <= 100, $"Recursive enumeration of 10 000 entries took {stopwatch.ElapsedMilliseconds} ms.");
    }
}
