using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

/// <summary>F-076 FR-4: the UI of one program of the batch — the questions of F-054 and its events.</summary>
public interface IBatchProgramUi : IUninstallInteraction, IProgress<WorkflowEvent>;

/// <summary>F-076 FR-5: the UI of the common search and removal, with the choice of leftovers.</summary>
public interface IBatchLeftoversUi : IBatchProgramUi
{
    /// <summary>
    /// The leftovers screen (F-059) with the default selection of the search (S-11). The batch never chooses for the user.
    /// null, an empty set, a cancellation or an exception = "do not remove leftovers" (the conservative answer).
    /// </summary>
    Task<IReadOnlySet<FindingId>?> ChooseFindingsAsync(WorkflowScan scan, CancellationToken ct);
}

/// <summary>F-076: what the batch needs from the UI.</summary>
public interface IBatchHost
{
    /// <summary>The UI of the program at <paramref name="index"/> (0-based) of <paramref name="count"/>.</summary>
    IBatchProgramUi Open(InstalledProgram program, int index, int count);

    /// <summary>FR-5: all uninstallers are over; the leftovers of <paramref name="programs"/> are searched together.</summary>
    IBatchLeftoversUi OpenLeftovers(IReadOnlyList<InstalledProgram> programs);

    /// <summary>FR-8. Closing the question (also by cancellation) = <see cref="BatchContinueAnswer.Stop"/>.</summary>
    Task<BatchContinueAnswer> AskContinueAsync(BatchFailure failure, CancellationToken ct);
}

/// <summary>
/// F-076: creates <see cref="BatchRun"/>s — the programs are uninstalled one by one, then the leftovers of all of them are searched, shown and
/// removed together. At most one run at a time.
/// </summary>
public sealed class BatchUninstaller(UninstallWorkflow workflow, ICatalogRefresh catalog, IJournal journal, ILogger<BatchUninstaller> log)
{
    private BatchRun? _active;

    public bool IsActive => Volatile.Read(ref _active) is not null;

    /// <summary>The slot was taken or freed (<see cref="IsActive"/> changed). Raised on the thread that did it.</summary>
    public event EventHandler? ActiveChanged;

    /// <summary>null if another batch is active. Nothing is started or journaled here.</summary>
    /// <exception cref="ArgumentException">The queue is empty, longer than <paramref name="limit"/>, has a duplicate or an S-15 program.</exception>
    public BatchRun? Create(IReadOnlyList<InstalledProgram> queue, IBatchHost host, IProgress<BatchEvent>? events = null,
        int limit = BatchSelection.DefaultLimit)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(host);
        if (queue.Count == 0 || queue.Count > limit || queue.Select(p => p.Id).Distinct().Count() != queue.Count
            || queue.Any(p => (p.Traits & ProgramTraits.NoLeftoverSearch) != 0))
        {
            throw new ArgumentException("The queue is empty, too long, has a duplicate or a system component (S-15).", nameof(queue));
        }

        var run = new BatchRun(this, [.. queue], host, events);
        if (Interlocked.CompareExchange(ref _active, run, null) is not null)
        {
            log.LogWarning("A batch uninstall is already active; the new one is refused.");
            return null;
        }

        RaiseActiveChanged();
        return run;
    }

    internal UninstallWorkflow Workflow => workflow;

    internal ICatalogRefresh Catalog => catalog;

    internal IJournal Journal => journal;

    internal ILogger Log => log;

    internal void Release(BatchRun run)
    {
        if (Interlocked.CompareExchange(ref _active, null, run) == run)
        {
            RaiseActiveChanged();
        }
    }

    private void RaiseActiveChanged()
    {
        try
        {
            ActiveChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception e)
        {
            log.LogError(e, "A handler of the batch state threw; the batch is not affected.");
        }
    }
}

/// <summary>F-076: one batch. The queue is fixed (FR-4); <see cref="RunAsync"/> runs once.</summary>
public sealed class BatchRun
{
    private readonly BatchUninstaller _owner;
    private readonly IBatchHost _host;
    private readonly IProgress<BatchEvent>? _events;
    private readonly BatchItemResult[] _results;
    private readonly BatchScope _scope;
    private readonly RemovalTargets?[] _captured; // set only for a program confirmed as removed: its leftovers are searched
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationTokenSource _stopLeftovers = new();
    private readonly Lock _gate = new();
    private UninstallSession? _current;
    private bool _inLeftovers;
    private int _started;

    internal BatchRun(BatchUninstaller owner, ImmutableArray<InstalledProgram> queue, IBatchHost host, IProgress<BatchEvent>? events)
    {
        _owner = owner;
        Queue = queue;
        _host = host;
        _events = events;
        Id = Guid.NewGuid();
        _scope = new BatchScope(Id, queue.Length);
        _captured = new RemovalTargets?[queue.Length];
        _results = [.. queue.Select(p => new BatchItemResult(p, BatchItemStatus.Pending, null))];
    }

    public Guid Id { get; }

    public ImmutableArray<InstalledProgram> Queue { get; }

    /// <summary>A run that was created but will not be started (the UI failed before <see cref="RunAsync"/>): frees the slot. No effect once started.</summary>
    public void Abandon()
    {
        if (Volatile.Read(ref _started) == 0)
        {
            _owner.Release(this);
        }
    }

    /// <summary>F-054 FR-18 inside the batch: "stop waiting" / "cancel the search" / "stop" of the CURRENT program only. Idempotent.</summary>
    public void CancelCurrentStep()
    {
        UninstallSession? session;
        lock (_gate)
        {
            session = _current;
        }

        session?.CancelCurrentStep();
    }

    /// <summary>FR-9: "stop the batch". While the uninstallers run: the current program is finished by the rules of F-054 FR-18, the rest is not
    /// processed, but the leftovers of the programs already removed are still offered (their anchors exist only in this run). After that:
    /// the search or the choice ends and nothing is removed; a running removal stops between items. Idempotent.</summary>
    public void Stop()
    {
        CancellationTokenSource stop;
        lock (_gate)
        {
            stop = _inLeftovers ? _stopLeftovers : _stop;
        }

        try
        {
            stop.Cancel(); // synchronous: the linked phase token must be cancelled before the next step reads it (callbacks only post to the UI)
        }
        catch (ObjectDisposedException)
        {
            return; // the batch is over
        }
        catch (AggregateException ex)
        {
            _owner.Log.LogError(ex, "Batch {Id}: a cancellation callback failed on stop.", Id); // the flag is set anyway
        }

        UninstallSession? session;
        lock (_gate)
        {
            session = _current;
        }

        session?.CancelCurrentStep();
    }

    /// <summary>FR-4..FR-12. <paramref name="abort"/> = closing the window (F-061 FR-11): the current program is aborted, the rest is not run.</summary>
    public async Task<BatchSummary> RunAsync(CancellationToken abort)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
        {
            throw new InvalidOperationException("A batch runs once.");
        }

        var end = BatchEnd.Failed; // an unexpected exception must not be journaled as "Completed" (R1-3)
        string? code = null;
        var started = false;
        try
        {
            // S-18: the start is a barrier — if it cannot be journaled, nothing is touched.
            started = await WriteAsync(new JournalEntry(JournalActionKind.BatchStarted, JournalResult.Ok)
            {
                OperationId = Id,
                Data = new Dictionary<string, string> { ["count"] = Queue.Length.ToString(CultureInfo.InvariantCulture) },
            }).ConfigureAwait(false);
            if (!started)
            {
                end = BatchEnd.Failed;
                code = "JournalUnavailable";
                MarkRest(0);
                return Summary(end, code);
            }

            var broke = false;
            for (var i = 0; i < Queue.Length; i++)
            {
                if (abort.IsCancellationRequested || _stop.IsCancellationRequested)
                {
                    end = abort.IsCancellationRequested ? BatchEnd.Cancelled : BatchEnd.Stopped;
                    MarkRest(i);
                    broke = true;
                    break;
                }

                Set(i, BatchItemStatus.Running, null);
                var result = await RunOneAsync(i, abort).ConfigureAwait(false);
                Set(i, result.Status, result.Summary);

                var failed = result.Status is BatchItemStatus.Failed or BatchItemStatus.Cancelled;
                if (abort.IsCancellationRequested)
                {
                    end = BatchEnd.Cancelled;
                    MarkRest(i + 1);
                    broke = true;
                    break;
                }

                if (_stop.IsCancellationRequested)
                {
                    end = BatchEnd.Stopped;
                    MarkRest(i + 1);
                    broke = true;
                    break;
                }

                if (failed && i < Queue.Length - 1 && !await ContinueAsync(_results[i], abort).ConfigureAwait(false))
                {
                    end = abort.IsCancellationRequested ? BatchEnd.Cancelled : BatchEnd.Stopped;
                    MarkRest(i + 1);
                    broke = true;
                    break;
                }
            }

            if (!broke)
            {
                end = BatchEnd.Completed;
            }

            if (end != BatchEnd.Cancelled)
            {
                var leftovers = await LeftoversAsync(abort).ConfigureAwait(false);
                code = leftovers.Code;
                end = abort.IsCancellationRequested ? BatchEnd.Cancelled : leftovers.Stopped ? BatchEnd.Stopped : end;
            }

            return Summary(end, code);
        }
        finally
        {
            var summary = Summary(end, code);
            if (started)
            {
                // Never cancelled: the end of the batch is always journaled.
                await WriteAsync(new JournalEntry(JournalActionKind.BatchFinished, end == BatchEnd.Completed ? JournalResult.Ok : JournalResult.Cancelled)
                {
                    OperationId = Id,
                    Data = new Dictionary<string, string>
                    {
                        ["end"] = end.ToString(),
                        ["removed"] = summary.Removed.ToString(CultureInfo.InvariantCulture),
                        ["skipped"] = summary.Skipped.ToString(CultureInfo.InvariantCulture),
                        ["failed"] = summary.WithErrors.ToString(CultureInfo.InvariantCulture),
                    },
                }).ConfigureAwait(false);
            }

            _owner.Release(this);
            _stop.Dispose();
            _stopLeftovers.Dispose();
        }
    }

    private async Task<bool> ContinueAsync(BatchItemResult failed, CancellationToken abort)
    {
        try
        {
            var answer = await _host.AskContinueAsync(new BatchFailure(failed.Program, failed.Status, failed.Summary), abort).ConfigureAwait(false);
            return answer == BatchContinueAnswer.Continue && Enum.IsDefined(answer) && !abort.IsCancellationRequested && !_stop.IsCancellationRequested;
        }
        catch (Exception ex)
        {
            // A closed question (cancellation included) or a failing dialog = the conservative answer: stop.
            _owner.Log.LogWarning(ex, "The continue question of batch {Id} failed; the batch stops.", Id);
            return false;
        }
    }

    private async Task<BatchItemResult> RunOneAsync(int index, CancellationToken abort)
    {
        var program = Queue[index];
        try
        {
            // FR-6: a fresh snapshot for EVERY program; never the one from the time of the confirmation (S-05/S-06/S-14). The other
            // programs of the queue are still in it, so for this program they are foreign installations.
            CatalogSnapshot fresh;
            try
            {
                fresh = await _owner.Catalog.RefreshAsync(abort).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (abort.IsCancellationRequested)
            {
                return new BatchItemResult(program, BatchItemStatus.NotProcessed, null);
            }
            catch (Exception ex)
            {
                _owner.Log.LogError(ex, "Batch {Id}: no fresh catalog for {Program}; it is not started.", Id, program.Id);
                return new BatchItemResult(program, BatchItemStatus.Failed, null);
            }

            if (Stopping(abort))
            {
                return new BatchItemResult(program, BatchItemStatus.NotProcessed, null); // R1-1: a stop during the refresh starts nothing
            }

            if (fresh.Find(program.Id) is not { } current)
            {
                return new BatchItemResult(program, BatchItemStatus.AlreadyRemoved, null);
            }

            var ui = _host.Open(current, index, Queue.Length);
            if (Stopping(abort))
            {
                return new BatchItemResult(program, BatchItemStatus.NotProcessed, null);
            }

            var session = _owner.Workflow.TryStart(new UninstallRequest(current, fresh, ui, ui, Batch: _scope) { UninstallOnly = true });
            if (session is null)
            {
                _owner.Log.LogError("Batch {Id}: another workflow is active; {Program} is not started.", Id, program.Id);
                return new BatchItemResult(program, BatchItemStatus.Failed, null);
            }

            await using (session.ConfigureAwait(false))
            {
                SetCurrent(session);
                try
                {
                    if (Stopping(abort))
                    {
                        // R1-1: the stop came before the first step; the session is disposed without ever running (nothing journaled, no uninstaller).
                        return new BatchItemResult(program, BatchItemStatus.NotProcessed, null);
                    }

                    var summary = await DriveAsync(session, abort).ConfigureAwait(false);
                    var status = BatchOutcome.Map(summary);

                    // S-05/S-06: a target is not protected as another program any more, so only a confirmed removal makes it one (S-15 never).
                    if (status == BatchItemStatus.Removed && session.Targets is { } targets
                        && (targets.Primary.Anchors.Traits & ProgramTraits.NoLeftoverSearch) == 0)
                    {
                        _captured[index] = targets;
                    }

                    return new BatchItemResult(program, status, summary);
                }
                finally
                {
                    SetCurrent(null);
                }
            }
        }
        catch (Exception ex)
        {
            _owner.Log.LogError(ex, "Batch {Id}: {Program} failed unexpectedly.", Id, program.Id);
            return new BatchItemResult(program, BatchItemStatus.Failed, null);
        }
    }

    private bool Stopping(CancellationToken abort) => abort.IsCancellationRequested || _stop.IsCancellationRequested;

    /// <summary>The part of F-054 up to the end of the uninstaller. The stop of the batch is also the abort of the run (R1-1), so it is never lost
    /// between two steps. No process is killed (ADR-002 p.4).</summary>
    private async Task<UninstallSummary> DriveAsync(UninstallSession session, CancellationToken windowAbort)
    {
        using var phases = CancellationTokenSource.CreateLinkedTokenSource(windowAbort, _stop.Token);
        return (await session.RunUntilScanAsync(phases.Token).ConfigureAwait(false)).Finished!;
    }

    /// <summary>
    /// F-076 FR-5: one search, one list and one removal for every program that is confirmed as removed. Stopping before the removal
    /// removes nothing. The programs are uninstalled already, so a failure here does not change their status.
    /// </summary>
    private async Task<(bool Stopped, string? Code)> LeftoversAsync(CancellationToken abort)
    {
        lock (_gate)
        {
            _inLeftovers = true; // from here on Stop() is about the leftovers
        }

        var searched = Enumerable.Range(0, Queue.Length).Where(i => _captured[i] is not null).ToList();
        if (searched.Count == 0 || abort.IsCancellationRequested)
        {
            return (false, null);
        }

        using var phases = CancellationTokenSource.CreateLinkedTokenSource(abort, _stopLeftovers.Token);
        var ct = phases.Token;
        try
        {
            var ui = _host.OpenLeftovers([.. searched.Select(i => Queue[i])]);

            // FR-6, S-14: a program that is in the catalog again (installed by the uninstaller of another one, for example) has no leftovers.
            var fresh = await _owner.Catalog.RefreshAsync(ct).ConfigureAwait(false);
            var again = searched.Where(i => _results[i].Summary?.Native?.EntryGone == true && fresh.Find(Queue[i].Id) is not null).ToHashSet();

            // S-05/S-06 (safety S2-1): the records related to a target gave it their folders and are never foreign for it. If one of them is a
            // program of the batch that may still be installed, nothing would protect it, so the target is not searched at all.
            var installed = Enumerable.Range(0, Queue.Length)
                .Where(i => again.Contains(i) || _results[i].Status switch
                {
                    BatchItemStatus.Removed => false,
                    BatchItemStatus.AlreadyRemoved => fresh.Find(Queue[i].Id) is not null, // put back by a later uninstaller
                    _ => true,
                })
                .Select(i => Queue[i].Id).ToHashSet();
            foreach (var i in searched.Where(i => again.Contains(i)
                || _captured[i]!.All.Any(t => t.Anchors.RelatedPrograms.Any(installed.Contains)
                    || (t.IsAdditional && (installed.Contains(t.Program) || fresh.Find(t.Program) is not null)))).ToList())
            {
                _owner.Log.LogWarning("Batch {Id}: {Program} or a program related to it is installed; its leftovers are not searched.", Id, Queue[i].Id);
                _results[i] = _results[i] with { StillInstalled = true };
                searched.Remove(i);
            }

            if (searched.Count == 0)
            {
                return (false, null);
            }

            var session = _owner.Workflow.TryStart(new UninstallRequest(Queue[searched[0]], fresh, ui, ui, Batch: _scope)
            {
                Leftovers = RemovalTargets.ForBatch([.. searched.Select(i => _captured[i]!)]),
                KeepAsForeign = [.. Enumerable.Range(0, Queue.Length)
                    .Where(i => !searched.Contains(i) && _results[i].Status != BatchItemStatus.AlreadyRemoved).Select(i => Queue[i])],
            });
            if (session is null)
            {
                _owner.Log.LogError("Batch {Id}: another workflow is active; the leftovers are not searched.", Id);
                return (false, "LeftoversFailed");
            }

            UninstallSummary? common;
            await using (session.ConfigureAwait(false))
            {
                SetCurrent(session);
                try
                {
                    common = await DriveLeftoversAsync(session, ui, ct).ConfigureAwait(false);
                }
                finally
                {
                    SetCurrent(null);
                }
            }

            if (common is not null)
            {
                foreach (var i in searched)
                {
                    Share(i, common);
                }
            }

            return (_stopLeftovers.IsCancellationRequested, common is null or { End: WorkflowEnd.Failed, Removal: null } ? "LeftoversFailed" : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (_stopLeftovers.IsCancellationRequested, null);
        }
        catch (Exception ex)
        {
            _owner.Log.LogError(ex, "Batch {Id}: the leftovers could not be searched.", Id);
            return (false, "LeftoversFailed");
        }
    }

    /// <summary>The search, the user's choice, the removal — as the single flow does it (F-054 FR-2).</summary>
    private async Task<UninstallSummary?> DriveLeftoversAsync(UninstallSession session, IBatchLeftoversUi ui, CancellationToken ct)
    {
        var one = await session.RunUntilScanAsync(ct).ConfigureAwait(false);
        if (one.Scan is not { } scan)
        {
            return one.Finished;
        }

        IReadOnlySet<FindingId>? chosen = null;
        if (!ct.IsCancellationRequested)
        {
            try
            {
                chosen = await ui.ChooseFindingsAsync(scan, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Closed or failed screen: nothing is removed.
                _owner.Log.LogWarning(ex, "Batch {Id}: the choice of leftovers failed; none are removed.", Id);
            }
        }

        if (chosen is { Count: > 0 } && !ct.IsCancellationRequested)
        {
            var executed = await session.ExecuteAsync(chosen, ct).ConfigureAwait(false);
            if (executed.Summary is not null)
            {
                return executed.Summary;
            }

            _owner.Log.LogWarning("Batch {Id}: the selection is refused ({Rejection}); none are removed.", Id, executed.Rejection);
        }

        return await session.DeclineAsync().ConfigureAwait(false);
    }

    /// <summary>FR-11: every program gets its own part of the common result; the games removed with a launcher belong to the launcher.</summary>
    private void Share(int index, UninstallSummary common)
    {
        var own = _captured[index]!.All.Select(t => t.Program).ToHashSet();
        var summary = _results[index].Summary!;
        _results[index] = _results[index] with
        {
            Summary = summary with
            {
                Scan = common.Scan,
                UncheckedGroups = common.UncheckedGroups,
                Removal = common.Removal?.For(owner => own.Contains(owner.Program)),
            },
        };
    }

    private void SetCurrent(UninstallSession? session)
    {
        lock (_gate)
        {
            _current = session;
        }
    }

    private void MarkRest(int from)
    {
        for (var i = from; i < Queue.Length; i++)
        {
            Set(i, BatchItemStatus.NotProcessed, null);
        }
    }

    private void Set(int index, BatchItemStatus status, UninstallSummary? summary)
    {
        _results[index] = new BatchItemResult(Queue[index], status, summary);
        try
        {
            _events?.Report(new BatchItemChanged(index, Queue.Length, Queue[index], status));
        }
        catch (Exception ex)
        {
            _owner.Log.LogError(ex, "Batch {Id}: an event subscriber failed.", Id);
        }
    }

    private BatchSummary Summary(BatchEnd end, string? code) => new(Id, [.. _results], end, code);

    private async Task<bool> WriteAsync(JournalEntry entry)
    {
        try
        {
            var write = await _owner.Journal.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
            if (write.Succeeded)
            {
                return true;
            }

            _owner.Log.LogError("Cannot journal {Action}: {Error}", entry.Kind, write.Error);
        }
        catch (Exception ex)
        {
            _owner.Log.LogError(ex, "Cannot journal {Action}", entry.Kind);
        }

        return false;
    }
}

/// <summary>F-076 FR-8, FR-11: how the summary of one scenario becomes the status of its queue item. Pure.</summary>
public static class BatchOutcome
{
    public static BatchItemStatus Map(UninstallSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return summary.End switch
        {
            // "Removed" only when the uninstaller confirmed it — never from "the workflow completed" alone.
            WorkflowEnd.Completed => summary.Native?.Outcome is NativeOutcome.Removed or NativeOutcome.RemovedRebootRequired
                or NativeOutcome.AlreadyRemoved or NativeOutcome.PendingReboot ? BatchItemStatus.Removed : BatchItemStatus.Failed,
            WorkflowEnd.UninstallerNotFound => BatchItemStatus.Skipped,
            WorkflowEnd.Cancelled => BatchItemStatus.Cancelled,
            _ => BatchItemStatus.Failed,
        };
    }
}
