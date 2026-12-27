using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>A removal service that removes nothing: records the requests, answers with <see cref="Result"/>, runs
/// <see cref="OnRemove"/> and can hold the answer until <see cref="Release"/>.</summary>
public sealed class FakePackageRemover : IPackageRemover
{
    private readonly List<string> _requests = [];
    private TaskCompletionSource? _hold;

    public IReadOnlyList<string> Requests => _requests;

    public PackageRemoval Result { get; set; } = new(true, null);

    public Exception? Failure { get; set; }

    public Action<string>? OnRemove { get; set; }

    public void Hold() => _hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => _hold?.TrySetResult();

    public async Task<PackageRemoval> RemoveForCurrentUserAsync(string fullName, CancellationToken ct)
    {
        _requests.Add(fullName);
        OnRemove?.Invoke(fullName);
        if (_hold is { } hold)
        {
            await hold.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        return Failure is { } failure ? throw failure : Result;
    }
}
