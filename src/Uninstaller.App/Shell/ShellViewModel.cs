using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Services;
using Uninstaller.App.SettingsWindow;
using Uninstaller.App.Theming;
using Uninstaller.App.Updates;

namespace Uninstaller.App.Shell;

/// <summary>State of the main window: the current screen and the content of the side panel and the inspector.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly INavigationService _navigation;
    private readonly IUiDispatcher _ui;

    [ObservableProperty]
    private ScreenViewModel? _currentScreen;

    /// <summary>Set by later features (F-023, F-025); null — an empty panel.</summary>
    [ObservableProperty]
    private object? _sidebarContent;

    /// <summary>The bottom of the side panel (F-043: the "Quarantine" item); null — nothing.</summary>
    [ObservableProperty]
    private object? _sidebarFooter;

    [ObservableProperty]
    private object? _inspectorContent;

    /// <summary>False while the removal flow is on screen (F-061 FR-1): the menu cannot take the user away.</summary>
    [ObservableProperty]
    private bool _isSidebarEnabled = true;

    public ShellViewModel(INavigationService navigation, IUiDispatcher ui, DialogHostViewModel dialogs,
        SettingsWindowService? settings = null, UpdateBannerViewModel? updates = null, ThemeSwitch? theme = null, UiNotices? notices = null)
    {
        Notices = notices ?? new UiNotices();
        Updates = updates;
        Theme = theme;
        ArgumentNullException.ThrowIfNull(navigation);
        ArgumentNullException.ThrowIfNull(ui);
        ArgumentNullException.ThrowIfNull(dialogs);
        _navigation = navigation;
        _ui = ui;
        Dialogs = dialogs;
        if (settings is not null)
        {
            // F-062 FR-1: the gear and Ctrl+,. Not while another dialog is on screen: a second one would only wait in the queue.
            var open = new AsyncRelayCommand(settings.OpenAsync, () => !Dialogs.HasDialog);
            OpenSettingsCommand = open;
            dialogs.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(DialogHostViewModel.Current))
                {
                    open.NotifyCanExecuteChanged();
                }
            };
        }

        _navigation.NavigateTo(new EmptyScreenViewModel(), addToHistory: false); // F-013 FR-12
        _currentScreen = _navigation.CurrentScreen;
        _navigation.PropertyChanged += OnNavigationChanged;
    }

    public DialogHostViewModel Dialogs { get; }

    /// <summary>F-081: the banner; null when the shell was built without it.</summary>
    public UpdateBannerViewModel? Updates { get; }

    /// <summary>The toast and the just removed programs.</summary>
    public UiNotices Notices { get; }

    /// <summary>The light/dark button; null when the shell was built without it.</summary>
    public ThemeSwitch? Theme { get; }

    /// <summary>F-062: the settings window; null when the shell was built without it.</summary>
    public IAsyncRelayCommand? OpenSettingsCommand { get; }

    /// <summary>F5: the current screen re-reads its data, if it can (F-026 FR-8).</summary>
    [RelayCommand]
    private void Refresh() => (CurrentScreen as IRefreshableScreen)?.Refresh();

    // The property changes only on the UI thread, whichever thread navigated (AC-6).
    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(INavigationService.CurrentScreen))
        {
            _ui.Post(() => CurrentScreen = _navigation.CurrentScreen);
        }
    }
}
