using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Batch;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Refresh;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Screens.Programs;

/// <summary>
/// The programs screen (F-022, F-024): subscribes to the catalog, applies snapshots on the UI thread (the last one wins), keeps the
/// selection through every change, and owns the search text and the sorting. Nothing here blocks the UI thread: the catalog loads in the pool.
/// </summary>
public sealed partial class ProgramsScreenViewModel : ScreenViewModel, IRefreshableScreen, IDisposable
{
    private const int MaxSearchLength = 256;
    private const int MaxShownQueryLength = 40;

    private readonly UiNotices? _notices;
    private readonly Dictionary<ProgramId, (ProgramRowViewModel Row, int Index)> _gone = [];
    private readonly ProgramCatalog _catalog;
    private readonly ProgramListModel _model;
    private readonly ProgramSelection _selection;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ISearchDebouncer _debounce;
    private readonly ISystemEnvironment _environment;
    private readonly ILogger<ProgramsScreenViewModel> _log;
    private readonly ProgramCategoriesViewModel _categories;
    private readonly CatalogRefreshCoordinator _coordinator;
    private readonly BatchChecks? _checks;

    private CatalogSnapshot? _pending;
    private int _drainQueued;
    private CatalogSnapshot _snapshot = CatalogSnapshot.Empty;
    private ProgramId? _selectedId;
    private bool _rebuilding;
    private bool _started;
    private bool _loadLogged;
    private string _warnedPartial = string.Empty;

    [ObservableProperty]
    private ProgramsViewState _state = ProgramsViewState.Loading;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private ProgramRowViewModel? _selectedRow;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private SortSpec _sort = SortSpec.Default;

    public ProgramsScreenViewModel(
        ProgramCatalog catalog,
        ProgramListModel model,
        ProgramSelection selection,
        IUiDispatcher ui,
        ILocalizer l,
        ISearchDebouncer debounce,
        ISystemEnvironment environment,
        ILogger<ProgramsScreenViewModel> log,
        ProgramCategoriesViewModel categories,
        CatalogRefreshCoordinator coordinator,
        BatchChecks? checks = null, UiNotices? notices = null)
    {
        _notices = notices;
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _debounce = debounce ?? throw new ArgumentNullException(nameof(debounce));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _checks = checks;
        if (checks is not null)
        {
            checks.ListOrder = () => [.. Rows.Select(r => r.Program)];
            checks.Changed += OnChecksChanged;
        }

        _summary = SummaryFormatter.Format(_model.Rows, _l);
        _l.PropertyChanged += OnLocalizerChanged;
        _categories.QueryChanged += OnCategoryQueryChanged;
        _categories.PropertyChanged += OnCategoriesPropertyChanged;
    }

    public RangeObservableCollection<ProgramRowViewModel> Rows => _model.Rows;

    /// <summary>
    /// Rows of programs that were just removed, with the place they had in the list: the view shows them leaving. Each is returned once;
    /// a row the list still holds is not returned.
    /// </summary>
    public IReadOnlyList<(ProgramRowViewModel Row, int Index)> TakeDepartures()
    {
        var departed = _gone.Where(p => _notices?.TakeRemoved(p.Key) == true).Select(p => p.Value).OrderBy(p => p.Index).ToList();
        foreach (var (row, _) in departed)
        {
            _gone.Remove(row.Id);
        }

        return departed;
    }

    /// <summary>The title of the section is the selected category (F-023 FR-5).</summary>
    public string Title => _categories.Title;

    /// <summary>The text of an empty category (state <see cref="ProgramsViewState.CategoryEmpty"/>).</summary>
    public string CategoryEmptyText => _categories.EmptyText;

    /// <summary>A full re-read is running (F5 / "Retry"): shown next to the total (F-026 UI).</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isRefreshing;

    public bool HasSearchText => SearchText.Length > 0;

    public bool IsSortedByName => Sort.Field == SortField.Name;

    public bool IsSortedByPublisher => Sort.Field == SortField.Publisher;

    public bool IsSortedBySize => Sort.Field == SortField.Size;

    public bool IsSortedByDate => Sort.Field == SortField.InstallDate;

    /// <summary>The arrow of the active column (F-024 FR-10).</summary>
    public SymbolRegular SortSymbol => Sort.Descending ? SymbolRegular.ArrowDown12 : SymbolRegular.ArrowUp12;

    /// <summary>"Nothing found for «query»" (the query is cut to 40 characters), only in the no-matches state.</summary>
    public string? NoMatchesText
    {
        get
        {
            if (State != ProgramsViewState.NoMatches)
            {
                return null;
            }

            var text = SearchText.Trim();
            return _l.Format("Programs.NoMatches", text.Length > MaxShownQueryLength ? text[..MaxShownQueryLength] + "…" : text);
        }
    }

    /// <summary>The view remembers the first visible row before the list changes and restores it after (F-022 FR-10).</summary>
    public event EventHandler? ListApplying;

    public event EventHandler? ListApplied;

    /// <summary>After a sort change: the selected row is brought into view (F-024 FR-14).</summary>
    public event EventHandler? RevealSelectionRequested;

    /// <summary>Subscribes to the catalog, shows the current snapshot and starts loading in the background. Returns at once (F-022 FR-12). UI thread, once.</summary>
    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _catalog.Changed += OnChanged;
        _coordinator.IsRefreshingChanged += OnRefreshingChanged;
        ApplySnapshot(_catalog.Current);
        _coordinator.Start(); // the coordinator owns every catalog run (ADR-013); it does not block
    }

    public void Dispose()
    {
        _catalog.Changed -= OnChanged;
        _coordinator.IsRefreshingChanged -= OnRefreshingChanged;
        _l.PropertyChanged -= OnLocalizerChanged;
        _categories.QueryChanged -= OnCategoryQueryChanged;
        _categories.PropertyChanged -= OnCategoriesPropertyChanged;
        if (_checks is not null)
        {
            _checks.Changed -= OnChecksChanged;
        }
    }

    /// <summary>F-078 FR-5: applies the current snapshot, drops the search and the category and selects the program.
    /// False — there is no such row in the list.</summary>
    internal bool Reveal(ProgramId id)
    {
        var current = _catalog.Current;
        if (current.Version > _snapshot.Version)
        {
            ApplySnapshot(current);
        }

        _categories.Selected = _categories.Items[0];
        SearchText = string.Empty;
        Requery();
        if (_model.Find(id) is not { } row || !Rows.Contains(row))
        {
            return false;
        }

        SelectedRow = row;
        RevealSelectionRequested?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>F5 (F-026 FR-8): a full re-read; ignored while the sources of a run are being read. Never waits for it.</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    public void Refresh() => _coordinator.RefreshAll();

    private bool CanRefresh => !IsRefreshing;

    /// <summary>F-076: the multi-select mode exists (the batch is wired).</summary>
    public bool CanMultiSelect => _checks is not null;

    public bool IsMultiSelect => _checks?.IsMultiSelect == true;

    public string MultiSelectText => _l[IsMultiSelect ? "Batch.Mode.Off" : "Batch.Mode.On"];

    /// <summary>F-076 FR-1: "Select several" / "Cancel selection".</summary>
    [RelayCommand]
    private void ToggleMultiSelect() => _checks?.SetMode(!IsMultiSelect);

    /// <summary>F-076 FR-1: Ctrl+A in the multi-select mode — the VISIBLE rows (category and search applied), never the whole catalog.</summary>
    [RelayCommand]
    public void SelectAllVisible()
    {
        if (_checks is { IsMultiSelect: true })
        {
            _checks.SelectVisible(Rows.Select(r => r.Program));
        }
    }

    /// <summary>F-076 FR-1: Ctrl+click toggles the check of the row (and turns the mode on); Shift+click checks the range from the selected row.</summary>
    public void ModifierClick(ProgramRowViewModel row, bool ctrl, bool shift)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_checks is null)
        {
            return;
        }

        _checks.SetMode(true);
        var from = SelectedRow is { } selected ? Rows.IndexOf(selected) : -1;
        var to = Rows.IndexOf(row);
        if (shift && from >= 0 && to >= 0)
        {
            for (var i = Math.Min(from, to); i <= Math.Max(from, to); i++)
            {
                _checks.SetChecked(Rows[i].Program, true);
            }
        }
        else if (ctrl)
        {
            _checks.SetChecked(row.Program, !_checks.IsChecked(row.Id));
        }
    }

    private void OnChecksChanged(object? sender, EventArgs e)
    {
        foreach (var row in Rows)
        {
            row.RefreshCheck();
        }

        OnPropertyChanged(nameof(IsMultiSelect));
        OnPropertyChanged(nameof(MultiSelectText));
    }

    [RelayCommand]
    private void Retry() => _coordinator.RefreshAll();

    private void OnRefreshingChanged(object? sender, EventArgs e) => _ui.Post(() => IsRefreshing = _coordinator.IsRefreshing);

    private void OnCategoryQueryChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(Title));
        Requery();
    }

    private void OnCategoriesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ProgramCategoriesViewModel.EmptyText) or nameof(ProgramCategoriesViewModel.Title))
        {
            OnPropertyChanged(e.PropertyName == nameof(ProgramCategoriesViewModel.Title) ? nameof(Title) : nameof(CategoryEmptyText));
        }
    }

    [RelayCommand]
    private void SortBy(SortField field)
    {
        Sort = Sort.Click(field);
        Requery();
        RevealSelectionRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    partial void OnSortChanged(SortSpec value)
    {
        OnPropertyChanged(nameof(IsSortedByName));
        OnPropertyChanged(nameof(IsSortedByPublisher));
        OnPropertyChanged(nameof(IsSortedBySize));
        OnPropertyChanged(nameof(IsSortedByDate));
        OnPropertyChanged(nameof(SortSymbol));
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        _debounce.Schedule(Requery);
    }

    partial void OnSelectedRowChanged(ProgramRowViewModel? value)
    {
        if (_rebuilding)
        {
            return; // the list control resets its selection while the collection changes; the model restores it afterwards
        }

        _selectedId = value?.Id;
        _selection.Set(value?.Program);
    }

    // Pool thread, inside the catalog lock (P-07): only remember the latest snapshot and queue one drain.
    private void OnChanged(object? sender, CatalogChangedEventArgs e)
    {
        Interlocked.Exchange(ref _pending, e.Snapshot);
        if (Interlocked.Exchange(ref _drainQueued, 1) == 0)
        {
            _ui.Post(Drain);
        }
    }

    private void Drain()
    {
        Volatile.Write(ref _drainQueued, 0);
        var snapshot = Interlocked.Exchange(ref _pending, null);
        if (snapshot is not null && snapshot.Version > _snapshot.Version)
        {
            ApplySnapshot(snapshot);
        }
    }

    private void ApplySnapshot(CatalogSnapshot snapshot)
    {
        if (Rebuild(
            () =>
            {
                _categories.Recount(snapshot); // before the query: the counters and the "recent" date belong to this snapshot
                return _model.Apply(snapshot, BuildQuery());
            },
            snapshot))
        {
            ReportLoad(snapshot);
        }
    }

    private void Requery() => Rebuild(() => _model.Requery(BuildQuery()), _snapshot);

    private ProgramQuery BuildQuery()
    {
        var text = SearchText.Length > MaxSearchLength ? SearchText[..MaxSearchLength] : SearchText;
        return new ProgramQuery(text, Sort, _categories.Predicate);
    }

    private bool Rebuild(Func<ApplyResult> change, CatalogSnapshot snapshot)
    {
        try
        {
            var selectedId = _selectedId;
            var before = _notices is null ? [] : Rows.ToArray();
            ListApplying?.Invoke(this, EventArgs.Empty);
            _rebuilding = true;
            ProgramRowViewModel? row;
            try
            {
                change();
                _snapshot = snapshot;
                for (var i = 0; i < before.Length; i++)
                {
                    if (_model.Find(before[i].Id) is null) // left the catalog, not merely filtered out
                    {
                        _gone[before[i].Id] = (before[i], i);
                    }
                }

                row = selectedId is null ? null : _model.Find(selectedId);
                row = row is not null && Rows.Contains(row) ? row : null; // a selected program stays selected only while it is in the list (F-024 FR-8)
                SelectedRow = row;
                _selectedId = row?.Id;
            }
            finally
            {
                _rebuilding = false;
            }

            _selection.Set(row?.Program);
            var state = ProgramListModel.StateOf(snapshot, _model.CatalogCount, Rows.Count);
            State = state == ProgramsViewState.NoMatches && string.IsNullOrWhiteSpace(SearchText) ? ProgramsViewState.CategoryEmpty : state;
            OnPropertyChanged(nameof(CategoryEmptyText));
            Summary = SummaryFormatter.Format(Rows, _l);
            OnPropertyChanged(nameof(NoMatchesText));
            ListApplied?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Applying the program list failed; the list may be partly updated.");
            return false;
        }
    }

    private void ReportLoad(CatalogSnapshot snapshot)
    {
        var partial = string.Join(',', snapshot.Sources.Where(s => s.Value.State == SourceState.Partial).Select(s => s.Key).Order(StringComparer.Ordinal));
        if (partial != _warnedPartial)
        {
            _warnedPartial = partial;
            if (partial.Length > 0)
            {
                _log.LogWarning("Program sources with partial data: {Sources}.", partial);
            }
        }

        if (!_loadLogged && snapshot.Version > 0 && snapshot.Sources.Count > 0 && snapshot.Sources.Values.All(s => s.State != SourceState.Loading))
        {
            _loadLogged = true;
            _log.LogInformation("Programs: {Count}, user {Sid}", _model.CatalogCount, _environment.CurrentUserSid);
        }
    }

    private void OnLocalizerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            _ui.Post(RefreshLanguage);
        }
    }

    private void RefreshLanguage()
    {
        _model.RefreshTexts();
        OnPropertyChanged(nameof(MultiSelectText));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(CategoryEmptyText));
        Requery();
    }
}
