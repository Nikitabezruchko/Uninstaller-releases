using System.Diagnostics;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-028 AC-19 (NFR-1): the stages after the providers for 5 000 candidates ≤ 1 s on fakes. Limits are not scaled.</summary>
[Collection(PerformanceCollection.Name)]
public sealed class ScanPerformanceTests
{
    [Fact]
    public async Task AC19_FiveThousandCandidatesHalfDuplicatesAndNested_PipelineWithinOneSecond()
    {
        using var world = new ScanWorld { Options = new ScanOptions(8) };
        const string Root = @"C:\Program Files\Foo";
        world.Anchors.Add("foo", "Foo", Root);
        var targets = await world.CaptureAsync("foo");
        var candidates = new List<Candidate>();
        for (var i = 0; i < 1250; i++)
        {
            var folder = $@"{Root}\dir{i % 50}";
            candidates.Add(world.File($@"{folder}\file{i}.dll", "foo"));
            candidates.Add(world.File($@"{folder}\FILE{i}.DLL", "foo", Confidence.Medium)); // duplicate in another case
            candidates.Add(world.File(folder, "foo", isDirectory: true)); // duplicates of 50 folders — the parents of the files
            candidates.Add(world.File($@"{Root}\other{i}\x.dat", "foo", Confidence.Low));
        }

        var clock = new Stopwatch();
        var providersDone = TimeSpan.Zero;
        IReadOnlyList<Candidate> bulk = [.. candidates];
        var provider = new TestProvider("bulk", (_, _) =>
        {
            providersDone = clock.Elapsed; // the only provider: its return is the end of the provider stage
            return Task.FromResult(bulk);
        });
        var request = await world.RequestAsync(targets);
        await world.Scanner(provider).ScanAsync(request, null, TestContext.Current.CancellationToken); // warm-up (JIT, guard caches are per scan)

        clock.Start();
        var result = await world.Scanner(provider).ScanAsync(request, null, TestContext.Current.CancellationToken);
        var total = clock.Elapsed;

        Assert.Equal(ScanStatus.Completed, result.Status);
        Assert.Equal(1250 + 50 + 1250, result.Summary.High + result.Summary.Medium + result.Summary.Low);
        Assert.True(total - providersDone <= TimeSpan.FromSeconds(1), $"After the providers: {(total - providersDone).TotalMilliseconds} ms.");
    }
}
