namespace Uninstaller.Core.Scanning;

/// <summary>
/// F-028 FR-13 (ADR-002 p.5): the first report goes out at once, the next ones not more often than once per
/// <see cref="Interval"/>, a forced (final) report always. Reports are produced under one lock, so a caller that builds the
/// report inside <see cref="Report"/> sees monotonic counters. Thread-safe.
/// </summary>
internal sealed class ThrottledProgress(IProgress<ScanProgress>? inner, TimeProvider time)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(50);

    private readonly Lock _gate = new();
    private long? _last;

    /// <summary>Builds the report under the lock (so counters read inside are consistent) and sends it unless throttled.</summary>
    public void Report(Func<ScanProgress> build, bool force = false)
    {
        if (inner is null)
        {
            return;
        }

        lock (_gate)
        {
            var now = time.GetTimestamp();
            if (!force && _last is { } last && time.GetElapsedTime(last, now) < Interval)
            {
                return;
            }

            _last = now;
            inner.Report(build());
        }
    }
}
