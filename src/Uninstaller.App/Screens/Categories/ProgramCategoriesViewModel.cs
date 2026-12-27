using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Settings;
using Wpf.Ui.Controls;

namespace Uninstaller.App.Screens.Categories;

/// <summary>One item of the side menu.</summary>
public sealed partial class CategoryItem(ProgramCategory category, SymbolRegular icon, string title) : ObservableObject
{
    public ProgramCategory Category { get; } = category;

    public SymbolRegular Icon { get; } = icon;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Counter))]
    [NotifyPropertyChangedFor(nameof(IsAbsent))]
    private int _count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Counter))]
    private bool _isLoading;

    [ObservableProperty]
    private string _title = title;

    /// <summary>The counter text; null until the source of the category is read for the first time (the view shows an indicator instead).</summary>
    public string? Counter => IsLoading ? null : Count.ToString(System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>"Since the last start" is in the menu only when there is something in it.</summary>
    public bool IsAbsent => Category == ProgramCategory.New && Count == 0;
}

/// <summary>
/// F-023: the category menu. Owns the selection, the counters (recounted for every snapshot, not affected by the search text) and the
/// predicate that goes into the list query. The "show system components" setting is read when counting and on settings changes.
/// UI thread only (settings notifications are marshalled).
/// </summary>
public sealed partial class ProgramCategoriesViewModel : ObservableObject, IDisposable
{
    private const string StoreSource = "store";

    private readonly ISettingsStore _settings;
    private readonly TimeProvider _time;
    private readonly ILocalizer _l;
    private readonly IUiDispatcher _ui;
    private readonly ILogger<ProgramCategoriesViewModel> _log;
    private CategoryContext _context;
    private CatalogSnapshot _snapshot = CatalogSnapshot.Empty;
    private Func<InstalledProgram, bool> _predicate = _ => true;
    private bool? _announcedShowSystem; // the value of the last change notification (the store may lag behind it)
    private readonly NewPrograms? _newPrograms;
    private IReadOnlySet<ProgramId>? _newIds;
    private bool _awaitingPrevious;
    private bool _fallingBack;
    private bool _storeRead;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(EmptyText))]
    private CategoryItem _selected;

    public ProgramCategoriesViewModel(ISettingsStore settings, TimeProvider time, ILocalizer l, IUiDispatcher ui, ILogger<ProgramCategoriesViewModel> log,
        NewPrograms? newPrograms = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _newPrograms = newPrograms;
        Items =
        [
            new(ProgramCategory.All, SymbolRegular.Grid24, _l["Category.All"]),
            new(ProgramCategory.Apps, SymbolRegular.Apps24, _l["Category.Apps"]),
            new(ProgramCategory.New, SymbolRegular.Sparkle24, _l["Category.New"]),
            new(ProgramCategory.Recent, SymbolRegular.Clock24, _l["Category.Recent"]),
            new(ProgramCategory.Large, SymbolRegular.Database24, _l["Category.Large"]),
            new(ProgramCategory.Games, SymbolRegular.Games24, _l["Category.Games"]),
            new(ProgramCategory.Store, SymbolRegular.ShoppingBag24, _l["Category.Store"]),
            new(ProgramCategory.System, SymbolRegular.Settings24, _l["Category.System"]),
            new(ProgramCategory.Hidden, SymbolRegular.EyeOff24, _l["Category.Hidden"]),
            new(ProgramCategory.Broken, SymbolRegular.Warning24, _l["Category.Broken"]),
        ];
        _selected = Items[0];
        _context = ReadContext();
        RebuildPredicate();
        _settings.Changed += OnSettingsChanged;
        _l.PropertyChanged += OnLocalizerChanged;
    }

    public IReadOnlyList<CategoryItem> Items { get; }

    public string GroupTitle => _l["Category.Group"];

    public string Title => Selected.Title;

    /// <summary>Raised when the selection or the system-components setting changes: the list must be queried again.</summary>
    public event EventHandler? QueryChanged;

    /// <summary>The selected category was clicked again: the selection stays, but another screen (the quarantine) gives way to the programs.</summary>
    public event EventHandler? Reselected;

    /// <summary>A click (or Enter / Space) on an item; a new item is handled by the selection itself.</summary>
    public void Choose(CategoryItem item)
    {
        if (ReferenceEquals(item, Selected))
        {
            Reselected?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Membership of the selected category (also "All": hidden and, by the setting, system programs are not in it).</summary>
    public Func<InstalledProgram, bool> Predicate => _predicate;

    public string EmptyText => Selected.Category switch
    {
        ProgramCategory.Apps => _l["Category.EmptyApps"],
        ProgramCategory.Games => _l["Category.EmptyGames"],
        ProgramCategory.Store when _snapshot.Sources.TryGetValue(StoreSource, out var store) && store.State == SourceState.Failed => _l["Category.StoreFailed"],
        _ => _l["Category.Empty"],
    };

    public void Dispose()
    {
        _settings.Changed -= OnSettingsChanged;
        _l.PropertyChanged -= OnLocalizerChanged;
    }

    /// <summary>Counters for a snapshot (one pass). The date of "recent" is today's; it is renewed with every snapshot.</summary>
    public void Recount(CatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        _newIds = _newPrograms?.Observe(snapshot);
        RecountWhenPreviousIsRead();
        _context = ReadContext();
        RebuildPredicate();
        var counts = CategoryRules.Count(snapshot.Programs, _context);
        SourceState? storeState = snapshot.Sources.TryGetValue(StoreSource, out var store) ? store.State : null;
        var storeLoading = storeState == SourceState.Loading && !_storeRead; // a re-read keeps the old number
        _storeRead |= storeState is not null and not SourceState.Loading;
        foreach (var item in Items)
        {
            item.Count = counts[(int)item.Category];
            item.IsLoading = item.Category == ProgramCategory.Store && storeLoading;
        }

        OnPropertyChanged(nameof(EmptyText));
        if (Selected.IsAbsent)
        {
            _fallingBack = true; // the caller queries the list itself; a query from here would run inside its update
            Selected = Items[0];
            _fallingBack = false;
        }
    }

    private void RecountWhenPreviousIsRead()
    {
        if (_newPrograms is not { Loaded.IsCompleted: false } pending || _awaitingPrevious)
        {
            return;
        }

        _awaitingPrevious = true;
        pending.Loaded.ContinueWith(
            _ => _ui.Post(() =>
            {
                Recount(_snapshot);
                QueryChanged?.Invoke(this, EventArgs.Empty);
            }),
            TaskScheduler.Default);
    }

    partial void OnSelectedChanged(CategoryItem value)
    {
        RebuildPredicate();
        if (!_fallingBack)
        {
            QueryChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildPredicate()
    {
        var category = Selected?.Category ?? ProgramCategory.All;
        var context = _context;
        _predicate = program => CategoryRules.Matches(program, category, context);
    }

    private CategoryContext ReadContext()
    {
        var showSystem = false; // the default of F-004; also when the settings are not loaded yet or unreadable
        try
        {
            showSystem = _announcedShowSystem ?? _settings.Current.ShowSystemComponents;
        }
        catch (InvalidOperationException)
        {
            // not loaded yet
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Settings are unavailable; system components stay hidden.");
        }

        return new CategoryContext(showSystem, DateOnly.FromDateTime(_time.GetLocalNow().DateTime).AddDays(-CategoryRules.RecentDays), _newIds);
    }

    // Pool thread: only marshal to the UI thread (F-023 FR-3, ≤ 1 s).
    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs e)
    {
        if (e.Previous.ShowSystemComponents == e.Current.ShowSystemComponents)
        {
            return;
        }

        var announced = e.Current.ShowSystemComponents;
        _ui.Post(() =>
        {
            _announcedShowSystem = announced;
            Recount(_snapshot);
            QueryChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void OnLocalizerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            _ui.Post(() =>
            {
                foreach (var item in Items)
                {
                    item.Title = _l["Category." + item.Category];
                }

                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(GroupTitle));
                OnPropertyChanged(nameof(EmptyText));
            });
        }
    }
}
