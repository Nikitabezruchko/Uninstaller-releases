using Uninstaller.App.Services;

namespace Uninstaller.App.Screens.Programs;

/// <summary>F-024 FR-3: runs the latest scheduled action once, <see cref="Delay"/> after the last call; earlier pending actions are dropped.</summary>
public interface ISearchDebouncer
{
    void Schedule(Action action);
}

/// <summary>On <see cref="TimeProvider"/> (tests move time by hand); the action runs on the UI thread.</summary>
public sealed class SearchDebouncer(TimeProvider time, IUiDispatcher ui) : ISearchDebouncer, IDisposable
{
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150);

    private readonly Lock _gate = new();
    private ITimer? _timer;
    private long _generation;

    public void Schedule(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            _timer?.Dispose();
            var generation = ++_generation;
            _timer = time.CreateTimer(
                _ => ui.Post(() =>
                {
                    lock (_gate)
                    {
                        if (generation != _generation)
                        {
                            return; // a newer call replaced this one while it waited for the UI thread
                        }
                    }

                    action();
                }),
                null,
                Delay,
                Timeout.InfiniteTimeSpan);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _generation++;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
