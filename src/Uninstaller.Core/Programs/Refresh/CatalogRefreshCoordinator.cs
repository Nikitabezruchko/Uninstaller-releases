using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Programs.Store;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Programs.Refresh;

/// <summary>
/// F-026 / ADR-013: the single owner of <see cref="ProgramCatalog.RefreshAsync"/> runs — the first load, system change signals
/// (debounced per source), F5/"Retry" and the auto-refresh setting. At most one run is active: until its sources are read newer
/// requests only accumulate (a second full one is refused); after that a newer request cancels it and the sources of the cancelled run are merged
/// into the next one (null = all). Callers never wait for a run. All state is under one lock; handles are disposed outside it.
/// </summary>
public sealed class CatalogRefreshCoordinator(
    ProgramCatalog catalog,
    ISystemChangeMonitor monitor,
    ISettingsStore settings,
    TimeProvider time,
    ILogger<CatalogRefreshCoordinator> log,
    RefreshTimings? timings = null) : IDisposable
{
    private readonly RefreshTimings _timings = timings ?? RefreshTimings.Default;
    private readonly Lock _gate = new();
    private readonly Dictionary<WatchTarget, Watch> _watches = [];
    private readonly Dictionary<WatchTarget, int> _failures = [];
    private readonly Dictionary<string, Debounce> _debounces = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _toDispose = [];
    private readonly HashSet<string> _pendingIds = new(StringComparer.Ordinal);
    private bool _pendingAll;
    private bool _hasPending;
    private Run? _run;
    private bool _started;
    private bool _disposed;
    private bool _autoRefresh = true;
    private bool _attachPending;

    private sealed class Watch(WatchTarget target)
    {
        public WatchTarget Target { get; } = target;

        public IDisposable? Handle { get; set; }

        public bool Broken { get; set; }

        public ITimer? Retry { get; set; }

        public bool EverAttached { get; set; }
    }

    private sealed class Debounce(DateTimeOffset firstSignal)
    {
        public DateTimeOffset FirstSignal { get; } = firstSignal;

        public DateTimeOffset Deadline { get; set; }

        public ITimer? Timer { get; set; }
    }

    private sealed class Run(IReadOnlySet<string>? ids)
    {
        public IReadOnlySet<string>? Ids { get; } = ids;

        public CancellationTokenSource Cts { get; } = new();

        public bool SourcesRead { get; set; }
    }

    /// <summary>A full re-read is asked for and its sources are not read yet (the F5 indicator).</summary>
    public bool IsRefreshing
    {
        get
        {
            lock (_gate)
            {
                return IsRefreshingCore;
            }
        }
    }

    /// <summary>A run (any) is active (tests).</summary>
    internal bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _run is not null;
            }
        }
    }

    /// <summary>Raised on a pool thread.</summary>
    public event EventHandler? IsRefreshingChanged;

    private bool IsRefreshingCore => _pendingAll || _run is { Ids: null, SourcesRead: false };

    /// <summary>Does not block: subscribes (when the setting is on) and requests the first full load.</summary>
    public void Start() => Locked(() =>
    {
        if (_started || _disposed)
        {
            return;
        }

        _started = true;
        settings.Changed += OnSettingsChanged;
        _autoRefresh = ReadAutoRefresh();
        if (_autoRefresh)
        {
            _attachPending = true;
            _ = Task.Run(() => Locked(() =>
            {
                // Subscribing opens registry keys and activates WinRT: not on the caller's (UI) thread (R1-2).
                if (_attachPending && !_disposed && _autoRefresh)
                {
                    AttachAll();
                }

                _attachPending = false;
            }));
        }

        Request(null);
    });

    /// <summary>F5 / "Retry": a full re-read, after the background read of a single source if there is one. False — ignored: see <see cref="IsRefreshing"/>.</summary>
    public bool RefreshAll()
    {
        var accepted = false;
        Locked(() =>
        {
            if (_disposed || IsRefreshingCore)
            {
                return;
            }

            accepted = true;
            catalog.ForgetMeasurements();
            Request(null);
        });
        return accepted;
    }

    public void Dispose() => Locked(() =>
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        settings.Changed -= OnSettingsChanged;
        DetachAll();
        _run?.Cts.Cancel();
    });

    private void Locked(Action action)
    {
        bool before;
        bool after;
        List<IDisposable> dispose;
        lock (_gate)
        {
            before = IsRefreshingCore;
            action();
            after = IsRefreshingCore;
            dispose = [.. _toDispose];
            _toDispose.Clear();
        }

        foreach (var item in dispose)
        {
            try
            {
                item.Dispose();
            }
            catch (Exception e)
            {
                log.LogDebug(e, "Releasing a subscription or timer failed.");
            }
        }

        if (before != after)
        {
            IsRefreshingChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool ReadAutoRefresh()
    {
        try
        {
            return settings.Current.AutoRefresh;
        }
        catch (InvalidOperationException)
        {
            return true; // settings not loaded yet: the default of F-004
        }
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e) => Locked(() =>
    {
        if (_disposed || !_started || e.Current.AutoRefresh == _autoRefresh)
        {
            return;
        }

        _autoRefresh = e.Current.AutoRefresh;
        _attachPending = false;
        if (_autoRefresh)
        {
            AttachAll();
            Request(null); // changes made while it was off are not lost (FR-7)
        }
        else
        {
            DetachAll();
            _hasPending = false;
            _pendingAll = false;
            _pendingIds.Clear();
        }
    });

    // ---- subscriptions (under the lock) ----

    private void AttachAll()
    {
        foreach (var target in Enum.GetValues<WatchTarget>())
        {
            _failures[target] = 0;
            var watch = new Watch(target);
            _watches[target] = watch;
            TryAttach(watch);
        }
    }

    private void DetachAll()
    {
        foreach (var watch in _watches.Values)
        {
            Release(watch);
        }

        _watches.Clear();
        foreach (var debounce in _debounces.Values)
        {
            if (debounce.Timer is { } timer)
            {
                _toDispose.Add(timer);
            }
        }

        _debounces.Clear();
    }

    private void Release(Watch watch)
    {
        watch.Broken = true;
        if (watch.Handle is { } handle)
        {
            _toDispose.Add(handle);
            watch.Handle = null;
        }

        if (watch.Retry is { } retry)
        {
            _toDispose.Add(retry);
            watch.Retry = null;
        }
    }

    private bool IsCurrent(Watch watch) => !_disposed && _watches.TryGetValue(watch.Target, out var current) && ReferenceEquals(current, watch);

    private void TryAttach(Watch watch)
    {
        watch.Broken = false;
        try
        {
            var handle = monitor.Subscribe(watch.Target, () => OnSignal(watch), error => OnBroken(watch, error));
            if (watch.Broken || !IsCurrent(watch))
            {
                _toDispose.Add(handle);
            }
            else
            {
                watch.Handle = handle;
                watch.EverAttached = true;
                _failures[watch.Target] = 0; // consecutive failures only (FR-9, R1-3)
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Fail(watch, e);
        }
    }

    private void OnBroken(Watch watch, Exception error) => Locked(() =>
    {
        if (!IsCurrent(watch) || watch.Broken)
        {
            return;
        }

        if (watch.Handle is { } handle)
        {
            _toDispose.Add(handle);
            watch.Handle = null;
        }

        Fail(watch, error);
    });

    private void Fail(Watch watch, Exception error)
    {
        watch.Broken = true;
        var failures = _failures.GetValueOrDefault(watch.Target) + 1;
        _failures[watch.Target] = failures;
        if (failures > _timings.MaxRetries)
        {
            log.LogWarning(error, "Watching {Target} failed {Count} times in a row; it stays off until restart or until the setting is toggled.", watch.Target, failures);
            return;
        }

        log.LogWarning(error, "Watching {Target} failed; trying again in {Delay}.", watch.Target, _timings.RetryDelay);
        watch.Retry = time.CreateTimer(_ => Retry(watch), null, _timings.RetryDelay, Timeout.InfiniteTimeSpan);
    }

    private void Retry(Watch watch) => Locked(() =>
    {
        if (!IsCurrent(watch))
        {
            return;
        }

        if (watch.Retry is { } timer)
        {
            _toDispose.Add(timer);
            watch.Retry = null;
        }

        TryAttach(watch);
        if (watch.Handle is not null)
        {
            RequestFor(watch.Target); // what changed while the watch was dead
        }
    });

    // ---- signals (under the lock) ----

    private static string SourceOf(WatchTarget target) => target == WatchTarget.StorePackages ? StoreProgramSource.SourceId : RegistryProgramSource.SourceId;

    private void OnSignal(Watch watch) => Locked(() =>
    {
        if (!IsCurrent(watch) || watch.Broken)
        {
            return;
        }

        _failures[watch.Target] = 0;
        var source = SourceOf(watch.Target);
        var now = time.GetUtcNow();
        if (!_debounces.TryGetValue(source, out var debounce))
        {
            debounce = new Debounce(now);
            _debounces[source] = debounce;
        }

        // After the last signal wait Debounce, but never later than MaxWait after the first one of the burst (FR-3).
        var wait = TimeSpan.FromTicks(Math.Min(_timings.Debounce.Ticks, (debounce.FirstSignal + _timings.MaxWait - now).Ticks));
        if (wait < TimeSpan.Zero)
        {
            wait = TimeSpan.Zero;
        }

        debounce.Deadline = now + wait;
        if (debounce.Timer is { } timer)
        {
            timer.Change(wait, Timeout.InfiniteTimeSpan);
        }
        else
        {
            debounce.Timer = time.CreateTimer(_ => OnDebounced(source, debounce), null, wait, Timeout.InfiniteTimeSpan);
        }
    });

    private void OnDebounced(string source, Debounce debounce) => Locked(() =>
    {
        if (_disposed || !_debounces.TryGetValue(source, out var current) || !ReferenceEquals(current, debounce))
        {
            return; // switched off
        }

        var remaining = debounce.Deadline - time.GetUtcNow();
        if (remaining > TimeSpan.Zero)
        {
            // Fired early (a real timer has a coarse clock) or re-armed by a later signal: wait for the rest, never drop the read (R1-1).
            debounce.Timer?.Change(remaining, Timeout.InfiniteTimeSpan);
            return;
        }

        _debounces.Remove(source);
        if (debounce.Timer is { } timer)
        {
            _toDispose.Add(timer);
        }

        Request(new HashSet<string> { source });
    });

    private void RequestFor(WatchTarget target) => Request(new HashSet<string> { SourceOf(target) });

    // ---- the single executor (under the lock) ----

    private void Request(IReadOnlySet<string>? ids)
    {
        if (_disposed)
        {
            return;
        }

        _hasPending = true;
        if (ids is null)
        {
            _pendingAll = true;
            _pendingIds.Clear();
        }
        else if (!_pendingAll)
        {
            _pendingIds.UnionWith(ids);
        }

        Pump();
    }

    private void Pump()
    {
        if (_disposed || !_hasPending)
        {
            return;
        }

        if (_run is null)
        {
            IReadOnlySet<string>? ids = _pendingAll ? null : new HashSet<string>(_pendingIds, StringComparer.Ordinal);
            _hasPending = false;
            _pendingAll = false;
            _pendingIds.Clear();
            var run = new Run(ids);
            _run = run;
            _ = RunAsync(run);
        }
        else if (_run.SourcesRead)
        {
            _run.Cts.Cancel(); // the finished run hands its sources back and the next run starts (ADR-013 p.3)
        }
    }

    private async Task RunAsync(Run run)
    {
        var canceled = false;
        try
        {
            await catalog.RefreshAsync(run.Ids, run.Cts.Token, () => Locked(() =>
            {
                if (ReferenceEquals(_run, run))
                {
                    run.SourcesRead = true;
                    Pump();
                }
            })).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true; // quiet: a newer request or Dispose cancelled it
        }
        catch (Exception e)
        {
            log.LogError(e, "Refreshing the program catalog failed; the previous snapshot stays.");
        }

        Locked(() =>
        {
            run.Cts.Dispose();
            if (!ReferenceEquals(_run, run))
            {
                return;
            }

            _run = null;
            if (canceled && !_disposed)
            {
                // The cancelled run's sources are read again together with the newer request.
                _hasPending = true;
                if (run.Ids is null)
                {
                    _pendingAll = true;
                    _pendingIds.Clear();
                }
                else if (!_pendingAll)
                {
                    _pendingIds.UnionWith(run.Ids);
                }
            }

            Pump();
        });
    }
}
