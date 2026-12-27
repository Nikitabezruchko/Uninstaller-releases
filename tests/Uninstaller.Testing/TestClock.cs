using Microsoft.Extensions.Time.Testing;

namespace Uninstaller.Testing;

/// <summary>Deterministic time for tests: fixed start, UTC local time zone, no auto-advance.</summary>
public static class TestClock
{
    public static DateTimeOffset DefaultStart { get; } = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    public static FakeTimeProvider Create(DateTimeOffset? start = null) => new(start ?? DefaultStart);
}
