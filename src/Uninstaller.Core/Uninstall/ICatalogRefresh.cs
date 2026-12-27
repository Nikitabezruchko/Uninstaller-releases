using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-054 FR-8, FR-13: a fresh catalog snapshot for rebuilding the foreign-install index (S-05/S-14).</summary>
public interface ICatalogRefresh
{
    /// <exception cref="CatalogRefreshException">The snapshot could not be refreshed or a source is not fully loaded (fail-closed).</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    Task<CatalogSnapshot> RefreshAsync(CancellationToken ct);
}

/// <summary>A fresh, fully loaded catalog snapshot is not available.</summary>
public sealed class CatalogRefreshException : Exception
{
    public CatalogRefreshException()
    {
    }

    public CatalogRefreshException(string message)
        : base(message)
    {
    }

    public CatalogRefreshException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
