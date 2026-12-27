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

/// <summary>Asks the single owner of catalog runs (ADR-013) for a re-read and waits until a settled snapshot (no source loading) is published.</summary>
public sealed class CatalogReload(ProgramCatalog catalog, CatalogRefreshCoordinator coordinator) : ICatalogReload
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    public async Task<bool> EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (IsLoaded(catalog.Current))
        {
            return true;
        }

        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long startVersion = long.MaxValue; // until the request is made no snapshot counts as "ours"
        bool Done()
        {
            var current = catalog.Current;
            return current.Version > startVersion && !current.Sources.Values.Any(s => s.State == SourceState.Loading);
        }

        void OnChanged(object? sender, CatalogChangedEventArgs e)
        {
            if (Done())
            {
                settled.TrySetResult();
            }
        }

        catalog.Changed += OnChanged; // subscribed first: a snapshot published right after the request cannot be missed
        try
        {
            startVersion = catalog.Current.Version;
            coordinator.RefreshAll(); // false: the sources of an active run are being read — that run publishes the snapshot we wait for
            if (Done())
            {
                settled.TrySetResult();
            }

            await settled.Task.WaitAsync(Timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            // fall through: the answer is the state of the catalog now
        }
        finally
        {
            catalog.Changed -= OnChanged;
        }

        return IsLoaded(catalog.Current);
    }

    // The same condition as RestoreExecutor's: a snapshot exists and no source is missing or failed.
    private static bool IsLoaded(CatalogSnapshot snapshot) => snapshot.Version != 0 && snapshot.Sources.Values.All(s => s.State == SourceState.Loaded);
}
