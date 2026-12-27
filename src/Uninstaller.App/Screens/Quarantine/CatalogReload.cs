using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Refresh;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>F-043 FR-8: loads the program catalog again before a restore is repeated (S-05 refuses files while it is not loaded).</summary>
public interface ICatalogReload
{
    /// <summary>True — the catalog is loaded (all sources) when the call ends; false — it still is not (a source failed, or it took too long).
    /// Cancellation is an <see cref="OperationCanceledException"/>.</summary>
    Task<bool> EnsureLoadedAsync(CancellationToken cancellationToken);
}

/// <summary>Asks the single owner of catalog runs (ADR-013) for a full re-read and waits until all the sources are read.</summary>
public sealed class CatalogReload(ProgramCatalog catalog, CatalogRefreshCoordinator coordinator) : ICatalogReload
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    public async Task<bool> EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (IsLoaded(catalog.Current))
        {
            return true;
        }

        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnRefreshingChanged(object? sender, EventArgs e)
        {
            if (!coordinator.IsRefreshing)
            {
                read.TrySetResult();
            }
        }

        coordinator.IsRefreshingChanged += OnRefreshingChanged; // subscribed first: the end of the read cannot be missed
        try
        {
            coordinator.RefreshAll(); // false: a full read is running already, its end is the one to wait for
            OnRefreshingChanged(this, EventArgs.Empty);
            await read.Task.WaitAsync(Timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            // fall through: the answer is the state of the catalog now
        }
        finally
        {
            coordinator.IsRefreshingChanged -= OnRefreshingChanged;
        }

        return IsLoaded(catalog.Current);
    }

    // The same condition as RestoreExecutor's: a snapshot exists and no source is missing or failed.
    private static bool IsLoaded(CatalogSnapshot snapshot) => snapshot.Version != 0 && snapshot.Sources.Values.All(s => s.State == SourceState.Loaded);
}
