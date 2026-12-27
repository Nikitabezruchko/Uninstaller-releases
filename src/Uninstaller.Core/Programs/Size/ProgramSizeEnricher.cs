using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Paths;

namespace Uninstaller.Core.Programs.Size;

/// <summary>
/// F-020: folder sizes of programs without EstimatedSize. Runs after the MSI enricher (it sees the folders MSI found). Publishes a
/// "calculating" patch for every candidate at once, then results in portions (not more often than <c>flushInterval</c>); at most
/// two folders at a time; results are cached in memory by (program, folder) for the life of the application (FR-8).
/// Register as a singleton: the cache lives in the instance.
/// </summary>
public sealed class ProgramSizeEnricher(
    InstallPathChecker paths,
    SizeFolderResolver resolver,
    FolderSizeCalculator calculator,
    TimeProvider time,
    ILogger<ProgramSizeEnricher> log,
    TimeSpan? flushInterval = null) : IProgramEnricher
{
    private const int MaxParallel = 2;

    private readonly TimeSpan _flushInterval = flushInterval ?? TimeSpan.FromMilliseconds(500);
    private readonly ConcurrentDictionary<string, FolderSize> _cache = new(StringComparer.OrdinalIgnoreCase);

    public string Id => "size";

    public Task EnrichAsync(CatalogSnapshot current, IPatchSink sink, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(sink);
        return Task.Run(() => RunAsync(current, sink, ct), ct);
    }

    private static ProgramPatch Result(ProgramId id, FolderSize size) =>
        new(id, d => d with { SizeBytes = size.Bytes, SizeState = size.Approximate ? SizeState.AtLeast : SizeState.Exact });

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

            // FR-1: EstimatedSize wins. A size with a state was put there by this enricher's earlier run (its patch is in the snapshot): measure again.
            if (program.Data is { SizeBytes: > 0, SizeState: SizeState.None })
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
                first.Add(new ProgramPatch(program.Id, d => d with { SizeState = SizeState.Calculating }));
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

            if (calculator.Calculate(folder, skip, ct) is { } size)
            {
                _cache[key] = size;
                queue.Enqueue(Result(id, size));
            }
            else
            {
                queue.Enqueue(new ProgramPatch(id, d => d)); // unknown: replaces "calculating"
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogError(e, "Size of {Folder} could not be calculated; it stays unknown.", folder.Value);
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
