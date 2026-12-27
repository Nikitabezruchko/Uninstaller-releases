using Microsoft.Extensions.Time.Testing;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Launchers;

/// <summary>
/// BUG-M7-04: a fake clock that moves only when the method under test is waiting on it, so the pool cannot fall behind the clock. One
/// step = one timer of the method (LauncherUninstallMethod waits with one Task.Delay per tick, PollInterval = 1 s).
/// </summary>
internal sealed class SteppedClock : FakeTimeProvider
{
    private readonly SemaphoreSlim _waits = new(0);

    public SteppedClock()
        : base(TestClock.DefaultStart)
    {
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _waits.Release();
        return timer;
    }

    /// <summary>Until <paramref name="run"/> ends: waits for the next wait of the method, calls <paramref name="onSecond"/>, moves one
    /// second. Returns the number after the last one passed to it.</summary>
    public async Task<int> DriveAsync(Task run, Action<int>? onSecond, CancellationToken ct, int first = 1)
    {
        var second = first;
        while (second <= 2000)
        {
            var wait = _waits.WaitAsync(ct);
            await Task.WhenAny(run, wait);
            if (run.IsCompleted)
            {
                break;
            }

            await wait;
            onSecond?.Invoke(second++);
            Advance(TimeSpan.FromSeconds(1));
        }

        return second;
    }
}
