using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Size;

/// <summary>
/// F-020: folder sizes of programs without EstimatedSize. Runs after the MSI enricher (it sees the folders MSI found). Publishes a
/// "calculating" patch for every candidate at once, then results in portions (not more often than <c>flushInterval</c>); at most
/// two folders at a time; results are cached in memory by (program, folder) until <see cref="Reset"/> (FR-8); after it the old size
/// stays visible (not "calculating") until the folder is measured again. A size the source itself
/// knows (EstimatedSize, the launcher's size) always wins over a measured one, also over one measured before the source knew it.
/// Register as a singleton: the cache lives in the instance.
/// </summary>
public sealed class ProgramSizeEnricher(
    InstallPathChecker paths,
    SizeFolderResolver resolver,
    FolderSizeCalculator calculator,
    TimeProvider time,
    ILogger<ProgramSizeEnricher> log,
    TimeSpan? flushInterval = null) : IProgramEnricher, IResettableEnricher
{
    private const int MaxParallel = 2;

    private readonly TimeSpan _flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(500);
    private readonly ConcurrentDictionary<string, FolderSize> _cache = new(StringComparer.OrdinalIgnoreCase);

    // Sizes forgotten by Reset, shown while they are measured again: a row without a size would leave "Large" (P-103).
    private readonly ConcurrentDictionary<string, FolderSize> _outdated = new(StringComparer.OrdinalIgnoreCase);

    public string Id => "size";

    void IResettableEnricher.Reset()
    {
        foreach (var (key, size) in _cache)
        {
            _outdated[key] = size;
        }

        _cache.Clear();
    }

    public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(sink);
        return Task.Run(() => RunAsync(current, sink, ct), ct);
    }

    // A patch is applied to freshly merged source data on every snapshot, so a size of the source is seen here (state None).
    private static ProgramPatch Unless(ProgramId id, Func<ProgramData, ProgramData> change) =>
        new(id, d => HasOwnSize(d) ? d : change(d));

    private static bool HasOwnSize(ProgramData data) => data is { SizeBytes: > 0, SizeState: SizeState.None };

    private static ProgramPatch Result(ProgramId id, FolderSize size) =>
        Unless(id, d => d with { SizeBytes = size.Bytes, SizeState = size.Approximate ? SizeState.AtLeast : SizeState.Exact });

    private async Task RunAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        var session = paths.CreateSession();

        // Roots of ALL programs (hidden and system ones too): their folders are not part of anybody else's size.
        var roots = new List<NormalizedPath>();
        foreach (var program in current.Programs)
        {
            if (resolver.NominalRoot(program.Data, session) is { } root)
            {
                roots.Add(root);
            }
        }

        var work = new List<(ProgramId Id, NormalizedPath Folder, string Key)>();
        var first = new List<ProgramPatch>();
        foreach (var program in current.Programs)
        {
            if (sink.Scope is { } scope && !scope.Contains(program.Id.Value))
            {
                continue; // a partial run (ADR-013): other sources are not measured again
            }

            // FR-1: the size of the source (EstimatedSize, the launcher's) wins. Registrations are the unpatched source data: a size with a
            // state in Data was put there by this enricher's earlier run, and the source may have learnt the real one since.
            if (HasOwnSize(program.Data) || program.Registrations.Any(HasOwnSize))
            {
                continue;
            }

            ct.ThrowIfCancellationRequested();
            if (resolver.Resolve(program.Data, session) is not { } folder)
            {
                continue;
            }

            var key = program.Id.Value + "|" + folder.Value;
            if (_cache.TryGetValue(key, out var known))
            {
                first.Add(Result(program.Id, known));
            }
            else
            {
                first.Add(_outdated.TryGetValue(key, out var old)
                    ? Result(program.Id, old)
                    : Unless(program.Id, d => d with { SizeState = SizeState.Calculating }));
                work.Add((program.Id, folder, key));
            }
        }

        if (first.Count > 0)
        {
            sink.Submit(first);
        }

        if (work.Count == 0)
        {
            return;
        }

        var queue = new ConcurrentQueue<ProgramPatch>();
        using var stopFlushing = new CancellationTokenSource();
        using var flushToken = CancellationTokenSource.CreateLinkedTokenSource(ct, stopFlushing.Token);
        var flusher = FlushLoopAsync(queue, sink, flushToken.Token);
        try
        {
            await Parallel.ForEachAsync(
                work,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct },
                (item, token) => new ValueTask(Task.Run(() => Measure(item.Id, item.Folder, item.Key, roots, queue, token), token))).ConfigureAwait(false);
        }
        finally
        {
            await stopFlushing.CancelAsync().ConfigureAwait(false);
            try
            {
                await flusher.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // the flush loop ends by cancellation
            }
        }

        ct.ThrowIfCancellationRequested();
        Flush(queue, sink);
    }

    private void Measure(ProgramId id, NormalizedPath folder, string key, List<NormalizedPath> roots, ConcurrentQueue<ProgramPatch> queue, CancellationToken ct)
    {
        try
        {
            var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var other in roots)
            {
                if (other.IsDescendantOf(folder))
                {
                    skip.Add(other.Value);
                }
            }

            // Nothing in the folder yet (an installation in progress) is "unknown", not "0 bytes", and is not remembered.
            if (calculator.Calculate(folder, skip, ct) is { Bytes: > 0 } size)
            {
                _cache[key] = size;
                _outdated.TryRemove(key, out _);
                queue.Enqueue(Result(id, size));
            }
            else
            {
                _outdated.TryRemove(key, out _);
                queue.Enqueue(new ProgramPatch(id, d => d)); // unknown: replaces "calculating" or the outdated size
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogError(e, "Size of {Folder} could not be calculated; it stays unknown.", folder.Value);
            _outdated.TryRemove(key, out _);
            queue.Enqueue(new ProgramPatch(id, d => d));
        }
    }

    private async Task FlushLoopAsync(ConcurrentQueue<ProgramPatch> queue, IPatchSink sink, CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(_flushInterval, time, ct).ConfigureAwait(false);
            Flush(queue, sink);
        }
    }

    private static void Flush(ConcurrentQueue<ProgramPatch> queue, IPatchSink sink)
    {
        var batch = new List<ProgramPatch>();
        while (queue.TryDequeue(out var patch))
        {
            batch.Add(patch);
        }

        if (batch.Count > 0)
        {
            sink.Submit(batch);
        }
    }
}
