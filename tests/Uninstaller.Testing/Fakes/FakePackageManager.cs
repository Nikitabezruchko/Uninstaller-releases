using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>Controllable read-only <see cref="IPackageManager"/>: scripted entries, an exception, a gate, a journal of calls.</summary>
public sealed class FakePackageManager : IPackageManager
{
    private readonly Lock _gate = new();
    private readonly List<string> _calls = [];
    private TaskCompletionSource? _hold;

    public IReadOnlyList<PackageEntry> Entries { get; set; } = [];

    public Exception? Failure { get; set; }

    public ISet<string> Blocked { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public Exception? BlockedFailure { get; set; }

    public Task<bool> GetIsRemovalBlockedAsync(string familyName, CancellationToken ct) =>
        BlockedFailure is { } failure ? Task.FromException<bool>(failure) : Task.FromResult(Blocked.Contains(familyName));

    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }
    }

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

    public async Task<IReadOnlyList<PackageEntry>> GetInstalledPackagesAsync(CancellationToken ct)
    {
        Task? hold;
        lock (_gate)
        {
            _calls.Add(nameof(GetInstalledPackagesAsync));
            hold = _hold?.Task;
        }

        if (hold is not null)
        {
            await hold.WaitAsync(ct).ConfigureAwait(false);
        }

        return Failure is { } failure ? throw failure : Entries;
    }
}
