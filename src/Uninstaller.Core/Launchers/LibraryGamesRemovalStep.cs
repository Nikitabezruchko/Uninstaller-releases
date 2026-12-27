using Microsoft.Extensions.Logging;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Launchers;

/// <summary>
/// F-069 FR-6, FR-7: removes the games the user chose, one by one, by the native method of each game (F-068 for launcher games), BEFORE
/// the uninstaller of the launcher. The anchors of all of them were captured earlier (a step runs after the preparation). No questions are
/// asked here; a game whose record is still in the catalog afterwards (a timeout, a refusal, an error) is reported through <see cref="UninstallStepContext.MarkNotRemoved"/>.
/// Cancelling stops the step before the next game; what is already removed stays removed.
/// </summary>
public sealed class LibraryGamesRemovalStep(IEnumerable<INativeUninstallMethod> methods, ICatalogRefresh catalog, ILogger<LibraryGamesRemovalStep> log) : IUninstallStep
{
    public const string StepId = "games";

    private readonly INativeUninstallMethod[] _methods = [.. methods];

    public string Id => StepId;

    public async Task<StepOutcome> RunAsync(UninstallStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var games = context.Targets.Additional;
        if (games.Count == 0)
        {
            return StepOutcome.Skipped;
        }

        foreach (var target in games)
        {
            ct.ThrowIfCancellationRequested(); // between two games only; the one in progress is finished by its method
            // The count of removed games is kept as each one ends (a cancellation in the middle keeps it honest). A failed method is no
            // verdict: FR-7 decides by the record after the step.
            if (await RemoveOneAsync(context, target.Program, ct).ConfigureAwait(false))
            {
                context.MarkRemoved(target.Program);
            }
        }

        // FR-7: the record after the step decides. A failed refresh means nothing can be confirmed: every game counts as not removed.
        try
        {
            var fresh = await catalog.RefreshAsync(ct).ConfigureAwait(false);
            foreach (var target in games)
            {
                if (fresh.Find(target.Program) is null)
                {
                    context.MarkRemoved(target.Program);
                }
                else
                {
                    context.MarkNotRemoved(target.Program);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Library: the catalog could not be refreshed after the games; none of them is confirmed removed.");
            foreach (var target in games)
            {
                context.MarkNotRemoved(target.Program);
            }
        }

        return StepOutcome.Continue;
    }

    private async Task<bool> RemoveOneAsync(UninstallStepContext context, ProgramId id, CancellationToken ct)
    {
        if (context.Snapshot.Find(id) is not { } program)
        {
            return true; // gone already
        }

        try
        {
            foreach (var method in _methods)
            {
                if (!await method.IsAvailableAsync(program, ct).ConfigureAwait(false))
                {
                    continue;
                }

                var result = await method.RunAsync(program, null, ct).ConfigureAwait(false);
                log.LogInformation("Library: the game {Program} ended with {Outcome}.", id, result.Outcome);
                return result.Outcome is NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired or NativeOutcome.AlreadyRemoved;
            }

            log.LogWarning("Library: no uninstall method for the game {Program}.", id);
            return false;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            log.LogError(e, "Library: removing the game {Program} failed.", id);
            return false;
        }
    }
}
