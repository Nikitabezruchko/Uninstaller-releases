using Microsoft.Extensions.Logging;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>
/// F-054: re-reads all sources of <see cref="ProgramCatalog"/> and returns the snapshot published once they are read (P-19 decision 3:
/// background enrichers are not awaited). Fail-closed like <c>RestoreExecutor</c>: an empty catalog or any source that is not
/// Loaded is an exception.
/// </summary>
public sealed class ProgramCatalogRefresh(ProgramCatalog catalog, ILogger<ProgramCatalogRefresh> log) : ICatalogRefresh
{
    public async Task<CatalogSnapshot> RefreshAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CatalogSnapshot snapshot;
        try
        {
            snapshot = await catalog.RefreshOwnersAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogError(ex, "Failed to refresh ownership data.");
            throw new CatalogRefreshException("The program catalog could not be refreshed.", ex);
        }

        // F-018 keeps the list usable on MSI query failures. For ownership checks a missing
        // MSI install location could hide a foreign root, even if every source is Loaded.
        if (snapshot.Version == 0 || snapshot.Sources.Values.Any(s => s.State != SourceState.Loaded)
            || snapshot.Programs.Any(p => p.Data is { InstallerType: InstallerType.Msi, MsiState: MsiRegistration.NotChecked }))
        {
            throw new CatalogRefreshException("The program catalog is not fully loaded.");
        }

        return snapshot;
    }
}
