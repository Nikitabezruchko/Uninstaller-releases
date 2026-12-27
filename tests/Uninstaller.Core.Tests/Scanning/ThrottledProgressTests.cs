using Uninstaller.Core.Scanning;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-028 FR-13 / AC-16 on a fake clock: first report at once, then at most one per 50 ms, forced reports always.</summary>
public sealed class ThrottledProgressTests
{
    [Fact]
    public void FirstImmediate_ThrottledWithin50Ms_ForcedAlways()
    {
        var clock = TestClock.Create();
        var log = new ProgressLog();
        var progress = new ThrottledProgress(log, clock);
        var n = 0;
        ScanProgress Next() => new(5, ++n, ScanStage.Providers, 0);

        progress.Report(Next);
        clock.Advance(TimeSpan.FromMilliseconds(10));
        progress.Report(Next);
        clock.Advance(TimeSpan.FromMilliseconds(40));
        progress.Report(Next);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        progress.Report(Next, force: true);

        Assert.Equal([1, 2, 3], log.Reports.Select(r => r.Report.CompletedProviders));
    }

    [Fact]
    public void BurstOfReportsOverOneSecond_AtMostTwentyPlusTheForcedFinal()
    {
        var clock = TestClock.Create();
        var log = new ProgressLog();
        var progress = new ThrottledProgress(log, clock);

        for (var i = 0; i < 1000; i++)
        {
            progress.Report(() => new ScanProgress(1, 0, ScanStage.SafetyCheck, i));
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }

        Assert.Equal(20, log.Reports.Count);
    }

    [Fact]
    public void NoSubscriber_NothingIsBuilt()
    {
        var built = false;
        new ThrottledProgress(null, TestClock.Create()).Report(() =>
        {
            built = true;
            return new ScanProgress(0, 0, ScanStage.Completed, 0);
        }, force: true);

        Assert.False(built);
    }
}
