using System.Collections.Concurrent;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>One call to <see cref="FakeIconExtractor"/>. Kind: "file" or "image".</summary>
public sealed record IconCall(string Kind, string Path, int Index, int PixelSize, int ThreadId);

/// <summary>
/// Controllable <see cref="IIconExtractor"/> (S-17: no real file is read): a journal of calls (path, index, size, thread),
/// a gate that holds calls until released, failures, and the peak number of simultaneous calls.
/// </summary>
public sealed class FakeIconExtractor : IIconExtractor
{
    private readonly ConcurrentQueue<IconCall> _calls = new();
    private readonly ConcurrentDictionary<(string Path, int Index), IconData?> _results = new();
    private readonly Lock _gate = new();
    private ManualResetEventSlim? _hold;
    private int _running;
    private int _peak;

    public IReadOnlyList<IconCall> Calls => [.. _calls];

    public int PeakConcurrency => Volatile.Read(ref _peak);

    /// <summary>Thrown by every call while set.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Calls started so far (also those that wait at the gate).</summary>
    public int Started => _calls.Count;

    /// <summary>The icon returned for a path/index; "null" is a valid answer ("no such icon"). Unset paths get a 1x1 icon.</summary>
    public FakeIconExtractor Returns(string path, int index, IconData? data)
    {
        _results[(path, index)] = data;
        return this;
    }

    /// <summary>The next calls block until <see cref="Release"/>.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _hold = new ManualResetEventSlim(false);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.Set();
        }
    }

    public IconData? ExtractFromFile(string path, int resourceIndex, int pixelSize) => Run("file", path, resourceIndex, pixelSize);

    public IconData? ReadImageFile(string path, int pixelSize) => Run("image", path, 0, pixelSize);

    private IconData? Run(string kind, string path, int index, int pixelSize)
    {
        _calls.Enqueue(new IconCall(kind, path, index, pixelSize, Environment.CurrentManagedThreadId));
        var now = Interlocked.Increment(ref _running);
        int seen;
        do
        {
            seen = Volatile.Read(ref _peak);
        }
        while (now > seen && Interlocked.CompareExchange(ref _peak, now, seen) != seen);

        try
        {
            ManualResetEventSlim? hold;
            lock (_gate)
            {
                hold = _hold;
            }

            hold?.Wait(TimeSpan.FromSeconds(30));
            if (Failure is { } failure)
            {
                throw failure;
            }

            return _results.TryGetValue((path, index), out var data) ? data : Default;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    private static IconData Default => new(IconFormat.Bgra32, [0, 0, 255, 255], 1, 1);
}
