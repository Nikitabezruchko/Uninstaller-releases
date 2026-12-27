namespace Uninstaller.Core.Abstractions;

/// <summary>The end of a removal request. <paramref name="ErrorCode"/> is the system HRESULT when Windows gave one.</summary>
public sealed record PackageRemoval(bool Succeeded, int? ErrorCode);

/// <summary>The token was cancelled before the request reached Windows: nothing was sent (F-046 FR-3).</summary>
public sealed class PackageRemovalNotSentException(CancellationToken ct) : OperationCanceledException(ct);

/// <summary>
/// F-046: the only change the application makes to Store packages (kept apart from the read-only
/// <see cref="IPackageManager"/>, ADR-011 p.5). There is deliberately no way to name another user, all users or the
/// provisioned packages (F-046 FR-1).
/// </summary>
public interface IPackageRemover
{
    /// <summary>Asks Windows to remove the package <paramref name="fullName"/> for the process user. A sent request is never
    /// cancelled: <paramref name="ct"/> only stops waiting for it. A token cancelled before sending gives
    /// <see cref="PackageRemovalNotSentException"/>.</summary>
    Task<PackageRemoval> RemoveForCurrentUserAsync(string fullName, CancellationToken ct);
}
