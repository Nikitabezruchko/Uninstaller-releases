using System.Diagnostics;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-027 AC-26, NFR-1, NFR-2 on fakes. Limits are not scaled (see PerformanceCollection).</summary>
[Collection(PerformanceCollection.Name)]
public sealed class AnchorPerformanceTests
{
    [Fact]
    public async Task AC26_ThousandPrograms_IndexIn300MsAndHundredThousandQueriesInOneSecond()
    {
        using var world = new AnchorWorld();
        for (var i = 0; i < 1000; i++)
        {
            world.Add($"app{i:0000}", $"Vendor{i % 50} Product{i}", $@"C:\Program Files\Vendor{i % 50}\Product{i}",
                $@"C:\Program Files\Vendor{i % 50}\Product{i}\bin\app.exe,0", $"\"C:\\Program Files\\Vendor{i % 50}\\Product{i}\\uninst.exe\" /S",
                publisher: $"Vendor{i % 50} Inc");
        }

        var targets = await world.CaptureAsync("app0000");
        await world.IndexAsync(targets); // warm-up (JIT)

        var build = Stopwatch.StartNew();
        var index = await world.IndexAsync(targets);
        build.Stop();

        var paths = Enumerable.Range(0, 1000).Select(i => world.Path($@"C:\Program Files\Vendor{i % 50}\Product{i}\bin\data\file{i}.dll")).ToArray();
        var queries = Stopwatch.StartNew();
        var owned = 0;
        for (var n = 0; n < 100_000; n++)
        {
            owned += index.GetOwners(paths[n % paths.Length]).Programs.Count;
        }

        queries.Stop();

        Assert.Equal(100_000, owned);
        Assert.True(build.ElapsedMilliseconds <= 300, $"Index build took {build.ElapsedMilliseconds} ms.");
        Assert.True(queries.ElapsedMilliseconds <= 1000, $"100 000 queries took {queries.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task NFR1_CaptureOfOneTarget_Within50Ms()
    {
        using var world = new AnchorWorld();
        for (var i = 0; i < 1000; i++)
        {
            world.Add($"app{i:0000}", $"Product {i}", $@"C:\Program Files\Product{i}", publisher: $"Vendor{i % 50}");
        }

        await world.CaptureAsync("app0001"); // warm-up (JIT)

        var capture = Stopwatch.StartNew();
        var targets = await world.CaptureAsync("app0002");
        capture.Stop();

        Assert.Single(targets.Primary.Anchors.Roots);
        Assert.True(capture.ElapsedMilliseconds <= 50, $"Capture took {capture.ElapsedMilliseconds} ms.");
    }
}
