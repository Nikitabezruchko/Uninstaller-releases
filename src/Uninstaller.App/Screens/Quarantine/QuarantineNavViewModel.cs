using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Categories;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;

namespace Uninstaller.App.Screens.Quarantine;

/// <summary>The inspector of the quarantine screen (F-043 FR-4): it replaces the programs inspector while the screen is open.</summary>
public sealed class QuarantineInspectorViewModel(QuarantineScreenViewModel screen)
{
    public QuarantineScreenViewModel Screen { get; } = screen;
}

/// <summary>
/// F-043 FR-1: the "Quarantine" item of the side panel (with the number of records) and the way to the screen through the navigation
/// service (F-013 FR-11). Opening swaps the inspector of the shell; leaving the screen (any category, also the selected one) restores it.
/// </summary>
public sealed partial class QuarantineNavViewModel : ObservableObject, IDisposable
{
    private readonly INavigationService _navigation;
    private readonly ShellViewModel _shell;
    private readonly QuarantineScreenViewModel _screen;
    private readonly QuarantineInspectorViewModel _inspector;
    private readonly ProgramCategoriesViewModel _categories;
    private readonly ILocalizer _l;
    private readonly Extras.ExtrasScreenViewModel? _extras; // F-092, F-093: the item above
    private readonly Extras.ExtrasInspectorViewModel _extrasInspector = new();
    private object? _savedInspector;
    private bool _swapped;

    public QuarantineNavViewModel(
        INavigationService navigation, ShellViewModel shell, QuarantineScreenViewModel screen, QuarantineInspectorViewModel inspector,
        ProgramCategoriesViewModel categories, ILocalizer l, Disks.DisksViewModel? disks = null, Extras.ExtrasScreenViewModel? extras = null,
        Uninstall.UninstallCoordinator? removal = null, Batch.BatchCoordinator? batch = null)
    {
        // BUG-077-01: the summaries lead here. Both live as long as the application, as this object does.
        if (removal is not null)
        {
            removal.QuarantineRequested += request => _ = HandleAsync(request);
        }

        if (batch is not null)
        {
            batch.QuarantineRequested += request => _ = HandleAsync(request);
        }

        _extras = extras;
        _navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _screen = screen ?? throw new ArgumentNullException(nameof(screen));
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _categories = categories ?? throw new ArgumentNullException(nameof(categories));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        Disks = disks;
        _screen.RecordCountChanged += OnCountChanged;
        _navigation.PropertyChanged += OnNavigationChanged;
        _categories.QueryChanged += OnCategoryChanged;
        _categories.Reselected += OnCategoryChanged;
        _l.PropertyChanged += OnLocalizerChanged;
    }

    [ObservableProperty]
    private int _count;

    /// <summary>The drives shown above the item.</summary>
    public Disks.DisksViewModel? Disks { get; }

    public string Title => _l["Quarantine.Nav"];

    public string CounterText => Count.ToString(_l.Culture);

    /// <summary>How much the quarantine holds; null when nothing.</summary>
    public string? HeldText => _screen.Rows.Sum(r => r.Record.TotalBytes) is > 0 and var held ? _l.Format("Quarantine.Held", _l.FormatSize(held)) : null;

    public bool IsOpen => ReferenceEquals(_navigation.CurrentScreen, _screen);

    /// <summary>Null — there is no such item.</summary>
    public string? ExtrasTitle => _extras is null ? null : _l["Extras.Title"];

    public bool IsExtrasOpen => _extras is not null && ReferenceEquals(_navigation.CurrentScreen, _extras);

    /// <summary>Starts the first load so the counter is there before the screen is opened.</summary>
    public void Start() => _screen.Refresh();

    [RelayCommand]
    private void Open()
    {
        if (IsOpen)
        {
            return;
        }

        Show(_screen, _inspector);
        _screen.Refresh();
        OnPropertyChanged(nameof(IsOpen));
    }

    /// <summary>BUG-077-01: opens the screen on the records of a removal and, when asked, the question about erasing them.</summary>
    internal async Task HandleAsync(QuarantineRequest request)
    {
        if (!IsOpen)
        {
            Show(_screen, _inspector);
            OnPropertyChanged(nameof(IsOpen));
        }

        await _screen.ShowRecordsAsync(request);
    }

    [RelayCommand]
    private void OpenExtras()
    {
        if (_extras is null || IsExtrasOpen)
        {
            return;
        }

        Show(_extras, _extrasInspector);
        _extras.Refresh();
        OnPropertyChanged(nameof(IsExtrasOpen));
    }

    /// <summary>From one of the two screens to the other: the way back stays the one to the programs.</summary>
    private void Show(ScreenViewModel screen, object inspector)
    {
        var fromOther = IsOpen || IsExtrasOpen;
        if (!fromOther)
        {
            _savedInspector = _shell.InspectorContent;
        }

        _shell.InspectorContent = inspector;
        _swapped = true;
        _navigation.NavigateTo(screen, addToHistory: !fromOther);
    }

    private void Close()
    {
        if (IsOpen || IsExtrasOpen)
        {
            _navigation.GoBack();
        }
    }

    public void Dispose()
    {
        _screen.RecordCountChanged -= OnCountChanged;
        _navigation.PropertyChanged -= OnNavigationChanged;
        _categories.QueryChanged -= OnCategoryChanged;
        _categories.Reselected -= OnCategoryChanged;
        _l.PropertyChanged -= OnLocalizerChanged;
    }

    private void OnCountChanged(object? sender, EventArgs e)
    {
        Count = _screen.Rows.Count;
        OnPropertyChanged(nameof(CounterText));
        OnPropertyChanged(nameof(HeldText));
    }

    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(INavigationService.CurrentScreen))
        {
            return;
        }

        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(IsExtrasOpen));

        // The removal of a lost program puts its own panel here and brings back what it found: that is not leaving.
        if (_swapped && !IsOpen && !IsExtrasOpen && (_shell.InspectorContent == _inspector || _shell.InspectorContent == _extrasInspector))
        {
            _swapped = false;
            _shell.InspectorContent = _savedInspector;
            _savedInspector = null;
        }

        // Back on another screen (for example after an uninstall): the counter is read again so it is not stale.
        if (!IsOpen && !_screen.IsBusy)
        {
            _screen.Refresh();
        }
    }

    // A category clicked in the side panel (also the selected one) takes the user back to the programs.
    private void OnCategoryChanged(object? sender, EventArgs e) => Close();

    private void OnLocalizerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            OnPropertyChanged(nameof(Title));
            OnPropertyChanged(nameof(ExtrasTitle));
            OnPropertyChanged(nameof(CounterText));
        }
    }
}
