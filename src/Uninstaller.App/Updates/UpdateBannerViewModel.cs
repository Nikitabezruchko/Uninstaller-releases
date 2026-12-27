using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Services;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Updates;

namespace Uninstaller.App.Updates;

public enum UpdateBannerState
{
    Hidden,
    Available,
    Downloading,
    Ready,
}

/// <summary>
/// F-081 FR-4…FR-6: the one state of the update in the application (the banner of the shell; the settings window checks through
/// it). Nothing is downloaded or started without a press; one press does both. Members are used on the UI thread.
/// </summary>
public sealed partial class UpdateBannerViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan GatePeriod = TimeSpan.FromSeconds(1);

    private readonly UpdateConfig _config;
    private readonly UpdateChecker _checker;
    private readonly UpdateDownloader _downloader;
    private readonly UpdateInstaller _installer;
    private readonly IUpdateInstallGate _gate;
    private readonly ISettingsStore _settings;
    private readonly IDialogService _dialogs;
    private readonly ILocalizer _l;
    private readonly IUiDispatcher _ui;
    private readonly TimeProvider _time;
    private readonly Action _closeApplication;
    private readonly ILogger<UpdateBannerViewModel> _log;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private CancellationTokenSource? _download;
    private UpdateManifest? _manifest;
    private ITimer? _gateTimer;
    private bool _dismissed;
    private string? _messageKey;

    [ObservableProperty]
    private UpdateBannerState _state;

    /// <summary>0..100.</summary>
    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isBlocked;

    public UpdateBannerViewModel(
        UpdateConfig config, UpdateChecker checker, UpdateDownloader downloader, UpdateInstaller installer, IUpdateInstallGate gate,
        ISettingsStore settings, IDialogService dialogs, ILocalizer l, IUiDispatcher ui, TimeProvider time, Action closeApplication,
        ILogger<UpdateBannerViewModel> log)
    {
        _config = config;
        _checker = checker;
        _downloader = downloader;
        _installer = installer;
        _gate = gate;
        _settings = settings;
        _dialogs = dialogs;
        _l = l;
        _ui = ui;
        _time = time;
        _closeApplication = closeApplication;
        _log = log;
        l.PropertyChanged += (_, _) => OnPropertyChanged(string.Empty);
    }

    public bool IsConfigured => _config.IsActive;

    public string VersionText => _l.Format("Update.CurrentVersion", _config.Current.ToString());

    public bool IsVisible => State != UpdateBannerState.Hidden && !_dismissed;

    public bool IsAvailable => State == UpdateBannerState.Available;

    public bool IsDownloading => State == UpdateBannerState.Downloading;

    public bool IsReady => State == UpdateBannerState.Ready;

    public string Title => _manifest is null
        ? string.Empty
        : _l.Format(IsReady ? "Update.Banner.Ready" : "Update.Banner.Available", _manifest.Version.ToString());

    /// <summary>Plain text of the signed manifest.</summary>
    public string Notes => _manifest is null ? string.Empty : _l.Culture.TwoLetterISOLanguageName == "ru" ? _manifest.NotesRu : _manifest.NotesEn;

    public string? Message => IsBlocked && IsReady ? _l["Update.Blocked"]
        : _messageKey is null ? null
        : _messageKey == "Update.Error.Folder" ? _l.Format(_messageKey, _installer.FolderPath) : _l[_messageKey];

    /// <summary>One check at a time; a manual one shows a banner hidden by "Later" again.</summary>
    public async Task<UpdateCheckResult> CheckAsync(bool manual)
    {
        await _checking.WaitAsync();
        try
        {
            var result = await Task.Run(() => _checker.CheckAsync(manual));
            if (manual)
            {
                _dismissed = false;
            }

            // A download, a ready package or an installation keeps its manifest.
            if (result.Status == UpdateCheckStatus.Available && State is UpdateBannerState.Hidden or UpdateBannerState.Available)
            {
                _manifest = result.Manifest;
                _messageKey = null;
                State = UpdateBannerState.Available;
            }

            OnPropertyChanged(string.Empty);
            return result;
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>"Update" of the settings window: the same as the press on the banner, which is shown again if "Later" hid it.</summary>
    public async Task StartAsync()
    {
        _dismissed = false;
        OnPropertyChanged(nameof(IsVisible));
        if (IsAvailable)
        {
            await DownloadAsync();
        }
        else if (CanInstall())
        {
            await InstallAsync();
        }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (State != UpdateBannerState.Available || _manifest is not { } manifest)
        {
            return;
        }

        using var cancel = new CancellationTokenSource();
        _download = cancel;
        _messageKey = null;
        Progress = 0;
        State = UpdateBannerState.Downloading;
        var progress = new Progress<double>(value => Progress = value * 100);
        var status = await _downloader.DownloadAsync(manifest, progress, cancel.Token);
        _download = null;
        _messageKey = status switch
        {
            UpdateDownloadStatus.Damaged => "Update.Error.Damaged",
            UpdateDownloadStatus.Failed => "Update.Error.Download",
            _ => null,
        };
        State = status == UpdateDownloadStatus.Ready ? UpdateBannerState.Ready : UpdateBannerState.Available;
        OnPropertyChanged(nameof(Message));
        if (State == UpdateBannerState.Ready)
        {
            // The same press installs. While something blocks it, the banner stays with its own button.
            await RefreshGateAsync();
            if (CanInstall())
            {
                await InstallAsync();
            }
        }
    }

    [RelayCommand]
    private void CancelDownload() => _download?.Cancel();

    [RelayCommand]
    private void Later()
    {
        _dismissed = true;
        OnPropertyChanged(nameof(IsVisible));
    }

    [RelayCommand]
    private async Task SkipAsync()
    {
        if (State != UpdateBannerState.Available || _manifest is not { } manifest)
        {
            return;
        }

        State = UpdateBannerState.Hidden;
        try
        {
            await _settings.UpdateAsync(s => s with { SkippedUpdateVersion = manifest.Version.ToString() });
        }
#pragma warning disable CA1031 // FR-7: the version is offered again next time.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.LogWarning(e, "The skipped version could not be saved.");
        }
    }

    private bool CanInstall() => IsReady && !IsBlocked;

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (!IsReady || _manifest is not { } manifest)
        {
            return;
        }

        try
        {
            var dialog = new InstallUpdateViewModel(_l, manifest.Version, ct => _installer.InstallAsync(manifest, ct), _log);
            await _dialogs.ShowAsync(dialog);
            if (dialog.Installation is not { } installation)
            {
                return;
            }

            var status = await installation;
            _messageKey = status switch
            {
                UpdateInstallStatus.Damaged => "Update.Error.Damaged",
                UpdateInstallStatus.StartFailed => "Update.Error.Start",
                UpdateInstallStatus.Failed => "Update.Error.Install",
                UpdateInstallStatus.FolderNotClean => "Update.Error.Folder",
                _ => null,
            };
            if (status == UpdateInstallStatus.Damaged)
            {
                State = UpdateBannerState.Available;
            }

            OnPropertyChanged(nameof(Message));
            if (status == UpdateInstallStatus.Blocked)
            {
                IsBlocked = true;
            }
            else if (status == UpdateInstallStatus.Started)
            {
                _closeApplication();
            }
        }
#pragma warning disable CA1031 // FR-7
        catch (Exception e)
#pragma warning restore CA1031
        {
            _log.LogError(e, "The installation of the update failed.");
        }
    }

    /// <summary>The state of the button only: the decision is taken by the installer.</summary>
    internal async Task RefreshGateAsync()
    {
        if (IsReady)
        {
            IsBlocked = await _gate.IsBlockedAsync();
        }
    }

    partial void OnStateChanged(UpdateBannerState value)
    {
        _gateTimer?.Dispose();
        _gateTimer = value == UpdateBannerState.Ready
            ? _time.CreateTimer(_ => _ui.Post(() => _ = RefreshGateAsync()), null, GatePeriod, GatePeriod)
            : null;
        IsBlocked = false;
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(IsDownloading));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Notes));
        InstallCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBlockedChanged(bool value)
    {
        OnPropertyChanged(nameof(Message));
        InstallCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _gateTimer?.Dispose();
        _download?.Cancel();
        _checking.Dispose();
    }
}
