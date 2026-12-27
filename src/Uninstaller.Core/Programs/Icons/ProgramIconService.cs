using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Programs.Icons;

/// <summary>
/// F-021: icons by program data. In-memory LRU cache (including "no icon"), one extraction per key (concurrent requests share it),
/// at most <c>parallelism</c> extractions at a time, a request cancelled before its extraction started never extracts. Nothing here
/// touches the catalog (ADR-012): an icon cannot change a program. Thread-safe.
/// </summary>
public sealed class ProgramIconService(
    IconSourceResolver resolver, IIconExtractor extractor, ILogger<ProgramIconService> log, int capacity = ProgramIconService.DefaultCapacity, int parallelism = 4)
{
    public const int DefaultCapacity = 2000;

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _slots = new(parallelism, parallelism);
    private readonly Dictionary<CacheKey, LinkedListNode<CacheItem>> _cache = [];
    private readonly LinkedList<CacheItem> _order = new(); // first = most recently used
    private readonly Dictionary<CacheKey, Entry> _inFlight = [];
    private readonly Dictionary<(string?, RegText?, RegText?, RegText?, string?), IconSource?> _resolved = [];

    /// <summary>Entries of the cache (tests).</summary>
    public int CacheCount
    {
        get
        {
            lock (_gate)
            {
                return _cache.Count;
            }
        }
    }

    /// <summary>The icon, or null (no source, no icon, any failure). Only <see cref="OperationCanceledException"/> escapes.</summary>
    public async Task<IconData?> GetAsync(ProgramData data, int pixelSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        ct.ThrowIfCancellationRequested();

        // The resolver asks the file system: never on the caller's (UI) thread.
        var source = await Task.Run(() => CachedResolve(data), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (source is not { } resolved)
        {
            return null;
        }

        var key = new CacheKey(resolved.Key, resolved.Version, pixelSize);
        Entry entry;
        var created = false;
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _order.Remove(node);
                _order.AddFirst(node);
                return node.Value.Data;
            }

            if (!_inFlight.TryGetValue(key, out entry!) || entry.Abandoned)
            {
                entry = new Entry();
                _inFlight[key] = entry;
                created = true;
            }

            entry.Waiters++;
        }

        // The cancellation reaches the entry on the cancelling thread, before Cancel() returns: an abandoned request is gone before a free slot can pick it up.
        var waiter = new Waiter(this, entry);
        await using var registration = ct.Register(static w => ((Waiter)w!).Leave(cancelled: true), waiter).ConfigureAwait(false);

        // Only after the subscription (BUG-M7-06): otherwise the extraction could start before a cancellation can reach the entry.
        if (created)
        {
            _ = Task.Run(() => RunAsync(key, resolved, entry));
        }

        try
        {
            return await entry.Result.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            // WaitAsync's own cancellation handler runs before ours and may resume here, inside Cancel(): leaving as "not cancelled"
            // would win over our handler and keep an abandoned extraction queued (BUG-M7-06).
            waiter.Leave(cancelled: ct.IsCancellationRequested);
        }
    }

    // Resolving asks the file system; the answer depends only on these fields, so a row scrolled in again does not repeat it.
    private IconSource? CachedResolve(ProgramData data)
    {
        var key = (data.LogoPath, data.DisplayIcon, data.UninstallString, data.InstallLocation, data.Version);
        lock (_gate)
        {
            if (_resolved.TryGetValue(key, out var known))
            {
                return known;
            }
        }

        var source = SafeResolve(data);
        lock (_gate)
        {
            if (_resolved.Count >= 2 * capacity)
            {
                _resolved.Clear();
            }

            _resolved[key] = source;
        }

        return source;
    }

    private IconSource? SafeResolve(ProgramData data)
    {
        try
        {
            return resolver.Resolve(data);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogDebug(e, "Icon source of a program could not be resolved.");
            return null;
        }
    }

    private async Task RunAsync(CacheKey key, IconSource source, Entry entry)
    {
        try
        {
            await _slots.WaitAsync(entry.Cancel.Token).ConfigureAwait(false);
            IconData? data = null;
            try
            {
                lock (_gate)
                {
                    if (entry.Abandoned)
                    {
                        throw new OperationCanceledException(entry.Cancel.Token);
                    }

                    entry.Started = true;
                }

                data = Extract(source, key.PixelSize);
            }
            finally
            {
                _slots.Release();
            }

            lock (_gate)
            {
                Store(key, data);
                _inFlight.Remove(key);
            }

            entry.Result.TrySetResult(data);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _inFlight.Remove(key);
                }
            }

            entry.Result.TrySetCanceled();
        }
    }

    private IconData? Extract(IconSource source, int pixelSize)
    {
        try
        {
            return source.Key.Kind == IconSourceKind.PackageLogo
                ? extractor.ReadImageFile(source.Key.Path, pixelSize)
                : extractor.ExtractFromFile(source.Key.Path, source.Key.Index, pixelSize);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogDebug(e, "Icon of {Path} ({Index}) could not be extracted; the placeholder stays.", source.Key.Path, source.Key.Index);
            return null; // the negative result is cached too (F-021 FR-7, FR-10)
        }
    }

    // Caller holds the lock.
    private void Store(CacheKey key, IconData? data)
    {
        if (_cache.Remove(key, out var old))
        {
            _order.Remove(old);
        }

        _cache[key] = _order.AddFirst(new CacheItem(key, data));
        while (_cache.Count > capacity)
        {
            var last = _order.Last!;
            _order.RemoveLast();
            _cache.Remove(last.Value.Key);
        }
    }

    private readonly record struct CacheKey(IconKey Source, string Version, int PixelSize);

    private sealed record CacheItem(CacheKey Key, IconData? Data);

    private sealed class Waiter(ProgramIconService owner, Entry entry)
    {
        private bool _left; // guarded by the owner's lock

        /// <summary>The request stops waiting (done, failed or cancelled). The last one to leave a not yet started extraction cancels it.</summary>
        public void Leave(bool cancelled)
        {
            var abandon = false;
            lock (owner._gate)
            {
                if (_left)
                {
                    return;
                }

                _left = true;
                entry.Waiters--;
                if (cancelled && entry.Waiters == 0 && !entry.Started)
                {
                    entry.Abandoned = true; // nobody waits and the extraction has not begun: it never will
                    abandon = true;
                }
            }

            if (abandon)
            {
                entry.Cancel.Cancel();
            }
        }
    }

    private sealed class Entry
    {
        public TaskCompletionSource<IconData?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationTokenSource Cancel { get; } = new();

        public int Waiters { get; set; }

        public bool Started { get; set; }

        public bool Abandoned { get; set; }
    }
}
