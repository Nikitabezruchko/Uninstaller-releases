using Uninstaller.Core.Abstractions;
using Windows.Management.Deployment;

namespace Uninstaller.Platform.Packages;

/// <summary>
/// F-046: RemovePackageAsync for the process user is the only call — no removal options, nothing for all users and nothing
/// for provisioned packages. The deployment is never cancelled: the token only stops waiting.
/// </summary>
internal sealed class WindowsPackageRemover : IPackageRemover
{
    public async Task<PackageRemoval> RemoveForCurrentUserAsync(string fullName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullName);
        if (ct.IsCancellationRequested)
        {
            throw new PackageRemovalNotSentException(ct);
        }

        try
        {
            var request = new PackageManager().RemovePackageAsync(fullName).AsTask();
            _ = request.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // observed when nobody waits any more
            var result = await request.WaitAsync(ct).ConfigureAwait(false);
            var code = result.ExtendedErrorCode?.HResult ?? 0;
            return new PackageRemoval(code == 0, code == 0 ? null : code);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new PackageRemoval(false, e.HResult);
        }
    }
}
