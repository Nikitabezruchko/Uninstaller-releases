using System.Diagnostics;
using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>F-010 AC-20, NFR-1, NFR-2. The 50 ms target for 10 000 names is checked on review (time in the output).</summary>
public sealed class NameMatchConcurrencyTests
{
    [Fact]
    public async Task ParallelMatches_EqualSequential()
    {
        var profile = NameProfile.Create("Discord 1.0.9", "Discord Inc.", ["Igor Pavlov"]);
        string[] shapes = ["Discord", "discord-rpc.dll", "DiscordPTB", "Discord Inc", "settings.json", "discord_{0}.log", "Folder {0}"];
        var names = Enumerable.Range(0, 10_000).Select(i => string.Format(null, shapes[i % shapes.Length], i)).ToArray();

        var stopwatch = Stopwatch.StartNew();
        var sequential = names.Select(n => profile.Match(n, NameSubject.File)).ToArray();
        stopwatch.Stop();
        TestContext.Current.SendDiagnosticMessage($"Match x {names.Length}: {stopwatch.ElapsedMilliseconds} ms");

        var parallel = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => names.Select(n => profile.Match(n, NameSubject.File)).ToArray(),
            TestContext.Current.CancellationToken)));

        foreach (var run in parallel)
        {
            for (var i = 0; i < names.Length; i++)
            {
                Assert.Equal(sequential[i].Kind, run[i].Kind);
                Assert.Equal(sequential[i].MatchedTokens, run[i].MatchedTokens);
            }
        }
    }
}
