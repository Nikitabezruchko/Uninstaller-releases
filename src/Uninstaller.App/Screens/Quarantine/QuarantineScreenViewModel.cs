using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Shell;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>
/// F-043: the quarantine screen. Lists the records from the manifests in two blocks (held and restored, P-94), restores through F-040,
/// removes restored objects again and purges through F-041; it deletes and writes nothing itself. One long action at a time; the window may close during it (cancellation between items).
/// </summary>
public sealed partial class QuarantineScreenViewModel : ScreenViewModel, IRefreshableScreen, IWindowCloseGuard, IDisposable
{
    private const int MaxDetails = 60;

    private readonly IQuarantineStore _store;
    private readonly IRestoreExecutor _restore;
    private readonly IRequarantineExecutor _requarantine;
    private readonly ICatalogReload _catalog;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _l;
    private readonly ILogger<QuarantineScreenViewModel> _log;
    private readonly UiNotices? _notices;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _actionCts;
    private Task _actionTask = Task.CompletedTask;
    private Task _loadTask = Task.CompletedTask;
    private int _loadVersion;
    private volatile bool _closing; // the window is closing: no result or error dialog may appear

    public QuarantineScreenViewModel(
        IQuarantineStore store, IRestoreExecutor restore, IRequarantineExecutor requarantine, ICatalogReload catalog, IDialogService dialogs,
        ILocalizer l, ILogger<QuarantineScreenViewModel> log, UiNotices? notices = null)
    {
        _notices = notices;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _requarantine = requarantine ?? throw new ArgumentNullException(nameof(requarantine));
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

    /// <summary>The list as shown: each block's heading followed by its rows; an empty block has no heading.</summary>
    public IReadOnlyList<object> Entries { get; private set; } = [];

    public bool IsEmpty => Rows.Count == 0 && !IsLoading && !HasError;

    public bool ShowActions => SelectedRow is not null;

    public string Title => _l["Quarantine.Title"];

    /// <summary>Raised when the number of records changes (the sidebar counter).</summary>
    public event EventHandler? RecordCountChanged;

    /// <summary>The last read could not see the whole quarantine: records may be missing from <see cref="Rows"/>.</summary>
    public bool IsIncomplete { get; private set; }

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
            var list = new List<KeyValuePair<string, string>> { new(_l["Quarantine.Metric.Date"], row.DateText) };
            if (row.SizeText.Length > 0)
            {
                list.Add(new(_l["Quarantine.Metric.Size"], row.SizeText));
            }
            if (rec.Header is { } header)
            {
                list.Add(new(_l["Quarantine.Metric.Mode"], _l.FormatEnum(header.Info.Mode)));
            }

            list.Add(new(_l["Quarantine.Metric.Volumes"], string.Join(", ", rec.Volumes)));
            foreach (var group in row.Items.GroupBy(i => i.State).OrderBy(g => g.Key))
            {
                list.Add(new(_l.FormatEnum(group.Key), group.Count().ToString(_l.Culture)));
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

    public Task LoadAsync() => _loadTask = LoadCoreAsync();

    private async Task LoadCoreAsync()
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

    /// <summary>BUG-077-01: the list is read anew, the first record of the run is selected; with <c>Erase</c> the records of that run -
    /// and no other - are offered for erasing, behind the usual confirmation.</summary>
    public async Task ShowRecordsAsync(QuarantineRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        await LoadAsync();
        while (_loadTask is { IsCompleted: false } newer)
        {
            await newer; // another load took over: the list is read when that one is done
        }

        SelectedRow = Rows.FirstOrDefault(r => !r.IsRestored && request.Operations.Contains(r.Record.OperationId)) ?? SelectedRow;
        if (!request.Erase)
        {
            return;
        }

        if (IsBusy)
        {
            await SayAsync("Quarantine.PurgeRun.Busy");
            return;
        }

        await RunAsync(async ct =>
        {
            var records = PurgeAllTargets().Where(t => request.Operations.Contains(t.Row.Record.OperationId)).ToList();
            if (records.Count > 0)
            {
                await ConfirmAndPurgeAsync(records, _l["Quarantine.Purge.Title"],
                    _l.Format("Quarantine.PurgeRun.Message", _l.Plural("Quarantine.Items", records.Sum(r => r.Items.Count)),
                        _l.FormatSize(records.Sum(r => r.Items.Sum(t => Math.Max(0, t.SizeBytes))))),
                    _l["Quarantine.Purge.Confirm"], records[0].Row.Name, ct);
            }
            else
            {
                // Only what waits for the reboot or is unfinished is left: said, not passed over in silence.
                await SayAsync("Quarantine.PurgeRun.Nothing");
            }
        });
    }

    private Task SayAsync(string key) => _dialogs.ShowAsync(
        new MessageDialogViewModel(_l, DialogSeverity.Info, _l["Quarantine.Title"], _l[key], _log));

    private async Task ApplyAsync(int version, CancellationToken token)
    {
        var records = await _store.EnumerateAsync(token); // off the UI thread (F-038)
        if (version != Volatile.Read(ref _loadVersion))
        {
            return;
        }

        var nothingLeft = new HashSet<Guid>();
        foreach (var record in records)
        {
            if (await HasNothingLeftAsync(record, token))
            {
                nothingLeft.Add(record.OperationId);
            }
        }

        if (version != Volatile.Read(ref _loadVersion))
        {
            return;
        }

        IsIncomplete = records is QuarantineListing { IsIncomplete: true };
        var selectedId = SelectedRow?.Record.OperationId;
        var selectedRestored = SelectedRow?.IsRestored == true;
        var ordered = records.OrderByDescending(r => r.Header?.StartedUtc ?? DateTimeOffset.MinValue).ToList();
        List<QuarantineRecordRow> rows =
        [
            .. ordered.Where(r => ShownAsHeld(r) && !nothingLeft.Contains(r.OperationId))
                .Select(r => new QuarantineRecordRow(r, _store.IsOperationLive(r.OperationId), _l)),
            .. ordered.Where(r => QuarantineActionRules.ItemsOf(r, restored: true).Count > 0)
                .Select(r => new QuarantineRecordRow(r, _store.IsOperationLive(r.OperationId), _l, isRestored: true)),
        ];
        Rows = rows;

        // The same row; when the record moved to the other block as a whole, the selection follows it.
        SelectedRow = rows.FirstOrDefault(r => r.Record.OperationId == selectedId && r.IsRestored == selectedRestored)
            ?? rows.FirstOrDefault(r => r.Record.OperationId == selectedId);
        BuildItems();
        OnPropertyChanged(nameof(IsEmpty));
        UpdateCommands();
        RecordCountChanged?.Invoke(this, EventArgs.Empty);
    }

    // P-94: the upper block also keeps what has no items at all (to be taken off the list) and a record still being written.
    private bool ShownAsHeld(QuarantineRecord record) =>
        QuarantineActionRules.ItemsOf(record, restored: false).Count > 0
        || record.Flags != QuarantineRecordFlags.None
        || !record.Parts.SelectMany(p => p.Items).Any();

    // As the purge sees it (QuarantinePurger.IsDead): a failed item without a file in its slot has nothing left either. A record with
    // flags or without items is not judged.
    private async Task<bool> HasNothingLeftAsync(QuarantineRecord record, CancellationToken token)
    {
        var items = record.Parts.SelectMany(p => p.Items).ToList();
        if (record.Flags != QuarantineRecordFlags.None || items.Count == 0)
        {
            return false;
        }

        foreach (var item in items)
        {
            var gone = item.State switch
            {
                QuarantineItemState.Restored or QuarantineItemState.Purged or QuarantineItemState.DeletedPermanently
                    or QuarantineItemState.Dismissed => true,
                QuarantineItemState.Failed => await _store.IsSlotAbsentAsync(item, token),
                _ => false,
            };
            if (!gone)
            {
                return false;
            }
        }

        return true;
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

    partial void OnRowsChanged(IReadOnlyList<QuarantineRecordRow> value)
    {
        var entries = new List<object>();
        foreach (var block in value.GroupBy(r => r.IsRestored).OrderBy(g => g.Key))
        {
            entries.Add(block.Key ? new QuarantineRestoredHeading() : new QuarantineHeldHeading());
            entries.AddRange(block);
        }

        Entries = entries;
        OnPropertyChanged(nameof(Entries));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void BuildItems()
    {
        if (SelectedRow is not { } row)
        {
            ItemRows = [];
            UpdateCommands();
            return;
        }

        var blocked = row.Block != RecordBlock.None;
        ItemRows = [.. row.Items.Select(i => new QuarantineItemRow(i, blocked, _l, OnItemToggled))];
        UpdateCommands();
    }

    // ---- marks (FR-5, FR-6) ----

    private void OnItemToggled(QuarantineItemRow row)
    {
        if (SelectedRow is { IsRestored: true })
        {
            UpdateCommands(); // restored items are marked one by one: FR-6 is about restoring from quarantine
            return;
        }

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

    public bool CanRemoveRecord => CanAct && SelectedRow is { } row && (row.IsRestored || QuarantineActionRules.IsFinished(row.Record));

    public bool CanRequarantine => CanAct && RequarantineTargets().Count > 0;

    /// <summary>Which buttons the selected row has: held items are restored or erased, restored ones removed again.</summary>
    public bool ShowsHeldActions => SelectedRow is { IsRestored: false };

    public bool ShowsRestoredActions => SelectedRow is { IsRestored: true };

    private IReadOnlyList<QuarantineItem> RequarantineTargets() =>
        [.. (ItemRows.Any(r => r.IsChecked) ? ItemRows.Where(r => r.IsChecked) : ItemRows).Where(r => r.CanRequarantine).Select(r => r.Item)];

    private void UpdateCommands()
    {
        OnPropertyChanged(nameof(CanRestore));
        OnPropertyChanged(nameof(CanPurge));
        OnPropertyChanged(nameof(CanRemoveRecord));
        OnPropertyChanged(nameof(CanRequarantine));
        OnPropertyChanged(nameof(ShowsHeldActions));
        OnPropertyChanged(nameof(ShowsRestoredActions));
        RequarantineCommand.NotifyCanExecuteChanged();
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
        [.. Rows.Where(r => !r.IsRestored && r.Block == RecordBlock.None && !_store.IsOperationLive(r.Record.OperationId))
            .Select(r => (Row: r, Items: r.Items.Where(QuarantineActionRules.CanPurge).ToList()))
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
        var held = Rows.Count(r => !r.IsRestored);
        await ConfirmAndPurgeAsync(records, _l["Quarantine.PurgeAll.Title"],
            _l.Format("Quarantine.PurgeAll.Message", records.Count, _l.Plural("Quarantine.Items", total), _l.FormatSize(size))
                + (held > records.Count ? Environment.NewLine + _l.Format("Quarantine.PurgeAll.Kept", held - records.Count) : ""),
            _l["Quarantine.PurgeAll.Confirm"], _l["Quarantine.PurgeAll.Title"], ct);
    });

    /// <summary>One confirmation, then the records one after another; used by "empty the quarantine" and by a summary (BUG-077-01).</summary>
    private async Task ConfirmAndPurgeAsync(List<(QuarantineRecordRow Row, List<QuarantineItem> Items)> records,
        string title, string message, string button, string name, CancellationToken ct)
    {
        var total = records.Sum(r => r.Items.Count);
        var confirm = new ConfirmDialogViewModel(
            _l, title, message, button, isDanger: true, severity: DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        var results = new List<(QuarantineItem Item, QuarantinePurgeItemResult Result)>();
        var end = PurgeEnd.Done;
        foreach (var (row, items) in records)
        {
            end = await PurgeRecordAsync(row, items, results, total, ct);
            if (end != PurgeEnd.Done)
            {
                break;
            }
        }

        await ReportPurgeAsync(name, results, end);
    }

    /// <summary>P-94: "remove from the list". For restored items only the entry is hidden (the store drops nothing but its own spare
    /// copies); an entry of the upper block can go only when nothing is left in it.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveRecord))]
    private Task RemoveRecordAsync() => RunAsync(async ct =>
    {
        if (SelectedRow is not { } row || RefuseIfLive(row))
        {
            return;
        }

        var confirm = new ConfirmDialogViewModel(
            _l, _l["Quarantine.RemoveRecord.Title"],
            _l.Format(row.IsRestored ? "Quarantine.RemoveRecord.RestoredMessage" : "Quarantine.RemoveRecord.Message", row.Name),
            _l["Quarantine.RemoveRecord.Confirm"], isDanger: !row.IsRestored,
            severity: row.IsRestored ? DialogSeverity.Info : DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        var removed = row.IsRestored
            ? await _store.DismissRestoredAsync(row.Record.OperationId, ct)
            : await _store.RemoveFinishedRecordAsync(row.Record.OperationId, ct);
        if (!removed)
        {
            await _dialogs.ShowAsync(new MessageDialogViewModel(
                _l, DialogSeverity.Warning, _l["Quarantine.RemoveRecord.Confirm"], _l["Quarantine.RemoveRecord.Failed"], _log), ct);
        }
    });

    // ---- remove again (P-94) ----

    [RelayCommand(CanExecute = nameof(CanRequarantine))]
    private Task RequarantineAsync() => RunAsync(async ct =>
    {
        if (SelectedRow is not { IsRestored: true } row || RefuseIfLive(row))
        {
            return;
        }

        var targets = RequarantineTargets();
        if (targets.Count == 0)
        {
            return;
        }

        // The confirmation names exactly the set that is sent to the executor.
        var size = targets.Sum(t => Math.Max(0, t.SizeBytes));
        var what = _l.Plural("Quarantine.Items", targets.Count) + (size > 0 ? ", " + _l.FormatSize(size) : "");
        var confirm = new ConfirmDialogViewModel(
            _l, _l["Quarantine.Requarantine.Title"], _l.Format("Quarantine.Requarantine.Message", row.Name, what),
            _l["Quarantine.Action.Requarantine"], isDanger: true, severity: DialogSeverity.Warning, logger: _log);
        if (await _dialogs.ShowAsync(confirm, ct) is null)
        {
            return;
        }

        var request = new RequarantineRequest(row.Record.OperationId, [.. targets.Select(t => new RestoreId(t.ManifestPath, t.Number))]);
        var progress = new Progress<RestoreProgress>(p =>
        {
            ProgressText = _l.Format("Quarantine.Progress.Requarantine", p.Completed, p.Total);
            ProgressValue = p.Total == 0 ? 0 : 100.0 * p.Completed / p.Total;
        });
        var summary = await _requarantine.RunAsync(request, progress, ct);
        if (_closing)
        {
            return;
        }

        var dialog = RequarantineResultDialog(summary, targets);
        await _dialogs.ShowAsync(dialog, CancellationToken.None);
        if (!summary.Cancelled && summary.FailureCode is null && summary.Items.Count > 0
            && summary.Items.All(r => r.Status == RemovalStatus.Quarantined))
        {
            _notices?.Show(row.Name + ": " + dialog.Message);
        }
    });

    private QuarantineResultDialogViewModel RequarantineResultDialog(RequarantineSummary summary, IReadOnlyList<QuarantineItem> targets)
    {
        var known = targets.ToDictionary(i => new RestoreId(i.ManifestPath, i.Number));
        var moved = summary.Items.Count(r => r.Status == RemovalStatus.Quarantined);
        var kept = summary.Items.Count - moved;
        List<string> counters = [];
        if (moved > 0)
        {
            counters.Add(_l.Format("Quarantine.Result.Counter", _l["Quarantine.Result.Moved"], moved));
        }

        if (kept > 0)
        {
            counters.Add(_l.Format("Quarantine.Result.Counter", _l["Quarantine.Result.LeftInPlace"], kept));
        }

        var message = (summary.Cancelled ? _l["Quarantine.Result.Cancelled"] + " " : "")
            + (counters.Count == 0 ? _l["Quarantine.Result.None"] : string.Join(" · ", counters));
        if (summary.FailureCode is { Length: > 0 } failure)
        {
            message += Environment.NewLine + ReasonTexts.Of(_l, failure);
        }

        var lines = summary.Items.Where(r => r.Status != RemovalStatus.Quarantined).Select(r => new DialogDetail(
            known.TryGetValue(r.Id, out var item) ? new QuarantineItemRow(item, false, _l).SourceText : r.Id.ManifestPath,
            ReasonTexts.Of(_l, r.Reason ?? r.Status.ToString()))).ToList();
        var bad = lines.Count > 0 || summary.Cancelled || summary.FailureCode is not null;
        return new QuarantineResultDialogViewModel(
            _l["Quarantine.Result.RequarantineTitle"], message, bad ? DialogSeverity.Warning : DialogSeverity.Info, Capped(lines), _l["Dialog.Close"]);
    }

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

    private enum PurgeEnd
    {
        Done,

        /// <summary>By the user, between two items.</summary>
        Cancelled,

        /// <summary>The store cannot record what it erases (S-18).</summary>
        Stopped,
    }

    private async Task PurgeLoopAsync(QuarantineRecordRow row, IReadOnlyList<QuarantineItem> targets, CancellationToken ct)
    {
        var results = new List<(QuarantineItem Item, QuarantinePurgeItemResult Result)>();
        var end = await PurgeRecordAsync(row, targets, results, targets.Count, ct);
        await ReportPurgeAsync(row.Name, results, end);
    }

    /// <summary>Erases the items of one record one by one; what was done is added to <paramref name="results"/>, whose count is the progress.</summary>
    private async Task<PurgeEnd> PurgeRecordAsync(QuarantineRecordRow row, IReadOnlyList<QuarantineItem> items,
        List<(QuarantineItem Item, QuarantinePurgeItemResult Result)> results, int total, CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
        {
            return PurgeEnd.Cancelled;
        }

        var before = results.Count;
        var reported = new HashSet<QuarantineItem>(ReferenceEqualityComparer.Instance);
        var stopped = false;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var last = TimeSpan.Zero;
        var progress = new Progress<int>(done => Show(done, total));
        Show(results.Count, total);

        // BUG-043-01: the whole set at once - each manifest is read once. The callback runs off the UI thread.
        await _store.PurgeItemsAsync(items, QuarantinePurgeReasons.Manual, static _ => true, (item, result) =>
        {
            results.Add((item, result));
            reported.Add(item);
            stopped |= result.StopsRun;
            if (clock.Elapsed - last >= TimeSpan.FromMilliseconds(50))
            {
                last = clock.Elapsed;
                ((IProgress<int>)progress).Report(results.Count);
            }
        }, ct);

        if (stopped)
        {
            return PurgeEnd.Stopped;
        }

        var end = PurgeEnd.Done;
        foreach (var item in items.Where(i => !reported.Contains(i)))
        {
            if (ct.IsCancellationRequested)
            {
                end = PurgeEnd.Cancelled;
                break;
            }

            // Not attempted without a "Stop": the operation of the record is in use.
            results.Add((item, new QuarantinePurgeItemResult(QuarantinePurgeStatus.Skipped, Detail: "OperationInUse")));
        }

        // The shell of a record with nothing alive left goes with it (F-041 FR-6); the store decides from fresh data.
        if (results.Skip(before).Any(r => r.Result.IsPurged))
        {
            await _store.RemoveFinishedRecordAsync(row.Record.OperationId, CancellationToken.None);
        }

        return end;
    }

    private void Show(int done, int total)
    {
        ProgressText = _l.Format("Quarantine.Progress.Purge", done, total);
        ProgressValue = total == 0 ? 0 : 100.0 * done / total;
    }

    private async Task ReportPurgeAsync(
        string name, List<(QuarantineItem Item, QuarantinePurgeItemResult Result)> results, PurgeEnd end)
    {
        var counters = string.Join(" · ", results.GroupBy(r => r.Result.Status).OrderBy(g => g.Key)
            .Select(g => _l.Format("Quarantine.Result.Counter", _l.FormatEnum(g.Key), g.Count())));
        var freed = results.Sum(r => r.Result.FreedBytes);
        var message = (end == PurgeEnd.Cancelled ? _l["Quarantine.Result.Cancelled"] + " " : "") + (counters.Length == 0 ? _l["Quarantine.Result.None"] : counters)
            + (freed > 0 ? " · " + _l.Format("Quarantine.Result.Freed", _l.FormatSize(freed)) : "");
        if (end == PurgeEnd.Stopped)
        {
            message += Environment.NewLine + _l["Quarantine.Result.PurgeStopped"];
        }

        var lines = results.Where(r => !r.Result.IsPurged).Select(r => new DialogDetail(
            _l.FormatEnum(r.Result.Status) + ": " + new QuarantineItemRow(r.Item, false, _l).SourceText,
            r.Result.Detail is { Length: > 0 } detail ? ReasonTexts.Of(_l, detail) : null)).ToList();
        var bad = lines.Count > 0 || end == PurgeEnd.Cancelled;
        var dialog = new QuarantineResultDialogViewModel(
            _l["Quarantine.Result.PurgeTitle"], message, bad ? DialogSeverity.Warning : DialogSeverity.Info, Capped(lines), _l["Dialog.Close"]);
        if (!_closing)
        {
            await _dialogs.ShowAsync(dialog, CancellationToken.None);
            if (!bad && end == PurgeEnd.Done && results.Count > 0)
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
