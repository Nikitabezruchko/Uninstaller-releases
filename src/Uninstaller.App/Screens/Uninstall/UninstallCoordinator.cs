using System.Collections.Immutable;
using Microsoft.Extensions.Logging;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Extras;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Services;
using Uninstaller.App.Shell;
using Uninstaller.Core.LostPrograms;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Settings;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.App.Screens.Uninstall;

/// <summary>
/// F-058 + F-061: uninstalling from the inspector — the confirmation dialog, then the flow screen. Nothing is started
/// without the "Remove" answer of the dialog. UI thread only, except <see cref="IRemoveActionHandler.CanExecute"/>.
/// </summary>
public sealed class UninstallCoordinator(
    UninstallWorkflow workflow,
    IUninstallerCheck check,
    ProgramCatalog catalog,
    IDialogService dialogs,
    INavigationService navigation,
    ShellViewModel shell,
    ISettingsStore settings,
    ProgramIconService icons,
    IconImageFactory images,
    IUiDispatcher ui,
    ILocalizer localizer,
    IEnumerable<IUninstallWarningProvider> warnings,
    ILogger<UninstallCoordinator> log,
    ForcedUninstallGuard? forcedGuard = null,
    BatchUninstaller? batch = null,
    LostProgramFinder? lostFinder = null,
    ResultPathActions? pathActions = null) : IRemoveActionHandler, IWindowCloseGuard, ILostProgramRemoval
{
    // The uninstaller of these could not be started in this run of the application: the next "Uninstall" goes without it (F-057).
    private readonly Dictionary<ProgramId, ImmutableArray<ProgramData>> _startFailed = [];
    private bool _confirming;
    private bool _watchingBatch;
    private EventHandler? _canExecuteChanged;

    public event EventHandler? CanExecuteChanged
    {
        add
        {
            // A batch takes and frees the workflow without this coordinator knowing.
            if (!_watchingBatch && batch is not null)
            {
                _watchingBatch = true;
                batch.ActiveChanged += (_, _) => ui.Post(RaiseCanExecuteChanged);
            }

            _canExecuteChanged += value;
        }

        remove => _canExecuteChanged -= value;
    }

    public string UnavailableTipKey => "Inspector.Tip.Busy";

    /// <summary>BUG-077-01: the summary of a finished flow asks for the quarantine screen.</summary>
    public event Action<Screens.Quarantine.QuarantineRequest>? QuarantineRequested;

    /// <summary>The flow on screen; null outside of it.</summary>
    public UninstallFlowViewModel? Flow { get; private set; }

    /// <summary>F-094: also after it was left, for a problem report.</summary>
    internal UninstallFlowViewModel? LastFlow { get; private set; }

    public bool NeedsConfirmation => Flow is { IsSummary: false };

    public bool CanExecute(InstalledProgram program) => !IsBusy;

    internal bool IsBusy => _confirming || Flow is not null || workflow.IsActive || batch?.IsActive == true;

    public Task<bool> ConfirmCloseAsync() => Flow is { } flow ? flow.ConfirmCloseAsync() : Task.FromResult(true);

    /// <summary>F-058, F-057: one button. The dialog checks the program's own uninstaller; when there is none, the same flow goes on without it.</summary>
    public async Task ExecuteAsync(InstalledProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        if (!CanExecute(program))
        {
            return;
        }

        _confirming = true;
        RaiseCanExecuteChanged();
        try
        {
            // The dialog and the workflow get the same program of the same snapshot: what was shown is what runs.
            var snapshot = catalog.Current;
            var current = snapshot.Programs.FirstOrDefault(p => p.Id == program.Id) ?? program;
            var dialog = new UninstallConfirmViewModel(current, check, warnings, ui, localizer, log,
                forcedGuard is null ? null : ct => forcedGuard.AssessAsync(program, snapshot, ct), StartFailedBefore(current),
                settings.Current.UseFileQuarantine);
            dialog.Content.Card.LoadIcon(current, icons, images, ui, log);
            var answer = dialogs.ShowAsync(dialog);
            var checking = dialog.CheckAsync();
            if (await answer is null)
            {
                return;
            }

            await checking;
            Begin(current, snapshot, dialog.WithoutUninstaller);
        }
        catch (Exception e)
        {
            log.LogError(e, "Starting the uninstall of {Program} failed.", program.Id);
        }
        finally
        {
            _confirming = false;
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>F-093: the traces of a folder Windows has no entry of. Everything is unmarked at first and always goes to the quarantine.</summary>
    public async Task ExecuteLostAsync(LostProgram lost)
    {
        ArgumentNullException.ThrowIfNull(lost);
        if (IsBusy || lostFinder is null)
        {
            return;
        }

        _confirming = true;
        RaiseCanExecuteChanged();
        try
        {
            var dialog = new ConfirmDialogViewModel(localizer, localizer.Format("Extras.Lost.Confirm.Title", lost.Name),
                localizer.Format("Extras.Lost.Confirm.Text", lost.Folder), localizer["Extras.Lost.Confirm.Button"], logger: log);
            if (await dialogs.ShowAsync(dialog) is null)
            {
                return;
            }

            var program = LostProgramFinder.ProgramOf(lost);
            var flow = new UninstallFlowViewModel(program, catalog.Current, settings.Current.ShowLowConfidence, dialogs, ui, localizer, log,
                useFileQuarantine: true, settings.Current.ShowOtherPrograms, pathActions);
            if (await lostFinder.PrepareAsync(lost, flow, flow, CancellationToken.None) is not { } request)
            {
                shell.Notices.Show(localizer.Format("Extras.Lost.NoLonger", lost.Name));
                return;
            }

            Begin(flow, request);
        }
        catch (Exception e)
        {
            log.LogError(e, "Starting the clean-up of {Folder} failed.", lost.Folder);
            shell.Notices.Show(localizer["Extras.Lost.Error"]);
        }
        finally
        {
            _confirming = false;
            RaiseCanExecuteChanged();
        }
    }

    /// <summary>The uninstaller of exactly this registration did not start; after an update or a reinstall it is checked anew.</summary>
    private bool StartFailedBefore(InstalledProgram program) =>
        _startFailed.TryGetValue(program.Id, out var seen) && seen.AsSpan().SequenceEqual(program.Registrations.AsSpan());

    // The continuation after the dialog runs on the UI thread in the application (the caller's context).
    private void Begin(InstalledProgram program, CatalogSnapshot snapshot, bool forced)
    {
        var flow = new UninstallFlowViewModel(program, snapshot, settings.Current.ShowLowConfidence, dialogs, ui, localizer, log,
            settings.Current.UseFileQuarantine, settings.Current.ShowOtherPrograms, pathActions);
        Begin(flow, new UninstallRequest(program, snapshot, flow, flow, Forced: forced));
    }

    private void Begin(UninstallFlowViewModel flow, UninstallRequest request)
    {
        var program = request.Program;
        var session = workflow.TryStart(request);
        if (session is null)
        {
            return; // another workflow is active (FR-1); the button is off in that case
        }

        _startFailed.Remove(program.Id);
        flow.Card.LoadIcon(program, icons, images, ui, log);
        var back = navigation.CurrentScreen;
        var panel = shell.InspectorContent;
        flow.Finished += () =>
        {
            if (flow.Summary?.CanRetryWithoutUninstaller == true)
            {
                _startFailed[program.Id] = program.Registrations;
            }

            var summary = flow.Summary;
            if (summary?.ProgramRemoved == true)
            {
                shell.Notices.AnnounceRemoved(program.Id); // before the list comes back: it shows the row leaving
            }

            Leave(back, panel);
            if (summary?.ProgramRemoved == true)
            {
                shell.Notices.Show(summary.Title);
            }

            if (flow.QuarantineRequest is { } quarantine)
            {
                QuarantineRequested?.Invoke(quarantine);
            }
        };
        Flow = LastFlow = flow;
        shell.IsSidebarEnabled = false;
        shell.InspectorContent = new UninstallFlowPanel(flow);
        navigation.NavigateTo(flow, addToHistory: false);
        flow.Start(session);
    }

    private void Leave(ScreenViewModel? back, object? panel)
    {
        Flow = null;
        shell.InspectorContent = panel;
        shell.IsSidebarEnabled = true;
        if (back is not null)
        {
            navigation.NavigateTo(back, addToHistory: false);
            try
            {
                (back as IRefreshableScreen)?.Refresh();
            }
            catch (Exception e)
            {
                log.LogError(e, "Refreshing the programs after the uninstall failed.");
            }
        }

        RaiseCanExecuteChanged();
    }

    private void RaiseCanExecuteChanged() => _canExecuteChanged?.Invoke(this, EventArgs.Empty);
}
