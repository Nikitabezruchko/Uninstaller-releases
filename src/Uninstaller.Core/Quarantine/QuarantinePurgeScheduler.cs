using Microsoft.Extensions.Logging;

namespace Uninstaller.Core.Quarantine;

/// <summary>
/// F-041 FR-1: the age purge runs in the background after the startup reconciliation, then every 24 hours of the app's work.
/// Never blocks the UI, never faults; <see cref="Dispose"/> cancels it (between items).
/// </summary>
public sealed class QuarantinePurgeScheduler(IQuarantineStore store, TimeProvider time, ILogger<QuarantinePurgeScheduler> logger) : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    private readonly CancellationTokenSource _cts = new();
    private int _started;

    /// <summary>Starts the loop once; later calls do nothing. The returned task ends when the scheduler is disposed.</summary>
    public Task Start() => Interlocked.Exchange(ref _started, 1) == 0 ? Task.Run(RunAsync) : Task.CompletedTask;

    public void Dispose() => _cts.Cancel();

    private async Task RunAsync()
    {
        var token = _cts.Token;
        try
        {
            // FR-1: nothing is purged before the reconciliation has finished (it never faults).
            await store.ReconcileAsync().WaitAsync(token).ConfigureAwait(false);
            // P-77: once per start, before the age purge. Stopped = purges cannot be recorded: the first run is skipped.
            var skip = await store.PurgeAfterRebootAsync(token).ConfigureAwait(false) is { Stopped: true };
            using var timer = new PeriodicTimer(Interval, time);
            do
            {
                if (!skip)
                {
                    await store.PurgeExpiredAsync(token).ConfigureAwait(false);
                    await store.PurgeOverLimitAsync(token).ConfigureAwait(false); // F-042 FR-1: right after the age purge
                }

                skip = false;
            }
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // the app is closing
        }
#pragma warning disable CA1031 // Fire-and-forget loop: any failure is logged, the app goes on.
        catch (Exception e)
#pragma warning restore CA1031
        {
            logger.LogError(e, "Quarantine: the purge scheduler stopped: {Reason}", e.Message);
        }
    }
}
