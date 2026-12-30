using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Screens.Uninstall;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Batch;

/// <summary>F-076 FR-1: the right panel while two or more programs are checked ("Selected: N" and "Remove selected").</summary>
public sealed partial class BatchSelectionPanel : ObservableObject
{
    private readonly BatchChecks _checks;
    private readonly BatchCoordinator _coordinator;
    private readonly ILocalizer _l;

    internal BatchSelectionPanel(BatchChecks checks, BatchCoordinator coordinator, ILocalizer l)
    {
        _checks = checks;
        _coordinator = coordinator;
        _l = l;
        l.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ILocalizer.Culture))
            {
                Refresh();
            }
        };
    }

    public string Title => _l.Format("Batch.Selected", _checks.Count);

    public string Hint => _l.Format("Batch.Selected.Hint", _checks.Limit);

    public IReadOnlyList<string> Names => [.. _checks.BuildQueue().Select(p => p.DisplayName)];

    /// <summary>Counts and the names are read again.</summary>
    public void Refresh()
    {
        OnPropertyChanged(string.Empty);
        RemoveCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private Task RemoveAsync() => _coordinator.StartAsync();

    private bool CanRemove() => !_coordinator.IsBusy;

    [RelayCommand]
    private void Clear() => _checks.Clear();
}

/// <summary>
/// F-076 FR-3, FR-4: "Remove selected" — one confirmation for the whole batch, then the flow screen with the queue. Nothing is started without
/// the "Remove N programs" answer of the dialog (AC-2). The inspector is swapped for the selection panel while two or more programs are
/// checked. UI thread only. It is also the window close guard of the batch (F-061 FR-11 through the abort of the run).
/// </summary>
public sealed class BatchCoordinator : IWindowCloseGuard
{
    private readonly BatchUninstaller _batch;
    private readonly UninstallWorkflow _workflow;
    private readonly IUninstallerCheck _check;
    private readonly ProgramCatalog _catalog;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _navigation;
    private readonly ShellViewModel _shell;
    private readonly ISettingsStore _settings;
    private readonly ProgramIconService _icons;
    private readonly IconImageFactory _images;
    private readonly IUiDispatcher _ui;
    private readonly ILocalizer _l;
    private readonly IReadOnlyList<IUninstallWarningProvider> _warnings;
    private readonly BatchChecks _checks;
    private readonly InspectorViewModel _inspector;
    private readonly ILogger<BatchCoordinator> _log;
    private readonly ResultPathActions? _pathActions;
    private bool _confirming;

    public BatchCoordinator(
        BatchUninstaller batch, UninstallWorkflow workflow, IUninstallerCheck check, ProgramCatalog catalog, IDialogService dialogs,
        INavigationService navigation, ShellViewModel shell, ISettingsStore settings, ProgramIconService icons, IconImageFactory images,
        IUiDispatcher ui, ILocalizer l, IEnumerable<IUninstallWarningProvider> warnings, BatchChecks checks, InspectorViewModel inspector,
        ILogger<BatchCoordinator> log, ResultPathActions? pathActions = null)
    {
        _batch = batch;
        _workflow = workflow;
        _check = check;
        _catalog = catalog;
        _dialogs = dialogs;
        _navigation = navigation;
        _shell = shell;
        _settings = settings;
        _icons = icons;
        _images = images;
        _ui = ui;
        _l = l;
        _warnings = [.. warnings];
        _checks = checks;
        _inspector = inspector;
        _log = log;
        _pathActions = pathActions;
        Panel = new BatchSelectionPanel(checks, this, l);
        checks.IsBusy = () => IsBusy;
        checks.Changed += OnChecksChanged;
    }

    public BatchSelectionPanel Panel { get; }

    /// <summary>BUG-077-01: the summary of a finished batch asks for the quarantine screen.</summary>
    public event Action<Screens.Quarantine.QuarantineRequest>? QuarantineRequested;

    /// <summary>The flow on screen; null outside of it.</summary>
    public BatchFlowViewModel? Flow { get; private set; }

    /// <summary>F-094: also after it was left, for a problem report.</summary>
    internal BatchFlowViewModel? LastFlow { get; private set; }

    /// <summary>A confirmation, a batch or a single scenario of F-054 is in progress (F-076 FR-2, FR-4).</summary>
    public bool IsBusy => _confirming || Flow is not null || _batch.IsActive || _workflow.IsActive;

    public bool NeedsConfirmation => Flow is { IsSummary: false };

    public Task<bool> ConfirmCloseAsync() => Flow is { } flow ? flow.ConfirmCloseAsync() : Task.FromResult(true);

    /// <summary>The checked programs in the order of the list; the confirmation; then the batch (FR-3, FR-4).</summary>
    public async Task StartAsync()
    {
        if (IsBusy || _checks.Count == 0)
        {
            return;
        }

        _confirming = true;
        Panel.Refresh();
        try
        {
            // The dialog and the run get the same programs of the same snapshot: what was shown is what runs. The queue is fixed here (FR-4).
            var snapshot = _catalog.Current;
            var queue = _checks.BuildQueue().Select(p => snapshot.Find(p.Id)).OfType<InstalledProgram>().ToList();
            if (queue.Count == 0 || queue.Any(p => (p.Traits & ProgramTraits.NoLeftoverSearch) != 0))
            {
                return; // S-15 is also refused by the Core; nothing is shown for an empty queue
            }

            var dialog = new BatchConfirmViewModel(queue, _check, _warnings, _ui, _l, _log, DriveLabels.AreSeveral(snapshot.Programs));
            var answer = _dialogs.ShowAsync(dialog);
            var checking = dialog.CheckAsync();
            if (await answer is null)
            {
                return; // Cancel, Esc, the cross, closing without an answer: no run, no anchors (AC-2)
            }

            await checking;
            Begin(queue);
        }
        catch (Exception e)
        {
            _log.LogError(e, "Starting the batch uninstall failed.");
        }
        finally
        {
            _confirming = false;
            Panel.Refresh();
        }
    }

    private void Begin(IReadOnlyList<InstalledProgram> queue)
    {
        var flow = new BatchFlowViewModel(queue, CreateFlow, ShowFlow, _dialogs, _ui, _l, _log);
        var run = _batch.Create(queue, flow, flow);
        if (run is null)
        {
            return; // another batch is active; the button is off in that case
        }

        var back = _navigation.CurrentScreen;
        var panel = _shell.InspectorContent;
        flow.Finished += () =>
        {
            var removed = flow.Summary?.RemovedIds ?? [];
            foreach (var id in removed)
            {
                _shell.Notices.AnnounceRemoved(id);
            }

            Leave(back, panel);
            if (removed.Count > 0)
            {
                _shell.Notices.Show(_l.Format("Batch.Toast", removed.Count));
            }

            if (flow.QuarantineRequest is { } quarantine)
            {
                QuarantineRequested?.Invoke(quarantine);
            }
        };
        try
        {
            Flow = LastFlow = flow;
            _shell.IsSidebarEnabled = false;
            _shell.InspectorContent = new BatchFlowPanel(flow);
            _navigation.NavigateTo(flow, addToHistory: false);
            flow.Start(run);
        }
        catch
        {
            run.Abandon(); // R1-4: the slot must not stay taken when the screen could not be shown
            Flow = null;
            _shell.InspectorContent = panel;
            _shell.IsSidebarEnabled = true;
            throw;
        }
    }

    // Pool thread: no UI objects are touched here.
    private UninstallFlowViewModel CreateFlow(InstalledProgram program) =>
        new(program, _catalog.Current, _settings.Current.ShowLowConfidence, _dialogs, _ui, _l, _log, _settings.Current.UseFileQuarantine,
            _settings.Current.ShowOtherPrograms, _pathActions);

    private void ShowFlow(UninstallFlowViewModel flow) => flow.Card.LoadIcon(flow.Program, _icons, _images, _ui, _log);

    private void Leave(ScreenViewModel? back, object? panel)
    {
        Flow = null;
        _shell.InspectorContent = panel;
        _shell.IsSidebarEnabled = true;
        _checks.SetMode(false); // the checks are dropped; the inspector is back
        if (back is not null)
        {
            _navigation.NavigateTo(back, addToHistory: false);
            try
            {
                (back as IRefreshableScreen)?.Refresh();
            }
            catch (Exception e)
            {
                _log.LogError(e, "Refreshing the programs after the batch uninstall failed.");
            }
        }

        Panel.Refresh();
    }

    private void OnChecksChanged(object? sender, EventArgs e)
    {
        Panel.Refresh();
        if (Flow is not null)
        {
            return;
        }

        // F-076 FR-1: from two checked programs on the panel shows "Selected: N"; with one the ordinary inspector stays.
        var wanted = _checks.IsMultiSelect && _checks.Count >= 2 ? (object)Panel : _inspector;
        if (_shell.InspectorContent is InspectorViewModel or BatchSelectionPanel && !ReferenceEquals(_shell.InspectorContent, wanted))
        {
            _shell.InspectorContent = wanted;
        }
    }
}
