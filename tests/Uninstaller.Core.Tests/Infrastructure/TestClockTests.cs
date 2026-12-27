using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Infrastructure;

public sealed class TestClockTests
{
    [Fact]
    public void Advance_OneHour_MovesNowByExactlyOneHour()
    {
        var clock = TestClock.Create();
        var before = clock.GetUtcNow();

        clock.Advance(TimeSpan.FromHours(1));
        var after = clock.GetUtcNow();

        Assert.Equal(TestClock.DefaultStart, before);
        Assert.Equal(TimeSpan.FromHours(1), after - before);
    }

    [Fact]
    public void Create_WithStart_UsesGivenStart()
    {
        var start = new DateTimeOffset(2030, 6, 1, 8, 30, 0, TimeSpan.Zero);

        var clock = TestClock.Create(start);

        Assert.Equal(start, clock.GetUtcNow());
    }
}
