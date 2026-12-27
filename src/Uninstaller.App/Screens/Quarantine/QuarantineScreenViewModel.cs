using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>
/// F-043: the quarantine screen. Lists the records from the manifests, restores through F-040 and purges through F-041; it deletes
/// and writes nothing itself. One long action at a time; the window may close during it (cancellation between items).
/// </summary>
public sealed partial class QuarantineScreenViewModel : ScreenViewModel, IRefreshableScreen, IWindowCloseGuard, IDisposable
{
    private const int MaxDetails = 60;

    private readonly IQuarantineStore _store;
    private readonly IRestoreExecutor _restore;
    private readonly ICatalogReload _catalog;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _l;
    private readonly ILogger<QuarantineScreenViewModel> _log;
    private readonly UiNotices? _notices;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _actionCts;
    private Task _actionTask = Task.CompletedTask;
    private int _loadVersion;
    private volatile bool _closing; // the window is closing: no result or error dialog may appear

    public QuarantineScreenViewModel(
        IQuarantineStore store, IRestoreExecutor restore, ICatalogReload catalog, IDialogService dialogs, ILocalizer l,
        ILogger<QuarantineScreenViewModel> log, UiNotices? notices = null)
    {
        _notices = notices;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _l.PropertyChanged += OnLocalizerChanged;
    }

    [ObservableProperty]
    private IReadOnlyList<QuarantineRecordRow> _rows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(ShowActions))]
    private QuarantineRecordRow? _selectedRow;

    [ObservableProperty]
    private IReadOnlyList<QuarantineItemRow> _itemRows = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    /// <summary>FR-2: the reconciliation (F-038 FR-16) is still running: "Reconciling…", actions off.</summary>
    [ObservableProperty]
    private bool _isReconciling;

    [ObservableProperty]
    private string? _reportText;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _progressText;

    [ObservableProperty]
    private double _progressValue;

    public bool IsEmpty => Rows.Count == 0 && !IsLoading && !HasError;

    public bool ShowActions => SelectedRow is not null;

    public string Title => _l["Quarantine.Title"];

    /// <summary>Raised when the number of records changes (the sidebar counter).</summary>
    public event EventHandler? RecordCountChanged;

    // ---- selection and the inspector facts ----

    public string? SelectedTitle => SelectedRow is { } r ? r.Name + (r.Version is { Length: > 0 } v ? " " + v : "") : null;

    /// <summary>FR-4: date, size, mode, volumes.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Metrics
    {
        get
        {
            if (SelectedRow is not { } row)
            {
                return [];
            }

            var rec = row.Record;
            var list = new List<KeyValuePair<string, string>>
            {
                new(_l["Quarantine.Metric.Date"], row.DateText),
                new(_l["Quarantine.Metric.Size"], row.SizeText),
            };
            if (rec.Header is { } header)
            {
                list.Add(new(_l["Quarantine.Metric.Mode"], _l.FormatEnum(header.Info.Mode)));
            }

            list.Add(new(_l["Quarantine.Metric.Volumes"], string.Join(", ", rec.Volumes)));
            foreach (var (state, count) in rec.CountByState.OrderBy(p => p.Key))
            {
                list.Add(new(_l.FormatEnum(state), count.ToString(_l.Culture)));
            }

            return list;
        }
    }

    /// <summary>Why the actions of the selected record are off (FR-5), or null.</summary>
    public string? DisabledExplanation => SelectedRow is not { } row
        ? null
        : IsReconciling ? _l["Quarantine.Reconciling"]
        : row.BlockText;

    // ---- loading (FR-2) ----

    public void Refresh() => _ = LoadAsync();

    public async Task LoadAsync()
    {
        _loadCts?.Cancel();
        var cts = _loadCts = new CancellationTokenSource();
        var version = Interlocked.Increment(ref _loadVersion);
        var token = cts.Token;
        IsLoading = true;
        HasError = false;
        try
        {
            var reconcile = _store.ReconcileAsync(); // never faults; the first call starts it
            IsReconciling = !reconcile.IsCompleted;
            await ApplyAsync(version, token);
            if (IsReconciling)
            {
                await reconcile.WaitAsync(token);
                await ApplyAsync(version, token);
            }

            var report = await reconcile;
            ReportText = report.Checked > 0 || report.SkippedRecords > 0
                ? _l.Format("Quarantine.Report", report.Checked, report.Moved, report.NotMoved, report.NotFound, report.SkippedRecords)
                : null;
        }
        catch (OperationCanceledException)
        {
            return; // a newer load is in charge
        }
        catch (Exception e)
        {
            _log.LogError(e, "Quarantine: the list could not be read.");
            if (version == Volatile.Read(ref _loadVersion))
            {
                HasError = true;
            }
        }
        finally
        {
            if (version == Volatile.Read(ref _loadVersion))
            {
                IsReconciling = false;
                IsLoading = false;
                UpdateCommands();
                OnPropertyChanged(nameof(IsEmpty));
            }
        }
    }

    private async Task ApplyAsync(int version, CancellationToken token)
    {
        var records = await _store.EnumerateAsync(token); // off the UI thread (F-038)
        if (version != Volatile.Read(ref _loadVersion))
        {
            return;
        }

        var selectedId = SelectedRow?.Record.OperationId;
        var rows = records.OrderByDescending(r => r.Header?.StartedUtc ?? DateTimeOffset.MinValue)
            .Select(r => new QuarantineRecordRow(r, _store.IsOperationLive(r.OperationId), _l)).ToList();
        Rows = rows;
        SelectedRow = rows.FirstOrDefault(r => r.Record.OperationId == selectedId);
        BuildItems();
        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
        RecordCountChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedRowChanged(QuarantineRecordRow? value)
    {
        BuildItems();
        OnPropertyChanged(nameof(SelectedTitle));
        OnPropertyChanged(nameof(Metrics));
        OnPropertyChanged(nameof(DisabledExplanation));
    }

    partial void OnIsReconcilingChanged(bool value)
    {
        OnPropertyChanged(nameof(DisabledExplanation));
        UpdateCommands();
    }

    partial void OnIsBusyChanged(bool value) => UpdateCommands();

    partial void OnRowsChanged(IReadOnlyList<QuarantineRecordRow> value) => OnPropertyChanged(nameof(IsEmpty));

    private void BuildItems()
    {
        if (SelectedRow is not { } row)
        {
            ItemRows = [];
            UpdateCommands();
            return;
        }

        var blocked = row.Block != RecordBlock.None;
        ItemRows = [.. row.Record.Parts.SelectMany(p => p.Items).OrderBy(i => i.Number)
            .Select(i => new QuarantineItemRow(i, blocked, _l, OnItemToggled))];
        UpdateCommands();
    }

    // ---- marks (FR-5, FR-6) ----

    private void OnItemToggled(QuarantineItemRow row)
    {
        if (row.IsChecked)
        {
            if (row.Item.Kind == QuarantineItemKind.RegistryKey)
            {
                foreach (var other in ItemRows.Where(o => o.CanRestore && o.Item.State == QuarantineItemState.InQuarantine
                    && !o.IsChecked && QuarantineActionRules.IsAncestorKey(o.Item, row.Item)))
                {
                    other.SetChecked(true, auto: true);
                }
            }
        }
        else
        {
            foreach (var nested in ItemRows.Where(o => o.IsChecked && QuarantineActionRules.IsAncestorKey(row.Item, o.Item)))
            {
                nested.SetChecked(false, auto: false);
            }

            bool changed;
            do
            {
                changed = false;
                foreach (var auto in ItemRows.Where(o => o.IsChecked && o.IsAuto))
                {
                    if (!ItemRows.Any(o => o.IsChecked && QuarantineActionRules.IsAncestorKey(auto.Item, o.Item)))
                    {
                        auto.SetChecked(false, auto: false);
                        changed = true;
                    }
                }
            }
            while (changed);
        }

        UpdateCommands();
    }

    /// <summary>The marked items, else the whole record (FR-5). Restoring takes the marks as they are, ancestors included.</summary>
    private IReadOnlyList<QuarantineItem> RestoreTargets() =>
        [.. (ItemRows.Any(r => r.IsChecked) ? ItemRows.Where(r => r.IsChecked) : ItemRows).Where(r => r.CanRestore).Select(r => r.Item)];

    /// <summary>A purge takes only what the user marked: a parent key marked only automatically (FR-6) stays; it is not part of the question.</summary>
    private IReadOnlyList<QuarantineItem> PurgeTargets() =>
        [.. (ItemRows.Any(r => r.IsChecked) ? ItemRows.Where(r => r.IsChecked && !r.IsAuto) : ItemRows).Where(r => r.CanPurge).Select(r => r.Item)];

    // ---- commands ----

    private bool CanAct => !IsBusy && !IsReconciling && !IsLoading && SelectedRow is { Block: RecordBlock.None };

    public bool CanRestore => CanAct && RestoreTargets().Count > 0;

    public bool CanPurge => CanAct && PurgeTargets().Count > 0;

    public bool CanRemoveRecord => CanAct && SelectedRow is { } row && QuarantineActionRules.IsFinished(row.Record);

    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanPurge));
        OnPropertyChanged(nameof(CanRemoveRecord));
        OnPropertyChanged(nameof(CanPurgeAll));
        OnPropertyChanged(nameof(DisabledExplanation));
        RestoreCommand.NotifyCanExecuteChanged();
        PurgeCommand.NotifyCanExecuteChanged();
        RemoveRecordCommand.NotifyCanExecuteChanged();
        PurgeAllCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Retry() => Refresh();

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private Task RestoreAsync() => RunAsync(async ct =>
    {
        if (SelectedRow is not { } row || RefuseIfLive(row))
        {
            return;
        }

        var targets = RestoreTargets();
        if (targets.Count == 0)
        {
            return;
        }

        await RestoreLoopAsync(row, targets, ct);
    });

    [RelayCommand(CanExecute = nameof(CanPurge))]
    private Task PurgeAsync() => RunAsync(async ct =>
    {
        if (SelectedRow is not { } row || RefuseIfLive(row))
        {
            return;
        }

        var targets = PurgeTargets();
        if (targets.Count == 0)
        {
            return;
        }

        // The confirmation names exactly the set that is sent to F-041 (count and size).
        var size = targets.Sum(t => Math.Max(0, t.SizeBytes));
        var confirm = new ConfirmDialogViewModel(
            _l, _l["Quarantine.Purge.Title"],
            _l.Format("Quarantine.Purge.Message", row.Name, _l.Plural("Quarantine.Items", targets.Count), _l.FormatSize(size)),
            _l["Quarantine.Purge.Confirm"], isDanger: true, severity: DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        await PurgeLoopAsync(row, targets, ct);
    });

    /// <summary>The records "empty the quarantine" takes, with the items of each: the same rules as for one record (FR-6, FR-8).</summary>
    private List<(QuarantineRecordRow Row, List<QuarantineItem> Items)> PurgeAllTargets() =>
        [.. Rows.Where(r => r.Block == RecordBlock.None && !_store.IsOperationLive(r.Record.OperationId))
            .Select(r => (Row: r, Items: r.Record.Parts.SelectMany(p => p.Items).OrderBy(i => i.Number)
                .Where(i => new QuarantineItemRow(i, false, _l).CanPurge).ToList()))
            .Where(t => t.Items.Count > 0)];

    public bool CanPurgeAll => !IsBusy && !IsReconciling && !IsLoading && PurgeAllTargets().Count > 0;

    [RelayCommand(CanExecute = nameof(CanPurgeAll))]
    private Task PurgeAllAsync() => RunAsync(async ct =>
    {
        var records = PurgeAllTargets();
        if (records.Count == 0)
        {
            return;
        }

        // The confirmation names exactly the set that is sent to F-041.
        var total = records.Sum(r => r.Items.Count);
        var size = records.Sum(r => r.Items.Sum(t => Math.Max(0, t.SizeBytes)));
        var confirm = new ConfirmDialogViewModel(
            _l, _l["Quarantine.PurgeAll.Title"],
            _l.Format("Quarantine.PurgeAll.Message", records.Count, _l.Plural("Quarantine.Items", total), _l.FormatSize(size))
                + (Rows.Count > records.Count ? Environment.NewLine + _l.Format("Quarantine.PurgeAll.Kept", Rows.Count - records.Count) : ""),
            _l["Quarantine.PurgeAll.Confirm"], isDanger: true, severity: DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        var results = new List<(QuarantineItem Item, QuarantinePurgeItemResult Result)>();
        var cancelled = false;
        var stopped = false;
        foreach (var (row, items) in records)
        {
            var purged = false;
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }

                ProgressText = _l.Format("Quarantine.Progress.Purge", results.Count, total);
                ProgressValue = 100.0 * results.Count / total;
                try
                {
                    var result = await _store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, ct);
                    results.Add((item, result));
                    purged |= result.IsPurged;
                    if (result.StopsRun)
                    {
                        stopped = true;
                        break;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
            }

            if (stopped)
            {
                break;
            }

            if (purged)
            {
                await _store.RemoveFinishedRecordAsync(row.Record.OperationId, CancellationToken.None);
            }

            if (cancelled)
            {
                break;
            }
        }

        await ReportPurgeAsync(_l["Quarantine.PurgeAll.Title"], results, cancelled, stopped);
    });

    [RelayCommand(CanExecute = nameof(CanRemoveRecord))]
    private Task RemoveRecordAsync() => RunAsync(async ct =>
    {
        if (SelectedRow is not { } row || RefuseIfLive(row))
        {
            return;
        }

        var confirm = new ConfirmDialogViewModel(
            _l, _l["Quarantine.RemoveRecord.Title"], _l.Format("Quarantine.RemoveRecord.Message", row.Name),
            _l["Quarantine.RemoveRecord.Confirm"], isDanger: true, severity: DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        if (!await _store.RemoveFinishedRecordAsync(row.Record.OperationId, ct))
        {
            await _dialogs.ShowAsync(new MessageDialogViewModel(
                _l, DialogSeverity.Warning, _l["Quarantine.RemoveRecord.Title"], _l["Quarantine.RemoveRecord.Failed"], _log), ct);
        }
    });

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => _actionCts?.Cancel();

    /// <summary>FR-8: a record of an operation still running in this launch is never restored or purged.</summary>
    private bool RefuseIfLive(QuarantineRecordRow row) => _store.IsOperationLive(row.Record.OperationId) || row.IsLive;

    // ---- one long action at a time (FR-10) ----

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ProgressText = null;
        ProgressValue = 0;
        var cts = _actionCts = new CancellationTokenSource();
        var task = RunCoreAsync(action, cts.Token);
        _actionTask = task;
        try
        {
            await task;
        }
        finally
        {
            IsBusy = false;
            ProgressText = null;
            _actionCts = null;
            cts.Dispose();
        }

        await LoadAsync();
    }

    private async Task RunCoreAsync(Func<CancellationToken, Task> action, CancellationToken ct)
    {
        try
        {
            await action(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // cancelled between items: whatever was done is already in the manifests
        }
        catch (Exception e)
        {
            _log.LogError(e, "Quarantine: the action failed.");
            if (_closing)
            {
                return;
            }

            await _dialogs.ShowAsync(new MessageDialogViewModel(
                _l, DialogSeverity.Error, _l["Quarantine.Title"], _l["Quarantine.ActionFailed"], _log));
        }
    }

    // F-043 FR-10 / F-061: closing the window stops the action between items, then the window may close.
    bool IWindowCloseGuard.NeedsConfirmation => IsBusy;

    async Task<bool> IWindowCloseGuard.ConfirmCloseAsync()
    {
        _closing = true;
        _actionCts?.Cancel();
        _dialogs.CancelAll();
        try
        {
            await _actionTask;
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Quarantine: the action ended with an error while the window was closing.");
        }

        return true;
    }

    // ---- restore (FR-7, FR-8) ----

    private async Task RestoreLoopAsync(QuarantineRecordRow row, IReadOnlyList<QuarantineItem> targets, CancellationToken ct)
    {
        var known = row.Record.Parts.SelectMany(p => p.Items).ToDictionary(i => new RestoreId(i.ManifestPath, i.Number));
        var request = new RestoreRequest(
            row.Record.OperationId, [.. targets.Select(t => new RestoreId(t.ManifestPath, t.Number))], FileConflictPolicy.Skip);
        var progress = new Progress<RestoreProgress>(p =>
        {
            ProgressText = _l.Format("Quarantine.Progress.Restore", p.Completed, p.Total);
            ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Completed / p.Total;
        });
        while (true)
        {
            var summary = await _restore.RestoreAsync(request, progress, ct);
            var keepBoth = summary.Items.Where(r => r.Outcome is { Status: RestoreStatus.Conflict, Reason: "PathExists" }
                && known.TryGetValue(r.Id, out var item) && QuarantineActionRules.IsFileKind(item.Kind)).Select(r => r.Id).ToList();
            var rejectedByCatalog = summary.Items.Where(r => r.Outcome is { Status: RestoreStatus.Rejected, Reason: "IndexUnavailable" })
                .Select(r => r.Id).ToList();

            if (_closing)
            {
                return;
            }

            var dialog = RestoreResultDialog(summary, known, keepBoth.Count > 0 && !summary.Cancelled, rejectedByCatalog.Count > 0 && !summary.Cancelled);
            var choice = await _dialogs.ShowAsync(dialog, CancellationToken.None);
            if (!summary.Cancelled && summary.RecordError is not { Length: > 0 } && summary.Items.Count > 0
                && summary.Items.All(r => r.Outcome.Status == RestoreStatus.Restored))
            {
                _notices?.Show(row.Name + ": " + dialog.Message);
            }

            switch (choice?.Value)
            {
                case QuarantineResultAction.RetryKeepBoth when !summary.Cancelled:
                    request = new RestoreRequest(row.Record.OperationId, keepBoth, FileConflictPolicy.KeepBoth);
                    break;
                case QuarantineResultAction.RetryAfterCatalog when !summary.Cancelled:
                    ProgressText = _l["Quarantine.Progress.Catalog"];
                    await _catalog.EnsureLoadedAsync(ct); // the request below tells whether it helped: S-05 refuses again if not
                    request = new RestoreRequest(row.Record.OperationId, rejectedByCatalog, FileConflictPolicy.Skip);
                    break;
                default:
                    return;
            }
        }
    }

    private QuarantineResultDialogViewModel RestoreResultDialog(
        RestoreSummary summary, Dictionary<RestoreId, QuarantineItem> known, bool offerKeepBoth, bool offerRetry)
    {
        var counters = string.Join(" · ", summary.Counts.Where(c => c.Value > 0).OrderBy(c => c.Key)
            .Select(c => _l.Format("Quarantine.Result.Counter", _l.FormatEnum(c.Key), c.Value)));
        var message = (summary.Cancelled ? _l["Quarantine.Result.Cancelled"] + " " : "") + (counters.Length == 0 ? _l["Quarantine.Result.None"] : counters);
        if (summary.RecordError is { Length: > 0 } recordError)
        {
            message += Environment.NewLine + ReasonTexts.Of(_l, recordError);
        }

        var lines = new List<DialogDetail>();
        foreach (var result in summary.Items.Where(r => r.Outcome.Status != RestoreStatus.Restored))
        {
            var name = known.TryGetValue(result.Id, out var item) ? new QuarantineItemRow(item, false, _l).SourceText : result.Id.ManifestPath;
            var o = result.Outcome;
            var why = o.Status == RestoreStatus.Renamed && o.ActualPath is { } saved
                ? _l.Format("Quarantine.Result.SavedAs", saved)
                : o.Reason is { Length: > 0 } reason ? ReasonTexts.Of(_l, reason) : _l.FormatEnum(o.Status);
            lines.Add(new DialogDetail(
                _l.FormatEnum(o.Status) + ": " + name, o.Rule is { } rule ? why + " (" + rule.ToCode() + ")" : why));
        }

        var bad = summary.Items.Any(r => r.Outcome.Status is not (RestoreStatus.Restored or RestoreStatus.Renamed));
        return new QuarantineResultDialogViewModel(
            _l["Quarantine.Result.RestoreTitle"], message, bad ? DialogSeverity.Warning : DialogSeverity.Info, Capped(lines), _l["Dialog.Close"],
            offerKeepBoth ? _l["Quarantine.Result.RetryKeepBoth"] : null, offerRetry ? _l["Quarantine.Result.RetryCatalog"] : null);
    }

    // ---- purge (FR-9) ----

    private async Task PurgeLoopAsync(QuarantineRecordRow row, IReadOnlyList<QuarantineItem> targets, CancellationToken ct)
    {
        var results = new List<(QuarantineItem Item, QuarantinePurgeItemResult Result)>();
        var cancelled = false;
        var stopped = false;
        foreach (var item in targets)
        {
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            ProgressText = _l.Format("Quarantine.Progress.Purge", results.Count, targets.Count);
            ProgressValue = 100.0 * results.Count / targets.Count;
            try
            {
                var result = await _store.PurgeItemAsync(item, QuarantinePurgeReasons.Manual, ct);
                results.Add((item, result));
                if (result.StopsRun)
                {
                    stopped = true;
                    break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
        }

        // The shell of a record with nothing alive left goes with it (F-041 FR-6); the store decides from fresh data.
        if (!stopped && results.Any(r => r.Result.IsPurged))
        {
            await _store.RemoveFinishedRecordAsync(row.Record.OperationId, CancellationToken.None);
        }

        await ReportPurgeAsync(row.Name, results, cancelled, stopped);
    }

    private async Task ReportPurgeAsync(
        string name, List<(QuarantineItem Item, QuarantinePurgeItemResult Result)> results, bool cancelled, bool stopped)
    {
        var counters = string.Join(" · ", results.GroupBy(r => r.Result.Status).OrderBy(g => g.Key)
            .Select(g => _l.Format("Quarantine.Result.Counter", _l.FormatEnum(g.Key), g.Count())));
        var freed = results.Sum(r => r.Result.FreedBytes);
        var message = (cancelled ? _l["Quarantine.Result.Cancelled"] + " " : "") + (counters.Length == 0 ? _l["Quarantine.Result.None"] : counters)
            + (freed > 0 ? " · " + _l.Format("Quarantine.Result.Freed", _l.FormatSize(freed)) : "");
        if (stopped)
        {
            message += Environment.NewLine + _l["Quarantine.Result.PurgeStopped"];
        }

        var lines = results.Where(r => !r.Result.IsPurged).Select(r => new DialogDetail(
            _l.FormatEnum(r.Result.Status) + ": " + new QuarantineItemRow(r.Item, false, _l).SourceText,
            r.Result.Detail is { Length: > 0 } detail ? ReasonTexts.Of(_l, detail) : null)).ToList();
        var bad = lines.Count > 0 || cancelled;
        var dialog = new QuarantineResultDialogViewModel(
            _l["Quarantine.Result.PurgeTitle"], message, bad ? DialogSeverity.Warning : DialogSeverity.Info, Capped(lines), _l["Dialog.Close"]);
        if (!_closing)
        {
            await _dialogs.ShowAsync(dialog, CancellationToken.None);
            if (!bad && !stopped && results.Count > 0)
            {
                _notices?.Show(name + ": " + message);
            }
        }
    }

    private IReadOnlyList<DialogDetail> Capped(List<DialogDetail> lines) =>
        lines.Count <= MaxDetails
            ? lines
            : [.. lines.Take(MaxDetails), new DialogDetail(_l.Format("Quarantine.Result.More", lines.Count - MaxDetails), null)];

    // ---- language ----

    private void OnLocalizerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ILocalizer.Culture))
        {
            return;
        }

        foreach (var row in Rows)
        {
            row.RefreshTexts();
        }

        foreach (var item in ItemRows)
        {
            item.RefreshTexts();
        }

        OnPropertyChanged(string.Empty);
    }

    public void Dispose()
    {
        _l.PropertyChanged -= OnLocalizerChanged;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _actionCts?.Cancel();
    }
}
