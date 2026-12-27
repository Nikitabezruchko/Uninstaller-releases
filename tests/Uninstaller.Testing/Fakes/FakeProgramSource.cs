using Uninstaller.Core.Programs;

namespace Uninstaller.Testing.Fakes;

/// <summary>Controllable <see cref="IProgramSource"/>: ready records, an exception, or a gate that holds the answer until released.</summary>
public sealed class FakeProgramSource(string id) : IProgramSource
{
    private readonly Lock _gate = new();
    private TaskCompletionSource? _hold;
    private int _reads;

    public string Id { get; } = id;

    public IReadOnlyList<ProgramRecord> Records { get; set; } = [];

    public SourceStatus Status { get; set; } = new(SourceState.Loaded, null);

    /// <summary>Thrown by the next and every following read while set.</summary>
    public Exception? Failure { get; set; }

    public int ReadCount => Volatile.Read(ref _reads);

    /// <summary>The next reads wait until <see cref="Release"/>.</summary>
    public void Hold()
    {
        lock (_gate)
        {
            _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Release()
    {
        lock (_gate)
        {
            _hold?.TrySetResult();
        }
    }

    public async Task<SourceReadResult> ReadAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _reads);
        Task? hold;
        lock (_gate)
        {
            hold = _hold?.Task;
        }

        if (hold is not null)
        {
            await hold.WaitAsync(ct).ConfigureAwait(false);
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        return new SourceReadResult(Records, Status);
    }
}
