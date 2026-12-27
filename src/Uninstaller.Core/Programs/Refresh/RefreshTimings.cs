namespace Uninstaller.Core.Programs.Refresh;

/// <summary>F-026 FR-3/FR-9: debounce 1.5 s, at most 5 s of waiting under a continuous stream, resubscribe after 5 s, at most 3 times in a row.</summary>
public sealed record RefreshTimings(TimeSpan Debounce, TimeSpan MaxWait, TimeSpan RetryDelay, int MaxRetries)
{
    public static RefreshTimings Default => new(TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), 3);
}
