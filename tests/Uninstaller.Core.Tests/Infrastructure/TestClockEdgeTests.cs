using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Infrastructure;

/// <summary>Edge cases of the test clock: determinism and local time zone (exploratory, F-001 round 1).</summary>
public sealed class TestClockEdgeTests
{
    [Fact]
    public void Clock_DoesNotAutoAdvance()
    {
        var clock = TestClock.Create();

        Assert.Equal(clock.GetUtcNow(), clock.GetUtcNow());
    }

    [Fact]
    public void Clock_LocalTimeZoneIsUtc_SoResultsDoNotDependOnMachineZone()
    {
        var clock = TestClock.Create();

        Assert.Equal(TimeZoneInfo.Utc, clock.LocalTimeZone);
        Assert.Equal(clock.GetUtcNow(), clock.GetLocalNow());
    }

    [Fact]
    public void Clocks_AreIndependent()
    {
        var first = TestClock.Create();
        var second = TestClock.Create();

        first.Advance(TimeSpan.FromDays(3));

        Assert.Equal(TestClock.DefaultStart, second.GetUtcNow());
    }

    [Fact]
    public void Advance_Negative_IsRejected()
    {
        var clock = TestClock.Create();

        Assert.ThrowsAny<ArgumentException>(() => clock.Advance(TimeSpan.FromHours(-1)));
        Assert.Equal(TestClock.DefaultStart, clock.GetUtcNow());
    }

    [Fact]
    public async Task Advance_FiresDelaysCreatedOnTheClock()
    {
        var clock = TestClock.Create();
        var delay = Task.Delay(TimeSpan.FromMinutes(5), clock, TestContext.Current.CancellationToken);

        Assert.False(delay.IsCompleted);
        clock.Advance(TimeSpan.FromMinutes(5));

        await delay.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void DefaultStart_IsUtc()
    {
        Assert.Equal(TimeSpan.Zero, TestClock.DefaultStart.Offset);
    }
}
