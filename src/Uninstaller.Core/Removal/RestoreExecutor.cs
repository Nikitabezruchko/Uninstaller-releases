using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Removal;

public sealed class RestoreExecutor : IRestoreExecutor, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly QuarantineStore _store;
    private readonly IRestoreHandler[] _handlers;
    private readonly IJournal _journal;
    private readonly Func<RemovalTargets, CancellationToken, Task<ForeignInstallIndex?>> _build;

    public RestoreExecutor(QuarantineStore store, IEnumerable<IRemovalHandler> handlers, IJournal journal,
        ProgramCatalog catalog, AnchorService anchors)
        : this(store, handlers, journal, async (targets, token) =>
        {
            var snapshot = catalog.Current;
            return snapshot.Version == 0 || snapshot.Sources.Values.Any(s => s.State != SourceState.Loaded)
                ? null : await anchors.BuildIndexAsync(snapshot, targets, token);
        })
    {
    }

    internal RestoreExecutor(QuarantineStore store, IEnumerable<IRemovalHandler> handlers, IJournal journal,
        Func<RemovalTargets, CancellationToken, Task<ForeignInstallIndex?>> build)
    {
        _store = store;
        _handlers = [.. handlers.OfType<IRestoreHandler>()];
        _journal = journal;
        _build = build;
    }

    public void Dispose() => _gate.Dispose();

    public Task<RestoreSummary> RestoreAsync(RestoreRequest request, IProgress<RestoreProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => RunAsync(request, progress, cancellationToken));

    private async Task<RestoreSummary> RunAsync(RestoreRequest request, IProgress<RestoreProgress>? progress, CancellationToken token)
    {
        var results = new List<RestoreItemResult>();
        string? error = null;
        var entered = false;
        IDisposable? restoring = null;
        var auditFailed = false;
        string? notice = null;
        try
        {
            await _gate.WaitAsync(token);
            entered = true;

            // F-041 FR-3: the age purge leaves this record alone until the restore ends.
            restoring = await _store.BeginRestoreAsync(request.OperationId, token);
            await _store.ReconcileAsync().WaitAsync(token);
            var record = (await _store.EnumerateAsync(token)).SingleOrDefault(r => r.OperationId == request.OperationId);
            var program = record?.Header?.Info.Program;
            var items = (record?.Parts ?? []).SelectMany(p => p.Items).ToDictionary(i => new RestoreId(i.ManifestPath, i.Number));
            error = Unavailable(record);
            if (items.Count == 0)
            {
                error ??= "EmptyRecord";
            }

            var work = (request.Selection ?? items.Keys).Distinct().Select(id =>
            {
                var item = items.GetValueOrDefault(id);
                var handler = item is null || error is not null ? null : _handlers.FirstOrDefault(h => h.CanRestore(item));
                // Folders and registry keys go parent first: restoring a child creates its parents implicitly, and the parent's own
                // item would then see a conflict made by this very restore (BUG-M3-01).
                return (Id: id, Item: item, Handler: handler, Order: handler?.RestoreOrder(item!) ?? int.MaxValue,
                    Depth: item is not null && (QuarantineLayout.IsFileSystemKind(item.Kind) || item.Kind == QuarantineItemKind.RegistryKey)
                        ? item.Source.Count(c => c == '\\') : 0);
            }).OrderBy(w => w.Order).ThenBy(w => w.Depth).ToArray();

            var context = error is null && work.Any(w => w.Item is { } item && (QuarantineLayout.IsFileSystemKind(item.Kind) || item.Kind is QuarantineItemKind.Service or QuarantineItemKind.ScheduledTask or QuarantineItemKind.FirewallRule || AssociationLocations.IsResetItem(item)))
                ? await ContextAsync(program!, token) : new SafetyContext { IsRestore = true };
            if (error is null && context.Index is null && work.Any(w => w.Item is { } i && (QuarantineLayout.IsFileSystemKind(i.Kind) || i.Kind is QuarantineItemKind.Service or QuarantineItemKind.ScheduledTask or QuarantineItemKind.FirewallRule)))
            {
                // Files are refused (S-05 fail-closed) until the program list is loaded: a record-level, retryable reason (review P-18 R1-2).
                notice = "ProgramListUnavailable";
            }

            var terminated = new HashSet<string>(StringComparer.Ordinal);
            var markFailed = new HashSet<string>(StringComparer.Ordinal);

            // A mark of this record that is still in quarantine but NOT selected stays out too: its source must not come back alone.
            var selected = work.Select(w => w.Id).ToHashSet();
            var markKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, held) in items)
            {
                if (StartupLocations.PairOf(held) is { IsMark: true } heldPair)
                {
                    markKeys.Add(heldPair.Key);
                }

                // Fail-closed: anything but Restored (back in the registry) or Failed (never left it) counts as "not back".
                if (!selected.Contains(id) && !IsBack(held) && held.State != QuarantineItemState.Failed
                    && StartupLocations.PairOf(held) is { IsMark: true } notBack)
                {
                    markFailed.Add(notBack.Key);
                }
            }
            foreach (var row in work)
            {
                token.ThrowIfCancellationRequested();
                var item = row.Item;
                // F-034 FR-4: a startup mark goes back BEFORE its source (order 5), and a source whose mark did not come back is not
                // restored: without the mark a disabled entry would start again.
                var pair = item is null ? null : StartupLocations.PairOf(item);
                var outcome = error is not null || item is null
                    ? new RestoreOutcome(RestoreStatus.Unavailable, error ?? "UnknownItem")
                    : pair is { IsMark: false } source && markFailed.Contains(source.Key)
                        ? new RestoreOutcome(RestoreStatus.Rejected, "MarkNotRestored")
                        : await ProcessAsync(item, row.Handler, pair is { IsMark: false } own && markKeys.Contains(own.Key) ? FileConflictPolicy.Skip : request.Policy, context); // a source with a mark is never renamed (KeepBoth): a renamed entry would start without its mark
                if (pair is { IsMark: true } mark && (item is null || !IsBack(item)) && outcome.Status is not (RestoreStatus.Restored or RestoreStatus.Renamed))
                {
                    markFailed.Add(mark.Key);
                }

                if (item is not null && outcome.Status is RestoreStatus.Restored or RestoreStatus.Renamed)
                {
                    var ready = terminated.Contains(item.ManifestPath);
                    // P-94: what was just put back is remembered, so that "remove again" can tell it is still the same.
                    var proof = QuarantineLayout.IsFileSystemKind(item.Kind) && outcome.ActualPath is { } restored
                        ? RestoreProof.Capture(_store.Files, restored) : null;
                    if (_store.TryAppendOutcome(item.ManifestPath, item.Number, QuarantineOutcome.Restored, null,
                        ref ready, outcome.ActualPath, proof))
                    {
                        terminated.Add(item.ManifestPath);
                    }
                    else
                    {
                        terminated.Remove(item.ManifestPath);
                    }
                }

                // P-105: a set of firewall rules that came back only in part. Its copy is the only place the rest lives in, so the item
                // becomes "partly removed": still restorable, never purged or erased. P-106: when every rule is there again and one
                // only differs, the item is (again) simply "in quarantine", as for one rule.
                if (item is { Kind: QuarantineItemKind.FirewallRule } && outcome.Status == RestoreStatus.Partial && item.Data.ContainsKey("rules")
                    && item.State == (outcome.SetIsBack ? QuarantineItemState.PartiallyDeleted : QuarantineItemState.InQuarantine))
                {
                    var ready = terminated.Contains(item.ManifestPath);
                    if (_store.TryAppendOutcome(item.ManifestPath, item.Number,
                        outcome.SetIsBack ? QuarantineOutcome.Moved : QuarantineOutcome.PartiallyDeleted,
                        outcome.SetIsBack ? null : QuarantineReasons.FirewallPartiallyRemoved, ref ready))
                    {
                        terminated.Add(item.ManifestPath);
                    }
                    else
                    {
                        terminated.Remove(item.ManifestPath);
                    }
                }

                var result = new RestoreItemResult(row.Id, outcome);
                auditFailed |= !await RestoreJournal.WriteAsync(_journal, _store.Logger, request.OperationId, program, item, result);
                results.Add(result);
                progress?.Report(new(results.Count, work.Length));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return Summary(true);
        }
        finally
        {
            restoring?.Dispose();
            if (entered)
            {
                _gate.Release();
            }
        }

        return Summary(false);

        RestoreSummary Summary(bool cancelled) =>
            new(results, results.CountBy(r => r.Outcome.Status).ToDictionary(), cancelled, auditFailed ? "JournalUnavailable" : error ?? notice);
    }

    // P-94: a restored item that was only hidden from the list is still back where it was; one removed again is not.
    private static bool IsBack(QuarantineItem item) => item.State == QuarantineItemState.Restored
        || (item.State == QuarantineItemState.Dismissed && item.ReasonCode == DismissReasons.Hidden);

    private string? Unavailable(QuarantineRecord? record)
    {
        if (record is null)
        {
            return "MissingRecord";
        }

        var flags = record.Flags & ~QuarantineRecordFlags.Damaged;
        if (flags != 0)
        {
            return flags.ToString();
        }

        if (record.Header is null || string.IsNullOrWhiteSpace(record.Header.Info.Program.ProgramId)
            || record.Parts.Any(p => p.Header != record.Header))
        {
            return "InvalidHeader";
        }

        return record.Parts.All(p => _store.Roots.IsTrustedAsIs(p.RootPath)) ? null : "Untrusted";
    }

    private async Task<SafetyContext> ContextAsync(QuarantineProgram program, CancellationToken token)
    {
        try
        {
            var targets = new RemovalTargets(new ProgramId(program.ProgramId), []);
            return new SafetyContext { IsRestore = true, Index = await _build(targets, token) };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _store.Logger.LogWarning(e, "Restore: install index unavailable");
            return new SafetyContext { IsRestore = true };
        }
    }

    private async Task<RestoreOutcome> ProcessAsync(QuarantineItem item, IRestoreHandler? handler,
        FileConflictPolicy policy, SafetyContext context)
    {
        if (item.State != QuarantineItemState.InQuarantine && !(item.State == QuarantineItemState.PartiallyDeleted
            && item.Kind is QuarantineItemKind.RegistryKey or QuarantineItemKind.RegistryValue or QuarantineItemKind.FirewallRule))
        {
            return new(RestoreStatus.Unavailable, item.State.ToString());
        }

        if (handler is null)
        {
            return new(RestoreStatus.Unsupported, item.KindCode);
        }

        try
        {
            return await handler.RestoreAsync(new(item, policy, context) { Store = _store });
        }
        catch (Exception e)
        {
            _store.Logger.LogError(e, "Restore failed for {Source}", item.Source);
            return new(RestoreStatus.Failed, e is SystemIoException io ? io.Kind.ToString() : e.GetType().Name);
        }
    }
}
