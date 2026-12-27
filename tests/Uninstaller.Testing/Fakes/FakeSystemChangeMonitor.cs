using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Scripted <see cref="ISystemChangeMonitor"/>: tests raise signals and breaks by hand; disposals are counted.</summary>
public sealed class FakeSystemChangeMonitor : ISystemChangeMonitor
{
    private readonly Lock _gate = new();
    private readonly List<Sub> _subs = [];
    private int _subscribeCalls;
    private int _disposed;

    private sealed class Sub(WatchTarget target, Action onChanged, Action<Exception> onBroken, FakeSystemChangeMonitor owner) : IDisposable
    {
        public WatchTarget Target { get; } = target;

        public Action OnChanged { get; } = onChanged;

        public Action<Exception> OnBroken { get; } = onBroken;

        public bool IsDisposed { get; private set; }

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (IsDisposed)
                {
                    return;
                }

                IsDisposed = true;
            }

            Interlocked.Increment(ref owner._disposed);
        }
    }

    /// <summary>Called for every Subscribe; a non-null result is thrown instead of creating the subscription.</summary>
    public Func<WatchTarget, Exception?>? FailWith { get; set; }

    public int SubscribeCalls => Volatile.Read(ref _subscribeCalls);

    public int DisposedCount => Volatile.Read(ref _disposed);

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _subs.Count(s => !s.IsDisposed);
            }
        }
    }

    public IDisposable Subscribe(WatchTarget target, Action onChanged, Action<Exception> onBroken)
    {
        Interlocked.Increment(ref _subscribeCalls);
        if (FailWith?.Invoke(target) is { } failure)
        {
            throw failure;
        }

        var sub = new Sub(target, onChanged, onBroken, this);
        lock (_gate)
        {
            _subs.Add(sub);
        }

        return sub;
    }

    /// <summary>Signals every live subscription of the target (also disposed ones: a real signal may race the Dispose).</summary>
    public void Raise(WatchTarget target, bool includeDisposed = false)
    {
        foreach (var sub in Subs(target, includeDisposed))
        {
            sub.OnChanged();
        }
    }

    public void Break(WatchTarget target, Exception? error = null)
    {
        foreach (var sub in Subs(target, false))
        {
            sub.OnBroken(error ?? new SystemIoException(IoErrorKind.Other, target.ToString()));
        }
    }

    private List<Sub> Subs(WatchTarget target, bool includeDisposed)
    {
        lock (_gate)
        {
            return [.. _subs.Where(s => s.Target == target && (includeDisposed || !s.IsDisposed))];
        }
    }
}
