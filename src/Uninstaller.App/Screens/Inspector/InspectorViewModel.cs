using System.ComponentModel;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Inspector;

/// <summary>
/// F-025: the right panel for the selected program. The facts come from the snapshot (no I/O on the UI thread); whether the folder can be
/// opened is checked in the background. "Open folder / site" run off the UI thread through <see cref="IShellLauncher"/>; a
/// failure is a dialog plus a log line. The removal button calls the registered handler (F-058) and does nothing without one (FR-9).
/// </summary>
public sealed partial class InspectorViewModel : ObservableObject, IDisposable
{
    private const int IconSize = 48;

    private readonly ProgramSelection _selection;
    private readonly InstallFolderProbe _probe;
    private readonly IShellLauncher _shell;
    private readonly IDialogService _dialogs;
    private readonly ProgramIconService _icons;
    private readonly IconImageFactory _images;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly ILogger<InspectorViewModel> _log;
    private readonly IRemoveActionHandler? _remove;

    private InstalledProgram? _program;
    private CancellationTokenSource _cts = new();
    private Uri? _siteUrl;
    private FolderAvailability _folderState = FolderAvailability.NotSpecified;
    private bool _folderChecked;
    private Task _probeTask = Task.CompletedTask;
    private readonly IInstallerInspector _installer;
    private Task _installerTask = Task.CompletedTask;
    private int _probeGeneration;
    private readonly IProgramInsights? _insights;
    private readonly TimeProvider _time;
    private InstallerInfo? _info;
    private ProgramInsight? _insight;
    private Task _insightTask = Task.CompletedTask;

    [ObservableProperty]
    private bool _hasProgram;

    [ObservableProperty]
    private InspectorFacts? _facts;

    [ObservableProperty]
    private ImageSource? _icon;

    [ObservableProperty]
    private bool _canOpenFolder;

    [ObservableProperty]
    private string _folderTip = string.Empty;

    [ObservableProperty]
    private bool _canOpenSite;

    [ObservableProperty]
    private string _siteTip = string.Empty;

    public InspectorViewModel(
        ProgramSelection selection,
        InstallFolderProbe probe,
        IShellLauncher shell,
        IDialogService dialogs,
        ProgramIconService icons,
        IconImageFactory images,
        IUiDispatcher ui,
        ILocalizer l,
        ILogger<InspectorViewModel> log,
        IEnumerable<IRemoveActionHandler> remove,
        IInstallerInspector installer,
        IProgramInsights? insights = null,
        TimeProvider? time = null)
    {
        _selection = selection ?? throw new ArgumentNullException(nameof(selection));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        _icons = icons ?? throw new ArgumentNullException(nameof(icons));
        _images = images ?? throw new ArgumentNullException(nameof(images));
        _ui = ui ?? throw new ArgumentNullException(nameof(ui));
        _l = l ?? throw new ArgumentNullException(nameof(l));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _remove = remove?.FirstOrDefault();
        _installer = installer;
        _insights = insights;
        _time = time ?? TimeProvider.System;
        OpenFolderCommand = new AsyncRelayCommand(OpenFolderAsync, () => CanOpenFolder);
        OpenSiteCommand = new AsyncRelayCommand(OpenSiteAsync, () => CanOpenSite);
        RemoveCommand = new AsyncRelayCommand(RemoveAsync, () => CanRemove);
        _selection.PropertyChanged += OnSelectionChanged;
        _l.PropertyChanged += OnLocalizerChanged;
        if (_remove is not null)
        {
            _remove.CanExecuteChanged += OnRemoveAvailabilityChanged;
        }

        Show(_selection.Current);
    }

    public IAsyncRelayCommand OpenFolderCommand { get; }

    public IAsyncRelayCommand OpenSiteCommand { get; }

    public IAsyncRelayCommand RemoveCommand { get; }

    public bool CanRemove => _program is { } p && _remove?.CanExecute(p) == true;

    // Null, never an empty text: WPF shows an empty tooltip as a small blank box.
    public string? RemoveTip => CanRemove ? null : _l[_remove?.UnavailableTipKey ?? "Inspector.Tip.Soon"];

    public string EmptyText => _l["Inspector.Empty"];

    /// <summary>Completes when the background folder check of the current program has posted its result (tests, shutdown).</summary>
    public async Task WhenIdleAsync()
    {
        try
        {
            await Task.WhenAll(_probeTask, _installerTask, _insightTask);
        }
        catch (OperationCanceledException)
        {
            // another program was selected meanwhile
        }
    }

    public void Dispose()
    {
        _selection.PropertyChanged -= OnSelectionChanged;
        _l.PropertyChanged -= OnLocalizerChanged;
        if (_remove is not null)
        {
            _remove.CanExecuteChanged -= OnRemoveAvailabilityChanged;
        }

        _cts.Cancel();
        _cts.Dispose();
    }

    private void OnSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProgramSelection.Current))
        {
            Show(_selection.Current);
        }
    }

    private void OnRemoveAvailabilityChanged(object? sender, EventArgs e) =>
        _ui.Post(() =>
        {
            RaiseRemoveChanged();
            NotifyCommands();
        });

    private void OnLocalizerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ILocalizer.Culture))
        {
            _ui.Post(() => Show(_program, forceRefresh: true));
        }
    }

    private void Show(InstalledProgram? program, bool forceRefresh = false)
    {
        var same = program is not null && _program is not null && program.Id == _program.Id;
        var locationChanged = !same || program!.Data.InstallLocation != _program!.Data.InstallLocation;
        _program = program;
        HasProgram = program is not null;
        if (!same)
        {
            (_info, _insight) = (null, null);
        }

        Facts = program is null ? null : FactsOf(program);
        _siteUrl = program is null ? null : PublisherUrl.From(program.Data);
        CanOpenSite = _siteUrl is not null;
        SiteTip = _siteUrl?.AbsoluteUri ?? _l["Inspector.Tip.SiteNone"];
        RaiseRemoveChanged();
        NotifyCommands();

        if (program is null)
        {
            CancelBackground();
            Icon = null;
            CanOpenFolder = false;
            FolderTip = string.Empty;
            _folderChecked = false;
            return;
        }

        if (!same)
        {
            CancelBackground();
            Icon = null;
            StartIcon(program, _cts.Token);
        }

        _installerTask = InspectAsync(program, _cts.Token);
        StartInsights(program, _cts.Token);
        if (locationChanged || !_folderChecked)
        {
            if (!same || !_folderChecked)
            {
                // Another program (or nothing checked yet): not available until the background check says so (NFR-1).
                CanOpenFolder = false;
                FolderTip = _l["Inspector.Tip.FolderNotFound"];
            }

            _folderChecked = false;
            StartProbe(program, _cts.Token);
        }
        else if (forceRefresh)
        {
            ApplyFolder(_folderState);
        }
    }

    private InspectorFacts FactsOf(InstalledProgram program) =>
        InspectorFacts.From(program, _l, _info, _insight, _time.GetUtcNow());

    private void StartInsights(InstalledProgram program, CancellationToken ct)
    {
        if (_insights is not { } insights)
        {
            return;
        }

        _insightTask = Task.Run(
            () =>
            {
                try
                {
                    var insight = insights.Read(program.Data);
                    _ui.Post(() =>
                    {
                        if (!ct.IsCancellationRequested && ReferenceEquals(program, _program))
                        {
                            _insight = insight;
                            Facts = FactsOf(program);
                        }
                    });
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "Reading the insights of {Program} failed.", program.Id);
                }
            },
            ct);
    }

    private async Task InspectAsync(InstalledProgram program, CancellationToken ct)
    {
        try
        {
            var info = await _installer.InspectAsync(program, ct).ConfigureAwait(false);
            _ui.Post(() =>
            {
                if (!ct.IsCancellationRequested && ReferenceEquals(program, _program))
                {
                    _info = info;
                    Facts = FactsOf(program);
                }
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Checking the installer of {Program} failed.", program.Id);
        }
    }

    private void CancelBackground()
    {
        _cts.Cancel();
        _cts.Dispose();
        _cts = new CancellationTokenSource();
    }

    private void StartProbe(InstalledProgram program, CancellationToken ct)
    {
        var generation = ++_probeGeneration; // a newer check of the same program makes an older result stale (R1-4)
        _probeTask = Task.Run(
            () =>
            {
                try
                {
                    var result = _probe.Probe(program.Data);
                    _ui.Post(() =>
                    {
                        if (!ct.IsCancellationRequested && generation == _probeGeneration)
                        {
                            _folderChecked = true;
                            _folderState = result.State;
                            ApplyFolder(result.State);
                        }
                    });
                }
                catch (Exception e)
                {
                    _log.LogError(e, "Checking the install folder of {Program} failed.", program.Id);
                }
            },
            ct);
    }

    private void ApplyFolder(FolderAvailability state)
    {
        CanOpenFolder = state == FolderAvailability.Available;
        FolderTip = _l[state switch
        {
            FolderAvailability.Available => "Inspector.Tip.OpenFolder",
            FolderAvailability.NotSpecified => "Inspector.Tip.FolderNotSpecified",
            _ => "Inspector.Tip.FolderNotFound",
        }];
        NotifyCommands();
    }

    private void StartIcon(InstalledProgram program, CancellationToken ct)
    {
        _ = Task.Run(
            async () =>
            {
                try
                {
                    var data = await _icons.GetAsync(program.Data, IconSize, ct);
                    var image = data is null ? null : _images.Create(data, IconSize);
                    if (image is not null && !ct.IsCancellationRequested)
                    {
                        _ui.Post(() =>
                        {
                            if (!ct.IsCancellationRequested)
                            {
                                Icon = image;
                            }
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    // another program was selected
                }
                catch (Exception e)
                {
                    _log.LogDebug(e, "The icon of {Program} could not be shown.", program.Id);
                }
            },
            ct);
    }

    private void RaiseRemoveChanged()
    {
        OnPropertyChanged(nameof(CanRemove));
        OnPropertyChanged(nameof(RemoveTip));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void NotifyCommands()
    {
        OpenFolderCommand.NotifyCanExecuteChanged();
        OpenSiteCommand.NotifyCanExecuteChanged();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    // ---- actions ----

    private async Task OpenFolderAsync()
    {
        if (_program is not { } program || !CanOpenFolder)
        {
            return;
        }

        await RunOpenAsync(
            () =>
            {
                // The program may have changed since the check: look again right before opening (S-19).
                if (_probe.Probe(program.Data) is { State: FolderAvailability.Available, Path: { } path })
                {
                    _shell.OpenFolder(path);
                }
            },
            program);
    }

    private async Task OpenSiteAsync()
    {
        if (_program is not { } program || PublisherUrl.From(program.Data) is not { } url)
        {
            return;
        }

        await RunOpenAsync(() => _shell.OpenUrl(url), program);
    }

    // F-058: with no handler (or one that refuses) nothing happens — no dialog, no service, no log line (FR-9, S-12).
    private async Task RemoveAsync()
    {
        if (_program is { } program && _remove is { } handler && handler.CanExecute(program))
        {
            await handler.ExecuteAsync(program);
        }
    }

    /// <summary>Runs the shell action off the UI thread; a failure is logged and shown, the application goes on. True — no failure.</summary>
    private async Task<bool> RunOpenAsync(Action action, InstalledProgram program)
    {
        try
        {
            await Task.Run(action);
            return true;
        }
        catch (Exception e)
        {
            _log.LogError(e, "Opening an item of {Program} failed.", program.Id);
            ShowDialog("Error.OpenFailed.Title", "Error.OpenFailed.Message", DialogSeverity.Error);
            return false;
        }
    }

    private void ShowDialog(string titleKey, string messageKey, DialogSeverity severity) =>
        _ui.Post(() =>
        {
            try
            {
                _ = _dialogs.ShowAsync(new MessageDialogViewModel(_l, severity, _l[titleKey], _l[messageKey], _log));
            }
            catch (Exception e)
            {
                _log.LogError(e, "Showing a dialog failed.");
            }
        });
}
